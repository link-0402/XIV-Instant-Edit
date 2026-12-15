using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>The bones a symmetry or pin layer marks: the ones it pins (none for a symmetry) and the ones it changes.</summary>
internal sealed record LayerBoneSets(IReadOnlySet<string> Pinned, IReadOnlySet<string> Changed);

/// <summary>How a bone shows on the map, in the list and on the character, for the selected layer at the playhead.</summary>
internal enum BoneState : byte { Still, Animated, Changed, Keyed, Pinned }

/// <summary>
/// The bones the timeline poses: the selection the canvas, the properties panel, the Bones window and
/// the bones on the character share, the skeleton's bone tree, and the clip's own pose and the bones'
/// frames at a frame, which the bone editor, the rotation ball and the gizmo work in.
/// </summary>
internal sealed class BonePosing(TimelineSession session, MotionDecode decode)
{
    private readonly PoseSelection selection = new();
    // Why choosing the source skeleton here failed.
    private string? skeletonChoiceError;
    // The skeleton the selection was last checked against.
    private string? selectionSkeleton;
    // Bone indices by name and children by parent, for the last skeleton and the one before: a prop's view asks for its prop's and the
    // clip's every frame, and one entry would make both again each time (and a new bone order for both editors).
    private (SkeletonDescription Skeleton, Dictionary<string, int> Index, int[][] Children)? boneTree, otherTree;
    // The bones the clip moves, for one skeleton match.
    private (SkeletonResolution? Resolution, HashSet<string> Bones)? animatedBones;
    // The selected symmetry layer's targets on the skeleton they were found on.
    private (MotionLayer Layer, SkeletonDescription Skeleton, TimelineDocument? Doc, MotionClip? Decoded, SymmetryPlan Plan, string? Problem,
        HashSet<string> Bones)? symmetryTargets;
    // The selected pin layer's pinned and bent bones on the skeleton they were found on.
    private (MotionLayer Layer, SkeletonDescription Skeleton, LayerBoneSets Bones)? pinBones;
    // The selected idle layer's moved bones.
    private (MotionLayer Layer, LayerBoneSets Bones)? idleBones, copyBones, mixBones;
    private (MotionLayer Layer, SkeletonDescription Skeleton, LayerBoneSets Bones)? mouthBones;
    // A pin layer's planted facts by bone, for what they depend on: the layers before it, its pins and range, the decoded motion and
    // the partner tracks.
    private (string Layer, MotionLayer[] Before, ImmutableArray<MotionPin> Pins, int Start, int End, MotionClip Clip, MotionLinkSet Links,
        IReadOnlyDictionary<string, string> Facts)? plantedFacts;
    // A balance layer's facts on each foot, worked out on a worker, for what they depend on: the layers before it, its range and
    // sensitivity, the decoded motion and the partner tracks.
    private (string Layer, MotionLayer[] Before, int Start, int End, PinSensitivity Sensitivity, MotionClip Clip, MotionLinkSet Links,
        Task<IReadOnlyList<string>> Task, CancellationTokenSource Cancel)? balanceFacts;
    // The motion with some layers baked over the whole clip, or why it can't be, for those layers, the clip and the partner tracks.
    private readonly LayerBake bakedBefore = new();
    // The clip's own pose at one frame, local and in model space, while the decode and the frame stay.
    private (MotionClip Clip, int Frame, MotionTransform[] Local, MotionTransform[] Model)? motionPose;
    // The bones' frames for one document, layer, frame, decode and set of partner tracks.
    private (TimelineDocument Doc, string Layer, int Frame, MotionClip Clip, MotionLinkSet Links, BoneFrames Frames)? boneFrames;
    // The onion skins' poses in model space, apart from motionPose so the gizmo's pose at the playhead stays cached.
    private readonly List<(TimelineDocument Doc, MotionClip Clip, MotionLinkSet Links, int Frame, MotionTransform[] Model)> ghostPoses = [];
    // The motion paths' frames, filled by pathWorker off the draw.
    private readonly MotionPathCache paths = new();
    // What the paths' frames are for: the document with the partner tracks, the same instance while both stay.
    private PathDocument? pathDocument;
    private Task? pathWorker;
    private int pathRange = MotionPaths.DefaultRange;
    // What the character's models have weight on, read again as they change.
    private readonly WornBones worn = new(session.Data, session.Log);
    // The bones the clip and its layers move, for the moved bones, the document and the skeleton they were found from.
    private (IReadOnlySet<string> Moved, TimelineDocument? Doc, SkeletonDescription Skeleton, IReadOnlySet<string> Bones)? movingBones;
    // The map's bones, for the worn and moving bones they were joined from.
    private (IReadOnlySet<string> Worn, IReadOnlySet<string> Moving, IReadOnlySet<string> Bones)? mapBones;

    /// <summary>
    /// The tracks the layers on screen follow: the partner tracks of the clip's link layers, or in a prop's view the tracks of its
    /// links to its owner's bones (<see cref="PropView.Links"/>).
    /// </summary>
    private MotionLinkSet Links => session.PropShown ? session.Prop!.Links() : session.Links;

    /// <summary>
    /// The motion the layers on screen apply to, whose skeleton and tracks the bones' frames are worked out on: the decoded clip, or
    /// in a prop's view the prop's base motion (<see cref="PropView.Base"/>). Null while it is read.
    /// </summary>
    private MotionClip? LayeredClip => session.PropShown ? session.Prop!.Base() : decode.Decoded;

    /// <summary>The Bones window's onion skins switch: the overlay also shows the pose at the selected layer's keys either side of the playhead.</summary>
    public bool Ghosts { get; set; }

    /// <summary>The Bones window's paths switch: the overlay draws the selected bones' paths over the frames around the playhead.</summary>
    public bool Paths { get; set; }

    /// <summary>How many frames before and after the playhead the paths cover.</summary>
    public int PathRange
    {
        get => pathRange;
        set => pathRange = MotionPaths.Range(value);
    }

    /// <summary>The Bones window's filter switch: while it is off, the map and the bones on the character show only <see cref="MapBones"/>.</summary>
    public bool EveryBone { get; set; }

    /// <summary>
    /// The bones the map and the bones on the character show, besides the selected ones and the ones the selected layer changes:
    /// the ones a model the character draws has weight on, the ones the clip takes off their rest pose (its tracks while it is
    /// read) and the ones a layer that is on moves. Null shows every bone: with <see cref="EveryBone"/> on, and while what the
    /// character wears or the clip moves is unknown.
    /// </summary>
    public IReadOnlySet<string>? MapBones(AnimationTimelineSource loaded, SkeletonDescription skeleton)
    {
        if (EveryBone || worn.Current(session.Playback) is not { } wears || Moving(loaded, skeleton) is not { } moving)
            return null;
        if (mapBones is { } cached && ReferenceEquals(cached.Worn, wears) && ReferenceEquals(cached.Moving, moving))
            return cached.Bones;
        var bones = new HashSet<string>(wears, StringComparer.Ordinal);
        bones.UnionWith(moving);
        mapBones = (wears, moving, bones);
        return bones;
    }

    /// <summary>
    /// Whether the map and the bones on the character show the breasts on iv_c_mune_l/r rather than j_mune_l/r, for the
    /// character's chest model (<see cref="PoseMap.IvBreasts"/>), with <see cref="EveryBone"/> on too.
    /// </summary>
    public bool IvBreasts(Func<string, bool> skeletonHas)
    {
        worn.Current(session.Playback);
        return PoseMap.IvBreasts(worn.Chest, skeletonHas);
    }

    /// <summary>
    /// The bones anything moves once saved (<see cref="MotionEdits.Moving"/>): the ones the clip takes off their rest pose, its
    /// tracks while it is read, and every bone a layer that is on moves, less the unticked ones. Null while the clip's tracks are
    /// unknown. Kept while the decode, the document and the skeleton stay. The map, the bone list and the bones on the character
    /// show these as moving.
    /// </summary>
    public IReadOnlySet<string>? Moving(AnimationTimelineSource loaded, SkeletonDescription skeleton)
    {
        var fresh = session.Fresh(loaded);
        var moved = (decode.DecodedPose(fresh) != null ? decode.Moved : null) ?? AnimatedBones(fresh.Clip);
        if (moved == null)
            return null;
        var doc = session.Editor?.Document;
        // Through a drag or a field edit the last bones stand, so a gizmo drag doesn't work them out again every frame.
        if (movingBones is { } cached && ReferenceEquals(cached.Moved, moved) && ReferenceEquals(cached.Skeleton, skeleton) &&
            (ReferenceEquals(cached.Doc, doc) || session.Editor is { History.InGesture: true }))
            return cached.Bones;
        var bones = doc == null ? new HashSet<string>(moved, StringComparer.Ordinal)
            : MotionEdits.Moving(moved, skeleton, AnimationBones.TracksOn(fresh.Clip, skeleton), doc);
        movingBones = (moved, doc, skeleton, bones);
        return bones;
    }

    /// <summary>The selected bones, the primary one first.</summary>
    public PoseSelection Selection => selection;

    /// <summary>Why choosing the source skeleton failed, the last time one was chosen.</summary>
    public string? ChoiceError => skeletonChoiceError;

    /// <summary>Makes <paramref name="candidate"/> the skeleton the clip was made for; the Source page and the Bones window share it.</summary>
    public void ChooseSkeleton(AnimationTimelineSource fresh, SkeletonCandidate candidate)
    {
        try
        {
            // Kept without the document's motion from Blender, which undo must be able to take away. The capture gets the
            // choice too: the reload after a save matches the saved file from the capture's clip. Another race's clip (Load as different
            // race) keeps its choice to itself: the listener would put it on the actor's own clip, whose key it shares.
            var chosen = fresh.LoadedAs is { DonorPath: not null }
                ? RaceLoads.Chosen(fresh.Clip, candidate)
                : session.Animations!.Observer.ChooseSkeleton(fresh.Capture.ActorId, fresh.Clip, candidate);
            session.Source = TimelineSession.WithResolution(session.Matched(session.Source ?? fresh), chosen.Resolution) with { Clip = chosen };
            skeletonChoiceError = null;
        }
        catch (InvalidOperationException e)
        {
            skeletonChoiceError = e.Message;
        }
    }

    /// <summary>
    /// Drops selected bones another clip's skeleton does not have; in a prop's view, the bones the prop doesn't list
    /// (<see cref="PropView.Listed"/>), so the selection holds only bones its layers may name.
    /// </summary>
    public void KeepSelection(SkeletonDescription skeleton)
    {
        var listed = Listed;
        var key = listed != null ? skeleton.Fingerprint + "#prop" : skeleton.Fingerprint;
        if (selectionSkeleton == key)
            return;
        var index = listed ?? BoneTree(skeleton).Index;
        selection.Keep(index.ContainsKey);
        selectionSkeleton = key;
    }

    /// <summary>In a prop's view, the bones the prop's layers may name; null on a clip's own timeline.</summary>
    private IReadOnlyDictionary<string, int>? Listed => session.PropShown ? session.Prop!.Listed : null;

    public (Dictionary<string, int> Index, int[][] Children) BoneTree(SkeletonDescription skeleton)
    {
        // The decode's skeleton and the match's are the same one, not always the same instance.
        static bool Same(SkeletonDescription known, SkeletonDescription skeleton) => ReferenceEquals(known, skeleton) ||
            known.Fingerprint == skeleton.Fingerprint && known.Bones.Length == skeleton.Bones.Length;
        if (boneTree is { } cached && Same(cached.Skeleton, skeleton))
            return (cached.Index, cached.Children);
        if (otherTree is { } other && Same(other.Skeleton, skeleton))
        {
            (boneTree, otherTree) = (otherTree, boneTree);
            return (other.Index, other.Children);
        }
        otherTree = boneTree;
        var index = MotionEvaluator.Index(skeleton);
        var children = new List<int>[skeleton.Bones.Length];
        for (var b = 0; b < children.Length; b++)
            children[b] = [];
        for (var b = 0; b < skeleton.Bones.Length; b++)
            if (skeleton.Bones[b].Parent is var parent and >= 0 && parent < children.Length)
                children[parent].Add(b);
        var tree = children.Select(list => list.ToArray()).ToArray();
        boneTree = (skeleton, index, tree);
        return (index, tree);
    }

    /// <summary>The bones the clip moves; every bone while that is unknown.</summary>
    public HashSet<string>? AnimatedBones(AnimationClip clip)
    {
        if (animatedBones is { } cached && ReferenceEquals(cached.Resolution, clip.Resolution))
            return cached.Bones.Count == 0 ? null : cached.Bones;
        var bones = AnimationBones.Animated(clip).ToHashSet(StringComparer.Ordinal);
        animatedBones = (clip.Resolution, bones);
        return bones.Count == 0 ? null : bones;
    }

    /// <summary>
    /// The bones a symmetry, pin, link, penetration or idle layer marks on the map, the list and the character, by name: a pin's
    /// pinned bones and the bones it bends; a link's bone, marked as pinned, and the bones its solve turns; a penetration's shaft or
    /// sides; the bones a symmetry copies onto; the bones an idle moves. Null for other layers, whose keys say what they change. Kept
    /// while the layer stays.
    /// </summary>
    public LayerBoneSets? BonesOf(MotionLayer? layer, SkeletonDescription skeleton)
    {
        switch (layer?.Kind)
        {
            case MotionLayerKind.Symmetry:
                return new LayerBoneSets(EmptySet, Symmetry(layer, skeleton).Bones);
            case MotionLayerKind.Pin or MotionLayerKind.Link or MotionLayerKind.Penetration or MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail:
                if (pinBones is { } cached && ReferenceEquals(cached.Layer, layer) && ReferenceEquals(cached.Skeleton, skeleton))
                    return cached.Bones;
                var bones = LayerBones(layer, skeleton);
                pinBones = (layer, skeleton, bones);
                return bones;
            case MotionLayerKind.Idle:
                if (idleBones is { } idle && ReferenceEquals(idle.Layer, layer))
                    return idle.Bones;
                idleBones = (layer, new LayerBoneSets(EmptySet, MotionIdles.Moved(layer).ToHashSet(StringComparer.Ordinal)));
                return idleBones.Value.Bones;
            case MotionLayerKind.CopyMotion:
                if (copyBones is { } copied && ReferenceEquals(copied.Layer, layer))
                    return copied.Bones;
                copyBones = (layer, new LayerBoneSets(EmptySet, MotionCopies.Moved(layer).ToHashSet(StringComparer.Ordinal)));
                return copyBones.Value.Bones;
            case MotionLayerKind.ExpressionMix:
                if (mixBones is { } mixed && ReferenceEquals(mixed.Layer, layer))
                    return mixed.Bones;
                mixBones = (layer, new LayerBoneSets(EmptySet, MotionExpressionMixes.Moved(layer).ToHashSet(StringComparer.Ordinal)));
                return mixBones.Value.Bones;
            case MotionLayerKind.MouthShapes:
                if (mouthBones is { } shaped && ReferenceEquals(shaped.Layer, layer) && ReferenceEquals(shaped.Skeleton, skeleton))
                    return shaped.Bones;
                mouthBones = (layer, skeleton, new LayerBoneSets(EmptySet, MotionMouths.Moved(layer, skeleton).ToHashSet(StringComparer.Ordinal)));
                return mouthBones.Value.Bones;
            default:
                return null;
        }
    }

    private static readonly IReadOnlySet<string> EmptySet = new HashSet<string>();

    /// <summary>
    /// A pin layer's pinned bones and the bones its pins bend, by name, on <paramref name="skeleton"/>; a link layer's bone
    /// and the other bones its solve may turn (<see cref="MotionLinks.Moved"/>); a penetration layer's shaft or sides as changed
    /// (<see cref="MotionPenetrations.Moved"/>); empty sets for other layers, and for pins, a link or a penetration the skeleton
    /// can't resolve (applying the layer reports them).
    /// </summary>
    public static LayerBoneSets LayerBones(MotionLayer? layer, SkeletonDescription skeleton)
    {
        var pinned = new HashSet<string>(StringComparer.Ordinal);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        if (layer is { Kind: MotionLayerKind.Penetration })
            try
            {
                changed.UnionWith(MotionPenetrations.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name));
            }
            catch (InvalidDataException)
            {
                // A penetration on a skeleton without its bones marks nothing.
            }
        if (layer is { Kind: MotionLayerKind.Impact })
            changed.UnionWith(MotionImpacts.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name));
        if (layer is { Kind: MotionLayerKind.Jiggle })
            changed.UnionWith(MotionJiggles.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name));
        if (layer is { Kind: MotionLayerKind.Tail })
            changed.UnionWith(MotionTails.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name));
        if (layer is { Kind: MotionLayerKind.Link, Link: { } link })
            try
            {
                changed.UnionWith(MotionLinks.Moved(skeleton, layer).Select(bone => skeleton.Bones[bone].Name));
                changed.Remove(link.Bone);
                pinned.Add(link.Bone);
            }
            catch (InvalidDataException)
            {
                // A link on a bone this skeleton lacks marks nothing.
                changed.Clear();
            }
        if (layer is { Kind: MotionLayerKind.Pin })
            foreach (var pin in layer.Pins)
                try
                {
                    var chain = PinChains.Chain(skeleton, pin);
                    pinned.Add(pin.Bone);
                    changed.UnionWith(chain.Bones.Select(bone => skeleton.Bones[bone].Name));
                }
                catch (InvalidDataException)
                {
                    // A pin on a bone this skeleton lacks marks nothing.
                }
        return new LayerBoneSets(pinned, changed);
    }

    /// <summary>
    /// What a symmetry layer copies on <paramref name="skeleton"/>, as Live and the save do: pairs the clip
    /// doesn't track and no earlier layer moves are left to physics once the motion is read. Worked out
    /// once per layer, document, skeleton and decode rather than every frame: its plan, or why it has none
    /// (a picked bone the skeleton lacks).
    /// </summary>
    public (SymmetryPlan Plan, string? Problem, IReadOnlySet<string> Bones) Symmetry(MotionLayer layer, SkeletonDescription skeleton)
    {
        var decoded = decode.Decoded is { } clip && clip.Skeleton.Fingerprint == skeleton.Fingerprint ? clip : null;
        var doc = session.Editor?.Document;
        if (symmetryTargets is { } cached && ReferenceEquals(cached.Layer, layer) && ReferenceEquals(cached.Skeleton, skeleton) &&
            ReferenceEquals(cached.Doc, doc) && ReferenceEquals(cached.Decoded, decoded))
            return (cached.Plan, cached.Problem, cached.Bones);
        SymmetryPlan plan;
        string? problem = null;
        try
        {
            IReadOnlyList<MotionLayer> layers = doc?.Motion is { IsDefault: false } motion ? motion : [layer];
            var at = Math.Max(0, layers.ToList().FindIndex(other => other.Key == layer.Key));
            plan = MotionSymmetry.Plan(skeleton, layer, MotionSymmetry.Animated(skeleton, decoded?.SourceTracks, layers, at));
        }
        catch (InvalidDataException e)
        {
            plan = SymmetryPlan.Empty;
            problem = e.Message;
        }
        var bones = plan.Pairs.Select(pair => skeleton.Bones[pair.Target].Name).ToHashSet(StringComparer.Ordinal);
        symmetryTargets = (layer, skeleton, doc, decoded, plan, problem, bones);
        return (plan, problem, bones);
    }

    /// <summary>
    /// How <paramref name="bone"/> shows for <paramref name="layer"/> at <paramref name="frame"/>: keyed there,
    /// pinned by it, changed by it, else whether anything moves it (<paramref name="animated"/>, from <see cref="Moving"/>; null
    /// counts every bone). <paramref name="layerBones"/> are the layer's bones from the skeleton, for a symmetry or pin layer
    /// (<see cref="BonesOf"/>).
    /// </summary>
    public static BoneState StateOf(string bone, MotionLayer? layer, int frame, IReadOnlySet<string>? animated, LayerBoneSets? layerBones = null)
    {
        if (layer != null)
        {
            if (layer.Kind is not (MotionLayerKind.Amplitude or MotionLayerKind.Symmetry or MotionLayerKind.Fix or MotionLayerKind.Idle or MotionLayerKind.Swing or
                    MotionLayerKind.Smooth or MotionLayerKind.Noise or MotionLayerKind.LookAt or MotionLayerKind.Link or MotionLayerKind.Repeat or
                    MotionLayerKind.Balance or MotionLayerKind.CopyMotion or MotionLayerKind.ExpressionMix or MotionLayerKind.Penetration or
                    MotionLayerKind.MouthShapes or MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail) &&
                PoseEdits.Keyed(layer, bone, frame))
                return BoneState.Keyed;
            if (layerBones?.Pinned.Contains(bone) == true)
                return BoneState.Pinned;
            if (PoseEdits.Changes(layer, bone, layerBones?.Changed))
                return BoneState.Changed;
        }
        return animated == null || animated.Contains(bone) ? BoneState.Animated : BoneState.Still;
    }

    public static string StateText(BoneState state, MotionLayer? layer) => state switch
    {
        BoneState.Keyed => "Keyed here in this layer.",
        // A link's own bone shows as pinned: it follows the partner as its chain does.
        BoneState.Pinned when layer?.Kind == MotionLayerKind.Link => "Bent to follow a link.",
        BoneState.Pinned => "Pinned by this layer.",
        BoneState.Changed => layer?.Kind switch
        {
            MotionLayerKind.Amplitude => "This layer scales its movement.",
            MotionLayerKind.Symmetry => "Copied from the other side.",
            MotionLayerKind.Pin => "Bent to hold a pin.",
            MotionLayerKind.Fix => "This layer fixes its motion.",
            MotionLayerKind.Idle => "This layer adds idle motion.",
            MotionLayerKind.CopyMotion => "This layer copies its motion.",
            MotionLayerKind.ExpressionMix => "This layer mixes in expressions.",
            MotionLayerKind.MouthShapes => "This layer shapes the mouth.",
            MotionLayerKind.Swing => "This layer swings this bone.",
            MotionLayerKind.Smooth => "This layer smooths this bone.",
            MotionLayerKind.Noise => "This layer wobbles this bone.",
            MotionLayerKind.LookAt => "Turned to look at the target.",
            MotionLayerKind.Link => "Bent to follow a link.",
            MotionLayerKind.Repeat => "This layer repeats its motion.",
            MotionLayerKind.Balance => "This layer keeps the weight over the feet.",
            MotionLayerKind.Penetration => layer.Penetration?.Role == PenetrationRole.Receiving ? "Moved to open for a partner." : "Bent to follow a partner.",
            MotionLayerKind.Impact => "This layer jiggles it when hit.",
            MotionLayerKind.Jiggle => "This layer bounces it.",
            MotionLayerKind.Tail => "This layer makes it trail.",
            _ => "This layer changes it.",
        },
        BoneState.Animated => "The animation moves it.",
        _ => "Nothing in the animation moves it.",
    };

    public static Vector4 StateColour(BoneState state, MotionLayer? layer) => state switch
    {
        BoneState.Keyed or BoneState.Changed or BoneState.Pinned when layer != null => TimelineWindowViews.LayerColour(layer.Kind),
        BoneState.Still => Theme.Inactive,
        _ => Theme.Label,
    };

    /// <summary>
    /// A click on <paramref name="bone"/> on the map or in the list: alone it selects only the bone,
    /// Ctrl adds or removes it, Shift selects it with every bone below it (Ctrl+Shift adds them).
    /// </summary>
    public void ClickBone(string bone, SkeletonDescription skeleton)
    {
        var io = ImGui.GetIO();
        if (io.KeyShift)
        {
            var (index, children) = BoneTree(skeleton);
            // A prop's view selects only the bones its prop lists.
            var listed = Listed;
            var branch = new List<string>();
            var stack = new Stack<int>();
            if (index.TryGetValue(bone, out var start))
                stack.Push(start);
            while (stack.Count > 0)
            {
                var b = stack.Pop();
                if (listed == null || listed.ContainsKey(skeleton.Bones[b].Name))
                    branch.Add(skeleton.Bones[b].Name);
                for (var c = children[b].Length - 1; c >= 0; c--)
                    stack.Push(children[b][c]);
            }
            selection.Set(branch, io.KeyCtrl, bone);
            return;
        }
        selection.Click(bone, io.KeyCtrl);
    }

    /// <summary>Whether bone <paramref name="bone"/> sits below <paramref name="ancestor"/> in the skeleton.</summary>
    public static bool IsBelow(SkeletonDescription skeleton, int bone, int ancestor)
    {
        if (ancestor < 0)
            return false;
        for (var parent = skeleton.Bones[bone].Parent; parent >= 0; parent = skeleton.Bones[parent].Parent)
            if (parent == ancestor)
                return true;
        return false;
    }

    /// <summary>
    /// The bones' frames at the playhead for the selected layer, from the clip with its offset and pose
    /// layers applied there: what edits made to several bones at once and the rotation ball turn in.
    /// </summary>
    public sealed class BoneFrames(SkeletonDescription skeleton, Dictionary<string, int> index, MotionTransform[] before,
        MotionTransform[] beforeModel, MotionTransform[] through, MotionTransform[] throughModel, MotionTransform[] model, bool offset,
        MotionLayer? pins = null, bool hipsOnHara = false, MotionLinkSet? links = null, float frame = 0)
    {
        /// <summary>Whether the layers' moves of the hips go onto n_hara, which carries the back with them (<see cref="MotionClip.HipsOnHara"/>).</summary>
        public bool HipsOnHara => hipsOnHara;

        /// <summary>Every bone's local transform as the layers before this one leave it.</summary>
        public MotionTransform[] Before => before;

        /// <summary>Every bone's model transform as the layers before this one leave it.</summary>
        public MotionTransform[] BeforeModel => beforeModel;

        /// <summary>Every bone's local transform as the layers through this one leave it.</summary>
        public MotionTransform[] Through => through;

        /// <summary>Every bone's model transform as the layers through this one leave it.</summary>
        public MotionTransform[] ThroughModel => throughModel;

        /// <summary>Where <paramref name="bone"/> is in character space as the layers through this one leave it; null for a bone these frames lack.</summary>
        public Vector3? ThroughPosition(string bone) => index.TryGetValue(bone, out var at) ? throughModel[at].Position : null;

        /// <summary>
        /// The rotation from character space to the space a bone's value turns in: for an offset the bone's
        /// own rotation as the layers before this one leave it, under its parent as all of them do; for a
        /// pose its parent's; for a pin its relative bone's as the layers before leave it, a partner's bone's from its track at the
        /// frame, or none for the character.
        /// </summary>
        public Quaternion Space(string bone)
        {
            if (pins != null)
            {
                if (MotionEdits.PinIndex(pins, bone) is not (var pin and >= 0))
                    return Quaternion.Identity;
                // Before any lookup here: a partner's bone names are this skeleton's too.
                if (pins.Pins[pin].Partner != null)
                    return links?.For(MotionPins.TrackKey(pins.Key, bone)) is { } track ? Quaternion.Normalize(track.At(frame).After.Rotation) : Quaternion.Identity;
                return pins.Pins[pin].RelativeTo is { } relative && index.TryGetValue(relative, out var riding)
                    ? Quaternion.Normalize(beforeModel[riding].Rotation)
                    : Quaternion.Identity;
            }
            if (!index.TryGetValue(bone, out var at))
                return Quaternion.Identity;
            var parent = skeleton.Bones[at].Parent;
            var above = parent >= 0 ? model[parent].Rotation : Quaternion.Identity;
            return Quaternion.Normalize(offset ? above * before[at].Rotation : above);
        }
    }

    /// <summary>
    /// The bones' frames at <paramref name="frame"/> for <paramref name="layer"/>; null while the clip's motion is
    /// read, which this starts. Kept while the document, the layer, the frame and the decode stay.
    /// </summary>
    public BoneFrames? FramesAt(AnimationTimelineSource loaded, TimelineDocument doc, MotionLayer layer, int frame)
    {
        if (MotionPose(loaded, frame) is not { } own || LayeredClip is not { } clip)
            return null;
        var links = Links;
        if (boneFrames is { } cached && ReferenceEquals(cached.Doc, doc) && cached.Layer == layer.Key && cached.Frame == frame &&
            ReferenceEquals(cached.Clip, clip) && ReferenceEquals(cached.Links, links))
            return cached.Frames;
        var skeleton = clip.Skeleton;
        var at = Math.Max(0, MotionEdits.IndexOf(doc, layer.Key));
        MotionTransform[] before, through, after;
        try
        {
            var loop = LoopFrames(loaded, doc);
            var end = MotionEnd(loaded, doc);
            var earlier = Earlier(doc.Motion, at);
            // The output motion own is a pose of: a Motion keys layer finds its keys there and reads it at other frames.
            var output = OutputClip(loaded);
            if (MotionEdits.IsMotionKeys(layer))
                (before, through) = MotionKeysFrames(skeleton, own.Local, earlier, layer, frame, loop, end, clip.SourceTracks, clip.HipsOnHara, links, output);
            else
            {
                // One pose leaves out amplitudes, fixes and planted pins, which take the whole clip: the frames then start from
                // the bake, so the panels and the gizmo key the bone where Live has it.
                before = TakesWholeClip(earlier, links) && output != null
                    ? BakedBefore(output, earlier, doc, links, out _).Pose(frame)
                    : MotionEvaluator.ApplyAt(skeleton, own.Local, earlier, frame, loop, end, clip.SourceTracks, clip.HipsOnHara, links, output);
                // Alone is enough: the layer posed here is never a symmetry, the one kind that reads the layers before it.
                through = MotionEvaluator.ApplyAt(skeleton, before, [layer], frame, loop, end, clip.SourceTracks, clip.HipsOnHara, links, output);
            }
            // shortcut: after leaves out whole-clip layers, so Space's parent turn may be off by them; bake it if a second bake per frame is cheap.
            after = MotionEvaluator.ApplyAt(skeleton, own.Local, doc.Motion, frame, loop, end, clip.SourceTracks, clip.HipsOnHara, links, output);
        }
        catch (InvalidDataException)
        {
            // A layer names a bone this skeleton lacks: the clip's own pose still gives frames.
            before = through = after = own.Local;
        }
        var frames = new BoneFrames(skeleton, BoneTree(skeleton).Index, before, MotionEvaluator.ModelSpace(skeleton, before), through,
            MotionEvaluator.ModelSpace(skeleton, through), MotionEvaluator.ModelSpace(skeleton, after), layer.Kind == MotionLayerKind.Offset,
            layer.Kind == MotionLayerKind.Pin ? layer : null, clip.HipsOnHara, links, frame);
        boneFrames = (doc, layer.Key, frame, clip, links, frames);
        return frames;
    }

    /// <summary>
    /// A Motion keys layer's frames at <paramref name="frame"/>: before it, the layers before it with its retime (what a pose edit is
    /// measured against, so a retimed bone keys its change from what shows), and through it, with its value changes too. It reads the
    /// layers before it at other frames, so they go with it. <paramref name="source"/> is the output motion <paramref name="local"/> is a pose of.
    /// </summary>
    internal static (MotionTransform[] Before, MotionTransform[] Through) MotionKeysFrames(SkeletonDescription skeleton, MotionTransform[] local,
        MotionLayer[] earlier, MotionLayer layer, float frame, float loop, float end, IReadOnlyCollection<short>? tracked, bool hipsOnHara,
        MotionLinkSet? links, MotionClip? source) =>
        // At strength 0 the layer retimes without its value changes.
        (MotionEvaluator.ApplyAt(skeleton, local, [.. earlier, layer with { Amount = 0 }], frame, loop, end, tracked, hipsOnHara, links, source),
            MotionEvaluator.ApplyAt(skeleton, local, [.. earlier, layer], frame, loop, end, tracked, hipsOnHara, links, source));

    /// <summary>
    /// The layers before the one at <paramref name="at"/>, as they apply to it: all but Match startup to loop and Close loop
    /// fixes, which land after every layer.
    /// </summary>
    public static MotionLayer[] Earlier(IReadOnlyList<MotionLayer> motion, int at) =>
        [.. motion.Take(at).Where(layer => !MotionEdits.IsAnchored(layer))];

    /// <summary>
    /// Whether any of <paramref name="layers"/> takes the whole clip, which one pose leaves out: an amplitude, a fix, a smooth motion, a
    /// repeat, a balance, a planted pin, a hand pin holding its fingers, a giving penetration whose hips follow (the depth they keep comes from
    /// the samples before) or a receiving one (its opening eases shut after the shaft is out), an impact (its hits come from the samples
    /// before), a jiggle or a tail (they trail the motion round the pose). A link never does: it follows its partner frame by frame, so one pose has it (<see cref="MotionEvaluator.ApplyAt"/>).
    /// </summary>
    public static bool TakesWholeClip(IEnumerable<MotionLayer> layers, MotionLinkSet? links = null) => layers.Any(layer => layer.Kind != MotionLayerKind.Link && MotionEvaluator.Active(layer, links) &&
        (layer.Kind is MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Smooth or MotionLayerKind.Repeat or MotionLayerKind.Balance or
             MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail ||
         layer.Kind == MotionLayerKind.Pin && layer.Pins.Any(pin => pin.Planted || pin is { Fingers: true, Bone: PinChains.HandL or PinChains.HandR }) ||
         layer.Penetration is { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow } or { Role: PenetrationRole.Receiving }));

    /// <summary>The bones the decoded clip has tracks for, when it was decoded on <paramref name="skeleton"/>; empty while unknown.</summary>
    public IReadOnlyCollection<short> DecodedTracks(SkeletonDescription skeleton) =>
        decode.Decoded is { } clip && clip.Skeleton.Fingerprint == skeleton.Fingerprint ? clip.SourceTracks : [];

    /// <summary>
    /// Where each planted pin of <paramref name="layer"/> holds, as a fact line by pinned bone ("Held 0-40,
    /// 72-119"), on the motion as the layers before it leave it; a key "" holds why there are none. Null
    /// while the motion is read, which this starts. Worked out again only when the layers before it, its
    /// pins, its range or the decode change, not while its pull, fades or name are edited, nor during a drag.
    /// </summary>
    public IReadOnlyDictionary<string, string>? PlantedFacts(AnimationTimelineSource loaded, TimelineDocument doc, MotionLayer layer)
    {
        if (OutputClip(loaded) is not { } clip)
            return null;
        var before = Earlier(doc.Motion, Math.Max(0, MotionEdits.IndexOf(doc, layer.Key)));
        var links = Links;
        if (plantedFacts is { } cached && cached.Layer == layer.Key && ReferenceEquals(cached.Clip, clip) &&
            // Through a drag the last facts stand, so dragging the layer's edges doesn't work them out again every frame.
            (session.Editor is { Gesture: not TimelineGesture.None } ||
             cached.Start == layer.Start && cached.End == layer.End && cached.Pins.SequenceEqual(layer.Pins) &&
             cached.Before.SequenceEqual(before, ReferenceEqualityComparer.Instance) && ReferenceEquals(cached.Links, links)))
            return cached.Facts;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var baked = BakedBefore(clip, before, doc, links, out var complete);
            foreach (var (bone, path) in MotionEvaluator.Planted(baked, layer, links))
                facts[bone] = PinPlanting.Facts(path, baked);
            // Facts from a bake still waiting for its motion keys aren't kept: the next frame works them out again.
            if (!complete)
                return facts;
        }
        catch (InvalidDataException e)
        {
            facts[string.Empty] = e.Message;
        }
        plantedFacts = (layer.Key, before, layer.Pins, layer.Start, layer.End, clip, links, facts);
        return facts;
    }

    /// <summary>
    /// Where a balance layer finds each foot down, a fact line each ("Left held 0-40, 72-119"), on the motion as the layers before
    /// it leave it, or why there are none. Null while the motion is read or the facts are worked out, on a worker this starts.
    /// Worked out again only when the layers before it, its range, its sensitivity, the decode or the partner tracks change, not
    /// while its other settings are edited, nor during a drag.
    /// </summary>
    public IReadOnlyList<string>? BalanceFacts(AnimationTimelineSource loaded, TimelineDocument doc, MotionLayer layer)
    {
        if (OutputClip(loaded) is not { } clip || layer.Balance is not { } balance)
            return null;
        var before = Earlier(doc.Motion, Math.Max(0, MotionEdits.IndexOf(doc, layer.Key)));
        var links = Links;
        if (balanceFacts is { } cached && cached.Layer == layer.Key && ReferenceEquals(cached.Clip, clip) &&
            (session.Editor is { Gesture: not TimelineGesture.None } ||
             cached.Start == layer.Start && cached.End == layer.End && cached.Sensitivity == balance.Sensitivity &&
             cached.Before.SequenceEqual(before, ReferenceEqualityComparer.Instance) && ReferenceEquals(cached.Links, links)))
        {
            // A failure is read here so it isn't reported as unobserved.
            _ = cached.Task.IsFaulted ? cached.Task.Exception : null;
            return cached.Task.IsCompletedSuccessfully ? cached.Task.Result : null;
        }
        if (balanceFacts is { } stale)
        {
            stale.Cancel.Cancel();
            stale.Cancel.Dispose();
        }
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        balanceFacts = (layer.Key, before, layer.Start, layer.End, balance.Sensitivity, clip, links,
            Task.Run(() => MotionBalances.Facts(clip, before, layer, links, token), token), cancel);
        return null;
    }

    /// <summary>
    /// What a Close loop added to <paramref name="doc"/> now sets: the frames it blends over, enough that closing the seam the
    /// other layers leave moves no bone faster than it usually moves (<see cref="LoopSeam.CloseFrames"/>), at least
    /// <see cref="MotionEdits.DefaultFixLength"/>, and its Smooth seam (<see cref="LoopSeam.CloseSeam"/>). Null while the motion
    /// is read, which this starts, or when a layer can't apply.
    /// </summary>
    public (int Blend, int Seam)? CloseSettings(AnimationTimelineSource loaded, TimelineDocument doc)
    {
        if (OutputClip(loaded) is not { } clip)
            return null;
        try
        {
            // Asked once, by a click: it may search for the motion keys rather than measure the motion without them.
            var baked = BakedBefore(clip, Earlier(doc.Motion, doc.Motion.Length), doc, Links, out _, search: true);
            var frames = LoopSeam.Frames(baked);
            var blend = LoopSeam.CloseFrames(baked, 0, frames, MotionEdits.DefaultFixLength);
            return (blend, LoopSeam.CloseSeam(baked, 0, frames, blend));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="clip"/> with <paramref name="before"/> baked over it as Live and the save bake them (<see cref="LayerBake.Get"/>), a
    /// smooth reading the seam as the document's Close loops make Live read it (<paramref name="doc"/>). Read only.
    /// </summary>
    private MotionClip BakedBefore(MotionClip clip, MotionLayer[] before, TimelineDocument doc, MotionLinkSet? links, out bool complete, bool search = false) =>
        bakedBefore.Get(clip, before, links, MotionEvaluator.Closes(clip, doc.Motion), session.ShownEditor is { Gesture: not TimelineGesture.None }, out complete, search);
    /// <summary>
    /// The decoded motion as the document cuts or stretches it; null while it is read, which this starts. In a prop's view, the
    /// motion the prop's layers apply to (<see cref="PropView.Base"/>), which is already on the clip's output frames.
    /// </summary>
    private MotionClip? OutputClip(AnimationTimelineSource loaded)
    {
        if (session.PropShown)
            return session.Prop!.Base();
        var fresh = session.Fresh(loaded);
        if (decode.Decoded is not { } decoded || decode.DecodedKey != MotionDecode.KeyOf(fresh))
        {
            decode.Ensure(fresh);
            return null;
        }
        return session.Editor is { } current ? decode.OutputMotion(current, decoded) : decoded;
    }

    /// <summary>
    /// The clip's own pose at <paramref name="frame"/>, local and in model space, from the decoded motion
    /// as the document cuts or stretches it; null while it is read, which this starts.
    /// </summary>
    public (MotionTransform[] Local, MotionTransform[] Model)? MotionPose(AnimationTimelineSource loaded, int frame)
    {
        if (OutputClip(loaded) is not { } clip)
            return null;
        if (motionPose is { } cached && ReferenceEquals(cached.Clip, clip) && cached.Frame == frame)
            return (cached.Local, cached.Model);
        var local = clip.Pose(frame);
        var model = MotionEvaluator.ModelSpace(clip.Skeleton, local);
        motionPose = (clip, frame, local, model);
        return (local, model);
    }

    /// <summary>
    /// The pose at <paramref name="frame"/> with every layer of <paramref name="doc"/> applied, in model space, for an
    /// onion skin; null while the motion is read, which this starts. Like the gizmo's frames it leaves out amplitudes,
    /// fixes and planted pins, which take the whole clip. Kept for the last three frames (the playhead and the keys either side)
    /// while the document and the decode stay.
    /// </summary>
    public MotionTransform[]? GhostPose(AnimationTimelineSource loaded, TimelineDocument doc, int frame)
    {
        if (OutputClip(loaded) is not { } clip)
            return null;
        var links = Links;
        foreach (var cached in ghostPoses)
            if (ReferenceEquals(cached.Doc, doc) && ReferenceEquals(cached.Clip, clip) && ReferenceEquals(cached.Links, links) && cached.Frame == frame)
                return cached.Model;
        var model = MotionEvaluator.ModelSpace(clip.Skeleton, Layered(clip, doc, frame, LoopFrames(loaded, doc), MotionEnd(loaded, doc), links));
        if (ghostPoses.Count >= 3)
            ghostPoses.RemoveAt(0);
        ghostPoses.Add((doc, clip, links, frame, model));
        return model;
    }

    /// <summary>
    /// The motion paths' frames around <paramref name="playhead"/>, in time order with the playhead's place, and the cache
    /// to read every bone's model-space position at them from; null while the motion is read, which this starts. Frames
    /// missing from the cache are evaluated on a worker, as <see cref="GhostPose"/> evaluates them, playhead first.
    /// </summary>
    public (int[] Frames, int At, MotionPathCache Cache)? PathFrames(AnimationTimelineSource loaded, TimelineDocument doc, int playhead)
    {
        if (!Paths || OutputClip(loaded) is not { } clip)
        {
            paths.Hide();
            return null;
        }
        var loop = LoopFrames(loaded, doc);
        var (frames, at) = MotionPaths.Window(playhead, pathRange, doc.Length, (int)MathF.Round(loop));
        // New partner tracks evaluate the frames again, as a new document does.
        if (pathDocument is not { } shown || !ReferenceEquals(shown.Doc, doc) || !ReferenceEquals(shown.Links, Links))
            pathDocument = shown = new PathDocument(doc, Links);
        paths.Show(shown, clip, (loop, MotionEnd(loaded, doc), shown.Links), frames, at);
        if (pathWorker is not { IsCompleted: false } && paths.TryNext(out _))
            pathWorker = Task.Run(FillPaths);
        return (frames, at, paths);
    }

    /// <summary>Hides the motion paths: their worker stops after the frame it is on.</summary>
    public void HidePaths() => paths.Hide();

    // The paths' worker: evaluates their missing frames until none are left. Pure motion maths, no game state.
    private void FillPaths()
    {
        MotionPathCache.Job job = default;
        try
        {
            while (paths.TryNext(out job))
            {
                var doc = (PathDocument)job.Doc;
                var clip = (MotionClip)job.Clip;
                var (loop, end, links) = ((float, float, MotionLinkSet))job.State!;
                var model = MotionEvaluator.ModelSpace(clip.Skeleton, Layered(clip, doc.Doc, job.Frame, loop, end, links));
                var positions = new Vector3[model.Length];
                for (var b = 0; b < model.Length; b++)
                    positions[b] = model[b].Position;
                paths.Put(doc, clip, job.Frame, positions);
            }
        }
        catch (Exception e)
        {
            // Stops for this document rather than evaluate the same frame again every draw.
            paths.Fail(job.Doc, job.Clip);
            session.Log.Warning(e, "Motion paths could not be worked out.");
        }
    }

    /// <summary>
    /// Every bone of the clip's skeleton at <paramref name="frame"/> with every layer baked in, as Live and the save show it
    /// (<see cref="LayeredLocal"/>), in model space, for Save pose; null while the motion is read, which this starts.
    /// </summary>
    public (SkeletonDescription Skeleton, MotionTransform[] Model)? WholePose(AnimationTimelineSource loaded, TimelineDocument doc, int frame) =>
        OutputClip(loaded) is { } clip && LayeredLocal(loaded, doc, frame) is { } local ? (clip.Skeleton, MotionEvaluator.ModelSpace(clip.Skeleton, local)) : null;

    /// <summary>
    /// The local pose at <paramref name="frame"/> with every layer of <paramref name="doc"/> baked in, as Live and the save
    /// show it, amplitudes, fixes and planted pins included; null while the motion is read, which this starts. For one-off asks
    /// (Save pose, saving a hand shape): it searches for the motion keys when no search has found them yet, which may take a moment.
    /// </summary>
    public MotionTransform[]? LayeredLocal(AnimationTimelineSource loaded, TimelineDocument doc, int frame)
    {
        if (OutputClip(loaded) is not { } clip)
            return null;
        try
        {
            return BakedBefore(clip, doc.Motion.ToArray(), doc, Links, out _, search: true).Pose(frame);
        }
        catch (InvalidDataException)
        {
            // A layer names a bone this skeleton lacks: the clip's own pose still shows.
            return clip.Pose(frame);
        }
    }

    /// <summary>What the motion paths' frames are for: a document with the partner tracks its link layers follow.</summary>
    private sealed record PathDocument(TimelineDocument Doc, MotionLinkSet Links);

    // The pose at a frame as the onion skins and the paths show it, the link layers following links: pure, so the paths' worker uses it too.
    internal static MotionTransform[] Layered(MotionClip clip, TimelineDocument doc, int frame, float loop, float end, MotionLinkSet? links)
    {
        var own = clip.Pose(frame);
        try
        {
            return MotionEvaluator.ApplyAt(clip.Skeleton, own, doc.Motion, frame, loop, end, clip.SourceTracks, clip.HipsOnHara, links, clip);
        }
        catch (InvalidDataException)
        {
            // A layer names a bone this skeleton lacks: the clip's own pose still shows.
            return own;
        }
    }

    /// <summary>
    /// The selected bones the skeleton has, primary first, each with its value in the layer at
    /// <paramref name="frame"/>; null while a pose layer waits for the clip's own motion.
    /// </summary>
    public List<PoseTarget>? Targets(MotionLayer layer, int frame, SkeletonDescription skeleton, AnimationTimelineSource loaded, TimelineDocument doc,
        bool spots = false)
    {
        var loop = LoopFrames(loaded, doc);
        var (index, _) = BoneTree(skeleton);
        if (layer.Kind == MotionLayerKind.Pin)
        {
            // A pin's values are spots in its space, where the layers before it leave the bones.
            if (FramesAt(loaded, doc, layer, frame) is not { } frames)
                return null;
            var selected = selection.Primary is { } first ? selection.Bones.Where(name => name != first).Prepend(first) : selection.Bones;
            return PinTargets(layer, frame, selected, index, frames.BeforeModel, loop, spots, Links);
        }
        // An unkeyed pose bone starts where the layers before this one leave it, so a second pose layer builds on the first.
        MotionTransform[]? before = null;
        if (layer.Kind == MotionLayerKind.Pose && (before = FramesAt(loaded, doc, layer, frame)?.Before) == null)
            return null;
        var targets = new List<PoseTarget>();
        foreach (var bone in selection.Primary is { } primary ? selection.Bones.Where(name => name != primary).Prepend(primary) : selection.Bones)
        {
            if (!index.TryGetValue(bone, out var at) || PoseEdits.Value(layer, bone, frame, before?[at], loop) is not { } value)
                continue;
            targets.Add(new PoseTarget(bone, value, PoseEdits.Moved(layer, bone, frame)));
        }
        return targets;
    }

    /// <summary>
    /// The pin layer's targets among <paramref name="bones"/> (primary first): the keyed pins the skeleton has,
    /// each at its key's value at <paramref name="frame"/>, else (and with <paramref name="spots"/> always) at the
    /// spot it is at in its pin's space in <paramref name="beforeModel"/>. Unpinned and planted bones have no
    /// keys to change and are left out, as are pins on a partner's bone without their track in <paramref name="links"/>.
    /// </summary>
    public static List<PoseTarget> PinTargets(MotionLayer layer, int frame, IEnumerable<string> bones, Dictionary<string, int> index,
        MotionTransform[] beforeModel, float loop, bool spots, MotionLinkSet? links = null)
    {
        var targets = new List<PoseTarget>();
        foreach (var bone in bones)
        {
            if (MotionEdits.PinIndex(layer, bone) is not (var at and >= 0) || layer.Pins[at].Planted || !index.TryGetValue(bone, out var b))
                continue;
            MotionTransform? riding;
            // Before any lookup of RelativeTo here: a partner's bone names are this skeleton's too.
            if (layer.Pins[at].Partner != null)
            {
                if (links?.For(MotionPins.TrackKey(layer.Key, bone)) is not { } track)
                    continue;
                riding = track.At(frame).After;
            }
            else
                riding = layer.Pins[at].RelativeTo is { } name && index.TryGetValue(name, out var relative) ? beforeModel[relative] : null;
            var spot = PinSolver.PinSpace(beforeModel, b, riding) with { Scale = Vector3.One };
            var value = spots ? spot : PoseEdits.Value(layer, bone, frame, spot, loop) ?? spot;
            targets.Add(new PoseTarget(bone, value, false));
        }
        return targets;
    }

    /// <summary>
    /// The pin targets (<see cref="PinTargets"/>, primary first) the rotation ball turns: those whose pin holds its turn too
    /// (Position and turn), when <paramref name="primary"/> is one of them; else none, and the ball doesn't show.
    /// </summary>
    public static List<PoseTarget> BallPins(MotionLayer layer, string? primary, IReadOnlyList<PoseTarget> targets)
    {
        bool Holds(string bone) => MotionEdits.PinIndex(layer, bone) is var at and >= 0 && !layer.Pins[at].Planted && layer.Pins[at].HoldTurn;
        return targets.Count > 0 && targets[0].Bone == primary && Holds(targets[0].Bone) ? [.. targets.Where(target => Holds(target.Bone))] : [];
    }

    /// <summary>The motion's length in frames when the game loops it, which layers covering it wrap their keys round; else 0.</summary>
    public static float LoopFrames(AnimationTimelineSource loaded, TimelineDocument doc) => loaded.Clip.IsLoop && doc.HasClip ? MotionEnd(loaded, doc) : 0;

    /// <summary>
    /// The motion's length in frames, as the bake and Live sample it: the clip's own, which the timeline's may
    /// be a frame off; when cut or stretched, the new one. A face's ends where the face does on the timeline.
    /// </summary>
    public static float MotionEnd(AnimationTimelineSource loaded, TimelineDocument doc) =>
        doc.Face is { } face ? face.End
        : doc.Stretched || doc.Cut ? doc.Length
        // A motion from Blender has its own length, in whole frames.
        : doc.Replacement is { } replacement ? replacement.Frames
        : loaded.Clip.Duration > 0 ? loaded.Clip.Duration * TimelineDocument.Fps : doc.Length;
}
