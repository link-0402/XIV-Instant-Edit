using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui;

/// <summary>
/// The Timeline window's words and choices: lane names and colours, event labels, why a save is
/// blocked, file dialog filters, the catalog key and the files a save packages. No ImGui or
/// Dalamud dependencies, so the regression suite can check them.
/// </summary>
internal static partial class TimelineWindowViews
{
    /// <summary>The file dialog filter for sound imports.</summary>
    public static readonly string SoundFilter = "Sounds{" + string.Join(',', Services.Audio.AudioImport.Extensions) + "}";

    /// <summary>The file dialog filter for effect imports.</summary>
    public const string EffectFilter = "Effects{.avfx}";

    /// <summary>The face folder used when the player's face skeleton is unknown.</summary>
    public const string DefaultFace = "f0001";

    public const string NoWritableSource = "This animation can't be saved in place. Choose Create new mod.";

    /// <summary>The main window's Animations button tooltip while <paramref name="edits"/> edits didn't finish.</summary>
    public static string UnfinishedText(int edits) => edits == 1
        ? "1 edit didn't finish. Undo it in the History tab."
        : $"{edits} edits didn't finish. Undo them in the History tab.";

    /// <summary>What an Add can create, in menu order.</summary>
    public static readonly ImmutableArray<TimelineAddKind> AddKinds =
        [TimelineAddKind.Expression, TimelineAddKind.LipSync, TimelineAddKind.Sound, TimelineAddKind.Effect, TimelineAddKind.Prop];

    /// <summary>The bone layer kinds the layer menu adds, in its order (<see cref="LayerMenu.Items"/>).</summary>
    public static readonly ImmutableArray<MotionLayerKind> LayerKinds =
        [.. LayerMenu.Items(false).Select(LayerMenu.KindOf).OfType<MotionLayerKind>()];

    /// <summary>The bone layer kinds a face's layer menu adds: those a face takes (<see cref="TimelineFace.Allows"/>).</summary>
    public static readonly ImmutableArray<MotionLayerKind> FaceLayerKinds =
        [.. LayerMenu.Items(true).Select(LayerMenu.KindOf).OfType<MotionLayerKind>().Where(kind => TimelineFace.Allows(kind, null))];

    public const string LipsCopyTip = "Lips follow their sound. Copy the sound.";

    /// <summary>The layer menu's Pin layer pop-out's second item: a pin layer that plants both feet.</summary>
    public const string PinFeetName = "Pin feet";
    public const string PinFeetHint = "Keep both feet from sliding where the motion plants them.";
    public const string NoFeet = "This skeleton has no feet to pin.";

    /// <summary>Why bones can't be picked or posed yet: the skeleton the clip was made for is still being found, or none fits.</summary>
    public const string SkeletonUnknown = PlaybackRules.SkeletonUnknown;

    /// <summary>The layer menu's fix items (<see cref="LoopPoseReader.DrawFixItems"/>): fix layers start with their fix.</summary>
    public const string MatchLoopName = "Match startup to loop";
    public const string MatchLoopHint = "Blend the end of the startup into the loop frame that plays next.";
    public const string NoLoop = "Only for a startup that leads into a loop.";
    public const string CloseLoopName = "Close loop";
    public const string CloseLoopHint = "Blend the end of the loop into its start.";
    public const string CloseLoopNoLoop = "Only for a clip the game loops.";
    public const string CloseLoopPinNote = "Runs after every other layer, so it may move pinned bones near the seam.";
    /// <summary>A close's or a match's Smooth seam row in the layer panel: the frames at the seam it smooths.</summary>
    public const string SmoothSeamName = "Smooth seam";
    public const string SmoothSeamTip = "How many frames to smooth at the seam. Ctrl+click to type.";
    public const string SmoothJitterName = "Smooth jitter";
    public const string SmoothJitterHint = "Reduce small shakes and brief twists while keeping sharp movements.";
    public const string HandShapeName = "Hand shape";
    public const string HandShapeHint = "Set the fingers to a hand shape.";
    public const string ResetRootName = "Reset to root";
    public const string ResetRootHint = "Return the character to its root position and facing.";
    public const string NaturalJointsName = "Natural joints";
    public const string NaturalJointsHint = "Bring bent, twisted and stretched joints back into a natural range.";

    /// <summary>A Natural joints mark's tooltip: its frames, its worst bone and how far off it was, and whether a hand or foot moved.</summary>
    public static string NaturalSpanTip(NaturalSpan span)
    {
        var frames = span.First == span.Last ? $"Frame {span.First}" : $"Frames {span.First}-{span.Last}";
        var bone = AnimationPresentation.BoneName(span.Bone);
        var what = span.Degrees > 0 ? $"{bone} {span.Degrees:0}° {(NaturalJoints.IsHelper(span.Bone) ? "off its joint" : "past its range")}."
            : span.Stretch > 0 ? $"{bone} {span.Stretch * 100:0}% off its length." : "eased next to a fix.";
        return $"{frames}: {what}" + (span.Moved ? " A hand or foot moved." : "");
    }

    public const string FixClippingName = "Fix clipping";
    public const string FixClippingTip = "Move hands out of the body and away from each other.";
    public const string FixClippingHint = "Move hands and forearms out of the body and away from each other.";
    public const string MeasureAgainTip = "Measure the character again after changing outfit or body.";

    /// <summary>A Fix clipping mark's tooltip: the bone whose body part, or the partner's, a hand or forearm went into and how deep, in cm.</summary>
    public static string ClipSpanTip(NaturalSpan span) => span.Bone.Length == 0 ? "Eased next to a fix."
        : string.Create(CultureInfo.InvariantCulture, $"{(span.Partner ? "Partner's " : "")}{AnimationPresentation.BoneName(span.Bone)}: {span.Degrees:0.0} cm deep");

    /// <summary>A fix layer's mark tooltip by its <paramref name="kind"/>: a Fix clipping's or a Natural joints'.</summary>
    public static string MarkTip(MotionFixKind? kind, NaturalSpan span) => kind == MotionFixKind.Clipping ? ClipSpanTip(span) : NaturalSpanTip(span);

    public const string MotionKeysHint = "The motion's own key poses. Edit, move or delete them like any other keys.";
    public const string MotionKeysWait = "Needs the motion's key poses. Wait until the motion is read.";

    /// <summary>The Add menu's Motion keys item's tooltip: what it does, or why it waits.</summary>
    public static string MotionKeysTip(bool ready) => ready ? MotionKeysHint : MotionKeysWait;

    /// <summary>A root reset's part checkboxes, in order, with what each puts back.</summary>
    public static readonly ImmutableArray<(PoseComponents Part, string Label, string Tip)> ResetParts =
    [
        (PoseComponents.Position, "Offset", "Reset the root's position."),
        (PoseComponents.Rotation, "Rotation", "Reset the root's rotation on the ticked axes."),
    ];

    /// <summary>A Natural joints fix's ticks (<see cref="LayerPanel"/>): what each corrects.</summary>
    public static readonly ImmutableArray<(NaturalChecks Check, string Label, string Tip)> NaturalParts =
    [
        (NaturalChecks.Bends, "Bends", "Elbows, knees and other joints that bend too far or the wrong way."),
        (NaturalChecks.Twist, "Twist", "Joints twisted past their range along the bone."),
        (NaturalChecks.Stretch, "Stretch", "Bones moved away from their rest length."),
        (NaturalChecks.Helpers, "Helpers", "Shoulder and elbow helper bones that don't follow their joint."),
    ];

    /// <summary>A Fix clipping fix's ticks (<see cref="LayerPanel"/>): what each moves out.</summary>
    public static readonly ImmutableArray<(ClipChecks Check, string Label, string Tip)> ClipParts =
    [
        (ClipChecks.Hands, "Hands", "Moves a hand out of the body onto its surface."),
        (ClipChecks.Forearms, "Forearms", "Swings the elbow so the forearm clears the body."),
        (ClipChecks.HandsTogether, "Hands together", "Moves hands apart where they clip into each other."),
    ];

    /// <summary>A root reset's axis checkboxes, in order, with what turning about each does.</summary>
    public static readonly ImmutableArray<(MotionAxes Axis, string Label, string Tip)> ResetAxes =
    [
        (MotionAxes.X, "X", "Tilt forward and back."),
        (MotionAxes.Y, "Y", "Facing."),
        (MotionAxes.Z, "Z", "Lean to the sides."),
    ];

    /// <summary>Whether Pin feet can pin both feet on <paramref name="skeleton"/>; false while it is unknown.</summary>
    public static bool CanPinFeet(SkeletonDescription? skeleton) =>
        skeleton != null && skeleton.Bones.Any(bone => bone.Name == PinChains.FootL) && skeleton.Bones.Any(bone => bone.Name == PinChains.FootR);

    /// <summary>The Pin feet item's tooltip: what it does, or why it can't.</summary>
    public static string PinFeetTip(SkeletonDescription? skeleton) =>
        skeleton == null ? SkeletonUnknown : CanPinFeet(skeleton) ? PinFeetHint : NoFeet;

    /// <summary>
    /// Why the gizmo can't move <paramref name="primary"/>'s pin key in a pin layer; null when it can.
    /// Only keyed pins have keys to change.
    /// </summary>
    public static string? PinGizmo(MotionLayer layer, string? primary) =>
        primary == null || MotionEdits.PinIndex(layer, primary) is not (var at and >= 0) ? "Pin the selected bone to move it with the gizmo."
        : layer.Pins[at].Planted ? "Planted pins hold the bone where the motion puts it down."
        : null;

    /// <summary>Why the gizmo can't move a look-at layer's target, whichever bone is selected; null when it can.</summary>
    public static string? LookGizmo(MotionLayer layer) =>
        layer.Look is { Follow: { } follow } ? $"This layer follows {AnimationPresentation.BoneName(follow)}. Pick Spot to move the target." : null;

    /// <summary>The name the link texts get for your own actor, as <see cref="TimelineSession.ActorName"/> gives it.</summary>
    private const string You = "You";

    /// <summary>Why the gizmo is off on a link layer, whichever bone is selected.</summary>
    public const string LinkGizmo = "Links follow the partner. Edit a layer above.";

    /// <summary>The Add menus' Link layer item's hover while no other workspace has a clip open.</summary>
    public const string LinkNoPartner = "Open a clip on a partner first.";

    /// <summary>A link layer's amount: its label and tooltip.</summary>
    public const string LinkPullLabel = "Pull";
    public const string LinkPullTip = "How far the bone follows the partner. Ctrl+click to type.";

    /// <summary>A new link layer's name, after its partner: "Link: Aria Rose", or "Link: You" on a partner's side of a link to you.</summary>
    public static string LinkName(string name) => $"Link: {name}";

    /// <summary>The picker's Link back hover while the partner's clip is read-only.</summary>
    public static string LinkReadOnly(string name) => $"{Possessive(name, true)} clip is read-only.";

    /// <summary>The Link back button's hover: the partner, <paramref name="name"/>, doesn't link back yet.</summary>
    public static string LinkBackHover(string name) => name == You ? "You don't follow these edits yet." : $"{name} doesn't follow your edits yet.";

    /// <summary>The picker's Link back hover while the partner, <paramref name="name"/>, already links back the same way.</summary>
    public static string LinkAlreadyBack(string name) => name == You ? "You already link back." : $"{name} already links back.";

    /// <summary>The picker's Link button hover while this clip already has the link it would add.</summary>
    public const string LinkAlreadyThere = "This link already exists.";

    /// <summary>Why a link to <paramref name="name"/> is off, or the picker can't offer that partner: its clip's motion can't be read.</summary>
    public static string LinkUnreadable(string name) => $"{Possessive(name, true)} clip can't be read.";

    /// <summary>A link's summary: "j_te_r with Aria Rose's j_te_l", or "j_te_r with your j_te_l" for a link to you.</summary>
    public static string LinkSummary(MotionLink link, Func<Guid?, string?> nameOf) =>
        link.Owner ? OwnerLinkText(link) : $"{link.Bone} with {Possessive(PartnerName(link, nameOf), false)} {link.PartnerBone}";

    /// <summary>A prop's link to its character's bone, for its row and panel: "ring_a follows j_te_r".</summary>
    public static string OwnerLinkText(MotionLink link) =>
        $"{AnimationPresentation.BoneName(link.Bone)} follows {AnimationPresentation.BoneName(link.PartnerBone)}";

    /// <summary>A prop's Link layer in its layer menu and panel, its Pull tooltip and its Keep offset tick's.</summary>
    public const string OwnerLinkHint = "Move a prop bone with a character bone.";
    public const string OwnerLinkPullTip = "How far the prop bone follows. Ctrl+click to type.";
    public const string KeepOffsetTip = "Keeps its distance from the bone.";

    /// <summary>
    /// A link layer's state line: that it follows its partner, or why not. Null without a <paramref name="state"/>: the layer is off
    /// itself (disabled, at 0% or weighted out), which its bar already says. A partner <paramref name="nameOf"/> can't name, its preset
    /// deleted, is gone whatever the partner's state. <paramref name="ownName"/> is this clip's actor, for the states of this side.
    /// </summary>
    public static string? LinkStateText(LinkState? state, MotionLink link, Func<Guid?, string?> nameOf, string ownName)
    {
        if (state is not { } known)
            return null;
        switch (known)
        {
            case LinkState.Reading:
                return "Reading this clip.";
            case LinkState.SelfUnreadable:
                return "This clip can't be read.";
            case LinkState.SelfDespawned:
                return ownName == You ? "You aren't spawned." : $"{ownName} isn't spawned.";
            case LinkState.ItsOwnClip:
                return "This link points to its own clip.";
        }
        var name = PartnerName(link, nameOf);
        if (known == LinkState.PartnerGone || name == null)
            return "That partner no longer exists.";
        var you = name == You;
        return known switch
        {
            LinkState.On => $"Moves with {Possessive(name, false)} {link.PartnerBone}.",
            LinkState.Frozen => $"Follows {Possessive(name, false)} last edit.",
            LinkState.NotOpen => $"{Possessive(name, true)} clip isn't open.",
            LinkState.OtherClip => you ? "You have another clip open." : $"{name} has another clip open.",
            LinkState.Despawned => you ? "You aren't spawned." : $"{name} isn't spawned.",
            LinkState.OutOfGPose => "Links only work in GPose.",
            LinkState.NoBone => $"{Possessive(name, true)} skeleton has no {link.PartnerBone}.",
            _ => LinkUnreadable(name),
        };
    }

    /// <summary>A pin's Actor row: its label, and this actor's choice when it is the player.</summary>
    public const string PinActorLabel = "Actor";
    public const string PinYou = "You";

    /// <summary>The Actor row's name for a partner a pin rides whose preset is gone.</summary>
    public const string PinSomePartner = "A partner";

    /// <summary>Attached to's preview while the pin rides another actor than the one picked in the Actor row.</summary>
    public const string PinPickBone = "Pick a bone";

    /// <summary>A partner's bone list while no clip is open there.</summary>
    public static string PinNoClip(string name) => $"Open a clip on {name} first.";

    /// <summary>The Attach popup: its title, the Snap tick and what each way does, its buttons and the wait.</summary>
    public static string PinAttachTitle(string name, string bone) => $"{name} · {AnimationPresentation.BoneName(bone)}";
    public const string PinSnap = "Snap onto the bone";
    public const string PinKeepsGap = "Keeps its current position and distance from the bone.";
    public const string PinSnaps = "Moves onto the bone so you can adjust it from there.";
    public const string PinAttach = "Attach";
    public const string PinCancel = "Cancel";
    public const string PinReading = "Reading";

    /// <summary>
    /// A pin on a partner's bone's state line: that it follows the bone, that the partner's clip needs opening, else a link's line
    /// (<see cref="LinkStateText"/>). Null without a <paramref name="state"/>.
    /// </summary>
    public static string? PinStateText(LinkState? state, MotionLink link, Func<Guid?, string?> nameOf, string ownName)
    {
        if (state is not ({ } known and (LinkState.On or LinkState.NotOpen)) || PartnerName(link, nameOf) is not { } name)
            return LinkStateText(state, link, nameOf, ownName);
        return known == LinkState.On
            ? $"Follows {Possessive(name, false)} {AnimationPresentation.BoneName(link.PartnerBone)}."
            : name == You ? "Open your clip to use this pin." : $"Open a clip on {name} to use this pin.";
    }

    /// <summary>A new penetration layer's name, after its partner: "Penetration: Aria Rose", or "Penetration: You" on a partner's side.</summary>
    public static string PenetrationName(string name) => $"Penetration: {name}";

    /// <summary>Why a skeleton can't take a penetration layer.</summary>
    public const string PenetrationNoBones = "This skeleton has no IVCS bones.";

    /// <summary>Why a skeleton can't take an impact layer.</summary>
    public const string ImpactNoBones = "This skeleton has no breast or butt bones.";

    /// <summary>Why an impact layer's area is greyed: the skeleton has none of its bones.</summary>
    public static string ImpactAreaMissing(JiggleArea area) => $"This skeleton has no {(area == JiggleArea.Breasts ? "breast" : "butt")} bones.";

    /// <summary>Why the Impact picker's Add is greyed: nothing would jiggle, or nothing would hit it.</summary>
    public const string ImpactNothing = "Tick an area and something that hits it.";

    /// <summary>An impact area's name.</summary>
    public static string ImpactAreaName(JiggleArea area) => area switch
    {
        JiggleArea.Breasts => "Breasts",
        JiggleArea.Butt => "Butt",
        JiggleArea.Thighs => "Thighs",
        _ => "Belly",
    };

    /// <summary>The areas an impact jiggles, for its content line: "Breasts and butt", "No areas" for none.</summary>
    public static string ImpactAreasText(ImpactAreas areas)
    {
        var names = MotionImpacts.AreaList.Where(area => (areas & MotionImpacts.Flag(area)) != 0).Select(ImpactAreaName).ToArray();
        return names.Length == 0 ? "No areas" : names[0] + string.Concat(names.Skip(1).Select(name => " and " + name.ToLowerInvariant()));
    }

    /// <summary>The parts a jiggle bounces, for its content line: "Breasts, butt and belly", "No parts" for none.</summary>
    public static string JiggleText(MotionJiggle jiggle)
    {
        var names = MotionJiggles.Areas.Where(area => MotionJiggles.Part(jiggle, area) is { On: true, Strength: > 0 })
            .Select(SwingFields.JigglePartName).ToArray();
        return names.Length switch
        {
            0 => "No parts",
            1 => names[0],
            _ => string.Join(", ", names[..^1].Select((name, i) => i == 0 ? name : name.ToLowerInvariant())) + " and " + names[^1].ToLowerInvariant(),
        };
    }

    /// <summary>A tail's trail and settle, for its content line: "Trail 50%, settle 50%".</summary>
    public static string TailText(MotionTail tail) =>
        $"Trail {Math.Round(tail.Trail * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}%, " +
        $"settle {Math.Round(tail.Settle * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}%";

    /// <summary>What hits an impact layer: "own hands", <paramref name="partner"/>'s name, both, or "nothing".</summary>
    public static string ImpactHitBy(MotionImpact impact, string? partner)
    {
        var partnerHits = MotionImpacts.HasPartner(impact) && impact.PartnerHits != ImpactHitters.None;
        var who = partnerHits ? partner ?? "a partner" : null;
        return impact.OwnHands ? who != null ? $"own hands and {who}" : "own hands" : who ?? "nothing";
    }

    /// <summary>An impact layer's state line: what hits it, or that nothing does.</summary>
    public static string ImpactStateText(MotionImpact impact, string? partner) =>
        ImpactHitBy(impact, partner) is var who && who == "nothing" ? "Nothing hits it." : $"Hit by {who}.";

    /// <summary>
    /// Why impact layer <paramref name="layer"/>'s partner doesn't hit it now: a link's line for its link (<see cref="MotionImpacts.AsLink"/>,
    /// <see cref="LinkStateText"/>) while its <paramref name="state"/> isn't On. Null while the partner hits, or the layer names none or is off itself.
    /// </summary>
    public static string? ImpactPartnerText(LinkState? state, MotionLayer layer, Func<Guid?, string?> nameOf, string ownName) =>
        MotionImpacts.FollowsPartner(layer) && state is { } known && known != LinkState.On
            ? LinkStateText(known, MotionImpacts.AsLink(layer), nameOf, ownName)
            : null;

    /// <summary>
    /// Why Fix clipping layer <paramref name="layer"/>'s partner doesn't count now: a link's line for its link (<see cref="ClipPartners.AsLink"/>,
    /// <see cref="LinkStateText"/>) while its <paramref name="state"/> isn't On. Null while it counts, or the layer follows none or is off itself.
    /// </summary>
    public static string? ClipPartnerText(LinkState? state, MotionLayer layer, Func<Guid?, string?> nameOf, string ownName) =>
        ClipPartners.FollowsPartner(layer) && state is { } known && known != LinkState.On
            ? LinkStateText(known, ClipPartners.AsLink(layer), nameOf, ownName)
            : null;

    /// <summary>The impact Partner combo's entry for no partner.</summary>
    public const string ImpactNoPartner = "None";

    /// <summary>The impact Partner combo while the partner's preset is gone.</summary>
    public const string ImpactPartnerGone = "A partner";

    /// <summary>The name of a partner's part that hits an impact layer, for its tick.</summary>
    public static string ImpactHitterName(ImpactHitters part) => part switch
    {
        ImpactHitters.Hands => "Hands",
        ImpactHitters.Hips => "Hips and thighs",
        _ => "Genitals",
    };

    /// <summary>The Tilt row's hover.</summary>
    public const string ImpactTiltTip = "How far each hit tips the area.";

    /// <summary>The Push row's hover.</summary>
    public const string ImpactPushTip = "How far each hit pushes the area.";

    /// <summary>The Wobble row's hover.</summary>
    public const string ImpactWobbleTip = "How fast the area wobbles back.";

    /// <summary>The Settle row's hover.</summary>
    public const string ImpactSettleTip = "How long the wobble takes to die down.";

    /// <summary>Why the partner, <paramref name="name"/>, can't take the other side: its skeleton has none of those bones.</summary>
    public static string PenetrationNoBonesFor(string name) => $"{Possessive(name, true)} skeleton has no IVCS bones.";

    /// <summary>A penetration's role, as the picker's Role row names it.</summary>
    public static string PenetrationRoleName(PenetrationRole role) => role == PenetrationRole.Giving ? "Giving" : "Receiving";

    /// <summary>A giving layer's mode, as its Mode row names it, and the row's tooltip.</summary>
    public static string PenetrationModeName(PenetrationMode mode) => mode == PenetrationMode.Follow ? "Follow" : "Angle only";
    public const string PenetrationModeTip = "Angle only: turns the penis. Follow: also moves the hips to stay in reach.";

    /// <summary>A receiving layer's Spread slider's tooltip.</summary>
    public const string PenetrationSpreadTip = "How far each side moves. Ctrl+click to type.";

    /// <summary>A penetration layer's Sound row's tooltip, and its Timing slider's.</summary>
    public const string StrokeSoundTip = "Plays at the deepest point of each stroke.";
    public const string StrokeTimingTip = "Plays each hit earlier or later. Ctrl+click to type.";

    /// <summary>
    /// A penetration layer's line under its Sound row: how many hits it placed, that none were, that it is finding them, or that they stay
    /// as they are while its partner track isn't there (<paramref name="placed"/> hits stand now). Null without hits to tell of.
    /// </summary>
    public static string? StrokeHitsText(StrokeHitState state, int count, int placed) => state switch
    {
        StrokeHitState.Placed when count == 0 => "No strokes found, so no hits were placed.",
        StrokeHitState.Placed => count == 1 ? "1 hit, one per stroke." : $"{count} hits, one per stroke.",
        StrokeHitState.Finding => "Finding strokes",
        StrokeHitState.Failed => "The strokes couldn't be read.",
        _ => placed > 0 ? "The hits stay where they are." : null,
    };

    /// <summary>A stroke hit's line: the penetration layer <paramref name="layerName"/> that placed it.</summary>
    public static string StrokeHitPlaced(string layerName) => $"Placed by {(layerName.Length > 0 ? layerName : "its Penetration layer")}, one per stroke.";

    /// <summary>An impact layer's hit sound: which layer placed it.</summary>
    public static string ImpactHitPlaced(string layerName) => $"Placed by {(layerName.Length > 0 ? layerName : "its Impact layer")}, one per hit.";

    /// <summary>The impact Sound row's hover.</summary>
    public const string ImpactSoundTip = "Plays at each hit.";

    /// <summary>
    /// An impact layer's line under its settings: how many hits it found, one sound each with <paramref name="sound"/>, that it found none,
    /// that it is finding them, or that they stay as they are while it waits (<paramref name="placed"/> hit sounds stand now). Null with nothing to tell.
    /// </summary>
    public static string? ImpactHitsText(StrokeHitState state, int count, bool sound, int placed) => state switch
    {
        StrokeHitState.Placed when count == 0 => "No hits found.",
        StrokeHitState.Placed => (count == 1 ? "1 hit" : $"{count} hits") + (sound ? ", one sound each." : "."),
        StrokeHitState.Finding => "Finding hits",
        StrokeHitState.Failed => "The hits couldn't be read.",
        _ => placed > 0 ? "The hits stay where they are." : null,
    };

    /// <summary>How many of a penetration layer's hits play the same sound.</summary>
    public static string StrokeHitsShare(int count) => count == 1 ? "The only hit with this sound." : $"{count} hits share this sound.";

    /// <summary>
    /// A giving layer's line while the game's physics moves a shaft bone of its actor (<paramref name="physics"/>, null while unknown):
    /// physics drops an animated scale on the bones it moves, so the shaft never shrinks inside (measured 2026-11-27). Null otherwise.
    /// </summary>
    public static string? PenetrationPhysicsText(MotionLayer layer, ImmutableHashSet<string>? physics) =>
        layer.Penetration is { Role: PenetrationRole.Giving } && physics != null && MotionPenetrations.ShaftBones.Any(physics.Contains)
            ? PenetrationPhysicsShaft
            : null;

    public const string PenetrationPhysicsShaft = "Physics moves the penis, so it can't shrink inside.";

    /// <summary>The picker's Add hover while this clip already has the layer it would add.</summary>
    public const string PenetrationAlreadyThere = "This layer already exists.";

    /// <summary>The picker's Link back hover: the <paramref name="role"/> layer it adds on the partner, <paramref name="name"/>.</summary>
    public static string PenetrationBackAdds(string name, PenetrationRole role) =>
        $"Adds the {PenetrationRoleName(role)} layer on {(name == You ? "you" : name)}.";

    /// <summary>The picker's Link back hover while the partner, <paramref name="name"/>, already has the other side.</summary>
    public static string PenetrationAlreadyBack(string name) => name == You ? "You already have it." : $"{name} already has it.";

    /// <summary>The layer panel's Link back hover: the partner, <paramref name="name"/>, has no layer for the other side yet.</summary>
    public static string PenetrationBackMissing(string name) => name == You ? "You have no layer for it yet." : $"{name} has no layer for it yet.";

    /// <summary>
    /// A penetration layer's state line: on, whose opening it follows or whom it opens for; else a link's line for its link
    /// (<see cref="MotionPenetrations.AsLink"/>, <see cref="LinkStateText"/>). Null without a <paramref name="state"/> or a record.
    /// </summary>
    public static string? PenetrationStateText(LinkState? state, MotionLayer layer, Func<Guid?, string?> nameOf, string ownName)
    {
        if (layer.Penetration is not { } penetration)
            return null;
        var link = MotionPenetrations.AsLink(layer);
        if (state != LinkState.On || PartnerName(link, nameOf) is not { } name)
            return LinkStateText(state, link, nameOf, ownName);
        return PenetrationText(penetration, name) + ".";
    }

    /// <summary>"Follows Aria Rose's {opening}" for a giving side, "Opens for Aria Rose" (or "you") for a receiving one.</summary>
    private static string PenetrationText(MotionPenetration penetration, string? name) => penetration.Role == PenetrationRole.Giving
        ? $"Follows {Possessive(name, false)} {AnimationPresentation.BoneName(MotionPenetrations.Opening(penetration.Target))}"
        : $"Opens for {name switch { You => "you", null => "a partner", _ => name }}";

    /// <summary>
    /// The save footer's line when a link of <paramref name="doc"/> that may change the motion is off now (its state in
    /// <paramref name="states"/> isn't On): the save leaves that partner's edits out. It names the first such partner, one with a
    /// name before one whose preset is gone. Then, when only a look-at that follows a partner is off, that one's line; then, for an
    /// acting pin on a partner's bone that is off, its line, named as a link's is; then, for a penetration layer that is off, its line,
    /// named the same way; then, for an impact layer whose partner's hits are off, its line, named the same way; then, for a Fix clipping
    /// layer whose partner is off, its line, named the same way. Null when every link, look, pin, penetration, impact and Fix clipping at a
    /// partner is on or off itself.
    /// </summary>
    public static string? LinkOffWarning(TimelineDocument doc, IReadOnlyDictionary<string, LinkState> states, Func<Guid?, string?> nameOf)
    {
        var off = false;
        var lookOff = false;
        var pinOff = false;
        string? pinNamed = null;
        var penetrationOff = false;
        string? penetrationNamed = null;
        var impactOff = false;
        string? impactNamed = null;
        var clippingOff = false;
        string? clippingNamed = null;
        foreach (var layer in doc.Motion)
            if (MotionLinks.MayChange(layer) && states.TryGetValue(layer.Key, out var state) && state is not (LinkState.On or LinkState.Frozen))
            {
                if (PartnerName(layer.Link!, nameOf) is { } name)
                    return LinkOffNamed(name);
                off = true;
            }
            else
            {
                lookOff |= MotionLooks.MayChange(layer) && states.TryGetValue(layer.Key, out var looking) && looking != LinkState.On;
                if (MotionPins.MayChange(layer))
                    foreach (var pin in PinLayers.Acting(layer))
                        if (pin.Partner != null && states.TryGetValue(MotionPins.TrackKey(layer.Key, pin.Bone), out var pinning) && pinning != LinkState.On)
                        {
                            pinOff = true;
                            pinNamed ??= PartnerName(MotionPins.AsLink(pin), nameOf);
                        }
                if (MotionPenetrations.MayChange(layer) && states.TryGetValue(layer.Key, out var penetrating) && penetrating != LinkState.On)
                {
                    penetrationOff = true;
                    penetrationNamed ??= PartnerName(MotionPenetrations.AsLink(layer), nameOf);
                }
                if (MotionImpacts.MayChange(layer) && MotionImpacts.FollowsPartner(layer) && states.TryGetValue(layer.Key, out var hitting) &&
                    hitting != LinkState.On)
                {
                    impactOff = true;
                    impactNamed ??= PartnerName(MotionImpacts.AsLink(layer), nameOf);
                }
                if (ClipPartners.MayChange(layer) && states.TryGetValue(layer.Key, out var clipping) && clipping != LinkState.On)
                {
                    clippingOff = true;
                    clippingNamed ??= PartnerName(ClipPartners.AsLink(layer), nameOf);
                }
            }
        return off ? "The link to a partner is off. Their edits aren't in this save."
            : lookOff ? LookOffWarning
            : pinOff ? pinNamed is { } named ? PinOffNamed(named) : PinOffWarning
            : penetrationOff ? penetrationNamed is { } partner ? PenetrationOffNamed(partner) : PenetrationOffWarning
            : impactOff ? impactNamed is { } hitter ? ImpactOffNamed(hitter) : ImpactOffWarning
            : clippingOff ? clippingNamed is { } skipped ? ClipPartnerOffNamed(skipped) : ClipPartnerOffWarning
            : null;
    }

    /// <summary>The save footer's line for an off pin on a partner's bone, without a name, and named (<see cref="You"/> for the player).</summary>
    public const string PinOffWarning = "A pin on a partner is off. It isn't in this save.";

    public static string PinOffNamed(string name) => name == You ? "A pin on you is off. It isn't in this save." : $"A pin on {name} is off. It isn't in this save.";

    /// <summary>The save footer's line for an off penetration layer, without a name, and named (<see cref="You"/> for the player).</summary>
    public const string PenetrationOffWarning = "Penetration with a partner is off. It isn't in this save.";

    public static string PenetrationOffNamed(string name) =>
        name == You ? "Penetration with you is off. It isn't in this save." : $"Penetration with {name} is off. It isn't in this save.";

    /// <summary>The save footer's line for an impact layer whose partner's hits are off, without a name, and named (<see cref="You"/> for the player).</summary>
    public const string ImpactOffWarning = "Hits from a partner are off. They aren't in this save.";

    public static string ImpactOffNamed(string name) =>
        name == You ? "Hits from you are off. They aren't in this save." : $"Hits from {name} are off. They aren't in this save.";

    /// <summary>The save footer's line for a Fix clipping layer whose partner is off, without a name, and named (<see cref="You"/> for the player).</summary>
    public const string ClipPartnerOffWarning = "Fix clipping skips a partner in this save.";

    public static string ClipPartnerOffNamed(string name) => name == You ? "Fix clipping skips you in this save." : $"Fix clipping skips {name} in this save.";

    /// <summary> The save footer's line for a look-at that follows a partner clip that isn't open. </summary>
    public const string LookOffWarning = "A look-at layer follows a partner clip that isn't open.";

    /// <summary> The save footer's line for the off link to <paramref name="name"/> (<see cref="You"/> for the player). </summary>
    public static string LinkOffNamed(string name)
        => name == You
            ? "The link to you is off. Your edits aren't in this save."
            : $"The link to {name} is off. {name}'s edits aren't in this save.";

    /// <summary>
    /// The save footer's line when the save bakes the layers in (<paramref name="bakesIn"/>): the clip reads back without layers, so
    /// its own links stop following, naming the first of <paramref name="ending"/> (<see cref="LinkBakeNames"/>); without those, a
    /// partner's link to it keeps following this edit until the clip has layers again, naming the first of <paramref name="following"/>
    /// (<see cref="LinkedBy"/>). Null when the save keeps the layers, or no link is there.
    /// </summary>
    public static string? LinkBakeWarning(bool bakesIn, IReadOnlyList<string> ending, IReadOnlyList<string> following) =>
        !bakesIn ? null
        : ending.Count > 0 ? ending[0] == You ? "Baking the layers in ends the link to you." : $"Baking the layers in ends the link to {ending[0]}."
        : following.Count > 0 ? $"{Possessive(following[0], true)} link keeps following this edit."
        : null;

    /// <summary>
    /// The partners a save that bakes <paramref name="doc"/>'s layers in ends a link with: those of its own link layers, looks, pins,
    /// penetrations, impacts and Fix clipping at a partner that may change the motion, named by <paramref name="nameOf"/> (a deleted preset's left out), then <paramref name="linkedBy"/>, the other
    /// workspaces linking to this clip (<see cref="LinkedBy"/>); each once, in that order.
    /// </summary>
    public static IReadOnlyList<string> LinkBakeNames(TimelineDocument doc, Func<Guid?, string?> nameOf, IEnumerable<string> linkedBy)
    {
        var names = new List<string>();
        foreach (var layer in doc.Motion)
        {
            IEnumerable<MotionLink> links = MotionLinks.MayChange(layer) ? [layer.Link!]
                : MotionLooks.MayChange(layer) ? [MotionLooks.AsLink(layer)]
                : MotionPins.MayChange(layer) ? PinLayers.Acting(layer).Where(MotionPins.FollowsPartner).Select(MotionPins.AsLink)
                : MotionPenetrations.MayChange(layer) ? [MotionPenetrations.AsLink(layer)]
                : MotionImpacts.MayChange(layer) && MotionImpacts.FollowsPartner(layer) ? [MotionImpacts.AsLink(layer)]
                : ClipPartners.MayChange(layer) ? [ClipPartners.AsLink(layer)]
                : [];
            foreach (var link in links)
                if (PartnerName(link, nameOf) is { } name && !names.Contains(name, StringComparer.Ordinal))
                    names.Add(name);
        }
        foreach (var name in linkedBy)
            if (!names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        return names;
    }

    /// <summary>
    /// The names of the <paramref name="others"/> workspaces with a link layer that may change the motion and links to this clip: its
    /// partner is <paramref name="self"/> (this workspace's preset, null for You) and it expects <paramref name="gamePath"/> at
    /// <paramref name="binding"/>. Each once, in their order. Reads documents only.
    /// </summary>
    public static IReadOnlyList<string> LinkedBy(IEnumerable<(string Name, TimelineDocument Document)> others, Guid? self, string gamePath, int binding)
    {
        var names = new List<string>();
        foreach (var (name, document) in others)
            if (!names.Contains(name, StringComparer.Ordinal) && document.Motion.Any(layer => MotionLinks.MayChange(layer) && layer.Link!.Partner == self &&
                    string.Equals(layer.Link.PartnerClip, gamePath, StringComparison.OrdinalIgnoreCase) && layer.Link.PartnerBinding == binding))
                names.Add(name);
        return names;
    }

    /// <summary>A link's partner as the texts name it: "You" for a link to you, else <paramref name="nameOf"/>'s name, null once the preset is gone.</summary>
    private static string? PartnerName(MotionLink link, Func<Guid?, string?>? nameOf) => link.Partner == null ? You : nameOf?.Invoke(link.Partner);

    /// <summary>"Aria Rose's", "your" for you, "a partner's" for a partner without a name; capitalised to start a sentence.</summary>
    private static string Possessive(string? name, bool start) => name switch
    {
        You => start ? "Your" : "your",
        null => start ? "A partner's" : "a partner's",
        _ => name + "'s",
    };

    /// <summary>
    /// Why the gizmo can't drag <paramref name="primary"/> in <paramref name="layer"/>, bending the limb above it, or for
    /// the hips moving them and bending the body around them; null when it can, and while <paramref name="skeleton"/> is
    /// unknown. <paramref name="index"/> is the skeleton's bone index when already made (<see cref="MotionEvaluator.Index"/>),
    /// as each frame asks this several times.
    /// </summary>
    public static string? DragGizmo(MotionLayer layer, string? primary, SkeletonDescription? skeleton, Dictionary<string, int>? index = null)
    {
        if (layer.Kind == MotionLayerKind.Pin)
            return "A pin already holds the bone and bends the limb.";
        if (layer.Kind is not (MotionLayerKind.Offset or MotionLayerKind.Pose) || !layer.Components.HasFlag(PoseComponents.Rotation))
            return "This layer doesn't turn bones.";
        if (primary == null)
            return "Select a bone to drag.";
        // The overlay never offers a bone the skeleton lacks.
        if (skeleton == null || !(index ??= MotionEvaluator.Index(skeleton)).ContainsKey(primary))
            return null;
        if (primary == PinChains.Body)
            return "The body moves the whole character. Select the hips to drag them.";
        if (skeleton.Bones[index[primary]].Parent < 0)
            return PoseEdits.FaceSkeleton(skeleton)
                ? $"No bone above {AnimationPresentation.BoneName(primary)} can bend to drag it."
                : "The root moves the whole character. Select the hips to drag them.";
        // The hips' drag keys their position too.
        if (primary == PinChains.Hips)
            return layer.Components.HasFlag(PoseComponents.Position) ? null : "This layer doesn't move bones.";
        if (HeadDrag(layer, primary, skeleton))
            return null;
        return PinChains.DragChain(skeleton, index, primary).Shape == PinChainShape.None
            ? $"No bone above {AnimationPresentation.BoneName(primary)} can bend to drag it."
            : null;
    }

    /// <summary>
    /// The Bones window's gizmo row for <paramref name="primary"/> in <paramref name="layer"/> with the IK box <paramref name="ik"/> as
    /// chosen: whether the box shows set and can be clicked, its tip, and whether the gizmo drags (IK where <see cref="DragGizmo"/> can).
    /// The gizmo on the character moves; it turns only on a layer that neither moves bones nor drags. A pin's gizmo moves its key
    /// (<see cref="PinGizmo"/>); a pin has no IK, and neither has a face bone with nothing above it to bend.
    /// </summary>
    public static GizmoChoice Gizmo(MotionLayer layer, string? primary, SkeletonDescription? skeleton, bool ik, Dictionary<string, int>? index = null)
    {
        if (layer.Kind == MotionLayerKind.Pin)
            return new(false, false, false, "A pin already holds the bone and bends the limb.");
        var turns = layer.Components.HasFlag(PoseComponents.Rotation);
        var moves = layer.Components.HasFlag(PoseComponents.Position);
        var why = DragGizmo(layer, primary, skeleton, index);
        // A face bone that can't drag has no range for IK to keep: its box is off.
        var ikEnabled = layer.Kind is MotionLayerKind.Offset or MotionLayerKind.Pose && turns && (why == null || skeleton == null || !PoseEdits.FaceSkeleton(skeleton));
        var withIk = ik && ikEnabled;
        var ikTip = !ikEnabled ? why ?? "This layer doesn't turn bones."
            : why == null ? primary == PinChains.Hips ? "The gizmo moves the hips, the ball turns them. Ticked bones stay put."
                : HeadDrag(layer, primary, skeleton) ? primary == PinChains.Head ? "The gizmo moves the head. Ticked bones stay put." : "The back leans to follow. Ticked bones stay put."
                : skeleton != null && primary != null && ArmBones.AtForearm(skeleton, primary) != null ? "The gizmo swings the elbow. The hand stays put."
                : "The gizmo drags the bone; the limb above bends to follow."
            : moves ? why : "Joints stay in a natural range; the limb follows the turn.";
        return new(withIk, ikEnabled, withIk && why == null, ikTip);
    }

    /// <summary>
    /// Whether a Drag on <paramref name="primary"/> in <paramref name="layer"/> moves it with the body following: the head or a bone of the
    /// back below it, on a layer that moves bones, of a skeleton whose back the hips carry (<see cref="HeadSolver.Back(PoseRig, string)"/>).
    /// Otherwise the bone drags as other bones do.
    /// </summary>
    public static bool HeadDrag(MotionLayer layer, string? primary, SkeletonDescription? skeleton) =>
        primary != null && skeleton != null && layer.Components.HasFlag(PoseComponents.Position) && HeadSolver.Back(skeleton, primary) != null;

    /// <summary>The name of the row under the bone layers, which opens the layer menu.</summary>
    public const string AddLayerName = "Add layer";

    /// <summary>
    /// Whether the header shows its box for the motion in place of the clip's: one Remove can take out, so not a face's
    /// (its holds and neutral face keep their status line note) or an expression's.
    /// </summary>
    public static bool ReplacementShown(TimelineDocument doc, bool fixedLength) => doc.Replacement?.Origin != null && doc.Face == null && !fixedLength;

    /// <summary>The clip band's menu items that mirror this clip, and the other actors' with it.</summary>
    public const string MirrorAnimation = "Mirror animation", MirrorWithPartners = "Mirror with partners";

    /// <summary>What a mirrored clip's first part says after its frames on the clip band.</summary>
    public const string MirroredPart = " (mirrored)";

    /// <summary>The note on props a mirrored clip left on their old side.</summary>
    public static string MirrorPropStayed(IReadOnlyList<StayedProp> props) => (props.Count == 1 ? "The prop stayed" : $"{props.Count} props stayed") + HandOf(props, false) + ".";

    /// <summary>That note's button.</summary>
    public static string MirrorPropButton(IReadOnlyList<StayedProp> props) => "Move" + HandOf(props, true);

    // The hand the props are in, or the side they are on; with other, the one across from it. Props on both sides are only on their old ones.
    private static string HandOf(IReadOnlyList<StayedProp> props, bool other)
    {
        var sides = props.Select(prop => MotionMirror.Side(prop.Bone)).Distinct().ToList();
        if (sides.Count != 1)
            return other ? " to the other side" : " on their old sides";
        var side = (sides[0] == 'r') != other ? "right" : "left";
        // The game holds weapons and props on the n_buki bones under the hands.
        var hand = props.All(prop => prop.Bone.StartsWith("j_te_", StringComparison.Ordinal) || prop.Bone.StartsWith("n_buki_", StringComparison.Ordinal));
        return other ? hand ? $" to {side} hand" : $" to {side} side" : hand ? $" in the {side} hand" : $" on the {side} side";
    }

    /// <summary>The note on another actor's clip that isn't mirrored as this one is, and its button; <paramref name="name"/> tells several partners apart.</summary>
    public static (string Text, string Button) MirrorOther(bool you, string? name) =>
        you ? ("Your own clip isn't mirrored.", "Mirror yours") : ((name ?? "Your partner") + " isn't mirrored.", "Mirror partner");

    /// <summary>The header box's two lines: where the motion came from, and its action or the frame it holds.</summary>
    public static (string Title, string Detail) ReplacementBadge(MotionReplacement replacement) => replacement.Kind switch
    {
        ReplacementKind.Still => ("Still pose", replacement.Action.Length > 0 ? char.ToUpperInvariant(replacement.Action[0]) + replacement.Action[1..] : ""),
        ReplacementKind.Appended => ("Appended", replacement.Action),
        _ => ("From Blender", replacement.Action),
    };

    /// <summary>Why <paramref name="item"/> of the animation list can't go after a timeline; null when it can. Movement's clips have no file of their own.</summary>
    public static string? AppendRefused(AnimationLibraryItem item) =>
        item.Face || item.Group == AnimationLibraryGroup.Expressions ? "Expressions can't be appended."
        : item.Group == AnimationLibraryGroup.Movement ? "Movement can't be appended." : null;

    /// <summary>The looped section's frames, on the play bar and its ruler handles; null with none set.</summary>
    public static string? SectionText(SectionLoop section) =>
        section.Span is { } span ? $"{(section.On ? "Loops" : "Section")} {span.From} to {span.To}" : null;

    /// <summary>The header box's tooltip: what the motion is and kept, then what a click does.</summary>
    public static string ReplacementTip(MotionReplacement replacement) => BlenderMotionLine(replacement) + "\nClick to remove it.";

    /// <summary>The question the header box's click asks.</summary>
    public static string ReplacementQuestion(MotionReplacement replacement) => replacement.Kind switch
    {
        ReplacementKind.Still => "Remove the still pose?",
        ReplacementKind.Appended => "Remove the appended animations?",
        _ => "Remove the motion from Blender?",
    };

    /// <summary>The line under that question.</summary>
    public const string ReplacementRemoveHint = "The clip will play its own motion again.";

    /// <summary>
    /// The details of a motion from Blender (where it came from and what it kept), a still pose (the frame it holds) or appended animations, for the
    /// header box's tooltip, and the status line's note for a face's hold or neutral face.
    /// </summary>
    public static string BlenderMotionLine(MotionReplacement replacement)
    {
        if (replacement.Action == AnimationEditService.NeutralFaceAction)
            return "Neutral face: the face at rest.";
        if (replacement.Kind == ReplacementKind.Appended)
            return $"Appended: {replacement.Action}, {replacement.Frames} frames in all.";
        if (replacement.Report is not { } report)
            return $"Still pose: {replacement.Action} held for {replacement.Frames} frames.";
        var line = $"Motion from Blender: \"{replacement.Action}\" on \"{replacement.Armature}\", {report.FromBlender} bones, {replacement.Frames} frames.";
        if (report.Kept > 0)
            line += report.Kept == 1 ? " 1 bone kept the clip's motion." : $" {report.Kept} bones kept the clip's motion.";
        if (report.OtherClip)
            line += " Made from another animation.";
        if (report.ScaleIgnored)
            line += ScaleLeftOut;
        return line;
    }

    /// <summary>The note when a motion from Blender changes nothing, so none was built; it says too when Blender's scale was left out.</summary>
    public static string BlenderUnchangedLine(bool scaleIgnored) =>
        "Blender's motion matches the clip's. Nothing changed." + (scaleIgnored ? ScaleLeftOut : "");

    private const string ScaleLeftOut = " Scale was left out because Key bone scale was off when it was sent.";

    public static Vector4 LayerColour(MotionLayerKind kind) => kind switch
    {
        MotionLayerKind.Offset => Theme.OffsetLayer,
        MotionLayerKind.Amplitude => Theme.Watching,
        MotionLayerKind.Symmetry => Theme.MaterialKind,
        MotionLayerKind.Pin => Theme.ModelKind,
        MotionLayerKind.Fix => Theme.MaskTexture,
        MotionLayerKind.Idle => Theme.IdleLayer,
        MotionLayerKind.Swing => Theme.NormalTexture,
        MotionLayerKind.Smooth => Theme.BaseTexture,
        MotionLayerKind.Noise => Theme.IndexTexture,
        MotionLayerKind.LookAt => Theme.AnimationKind,
        MotionLayerKind.Link => Theme.OtherTexture,
        MotionLayerKind.Repeat => Theme.RepeatLayer,
        MotionLayerKind.Balance => Theme.BalanceLayer,
        MotionLayerKind.CopyMotion => Theme.CopyMotionLayer,
        MotionLayerKind.ExpressionMix => Theme.ExpressionLayer,
        MotionLayerKind.Penetration => Theme.PenetrationLayer,
        MotionLayerKind.MouthShapes => Theme.MouthLayer,
        MotionLayerKind.Impact => Theme.ImpactLayer,
        MotionLayerKind.Jiggle => Theme.JiggleLayer,
        MotionLayerKind.Tail => Theme.TailLayer,
        _ => Theme.Important,
    };

    /// <summary>What a layer kind does, for the Add menu and tooltips.</summary>
    public static string LayerKindHint(MotionLayerKind kind) => kind switch
    {
        MotionLayerKind.Offset => "Turn, move or scale bones over a section using keys you set.",
        MotionLayerKind.Amplitude => "Make bones move more or less around their average pose.",
        MotionLayerKind.Symmetry => "Mirror one side's motion onto the other.",
        MotionLayerKind.Pin => "Hold a bone in place while the limb bends to reach it.",
        MotionLayerKind.Fix => "Repair the motion.",
        MotionLayerKind.Idle => "Add breathing and weight shift from another animation, such as an idle.",
        MotionLayerKind.CopyMotion => "Play the chosen bones using another animation's motion.",
        MotionLayerKind.ExpressionMix => "Combine the game's expressions.",
        MotionLayerKind.MouthShapes => "Shape the mouth for speech.",
        MotionLayerKind.Swing => "Swing bones back and forth over the layer.",
        MotionLayerKind.Smooth => "Even out sudden movements.",
        MotionLayerKind.Noise => "Add random wobble to bones.",
        MotionLayerKind.LookAt => "Turn the head towards a spot.",
        MotionLayerKind.Link => "Move a bone with a partner's bone.",
        MotionLayerKind.Repeat => "Repeat a section of the motion.",
        MotionLayerKind.Balance => "Keep the body's weight over the feet.",
        MotionLayerKind.Penetration => "Aim at a partner's opening, or open for a partner.",
        MotionLayerKind.Impact => "Jiggle breasts or butt when they're hit.",
        MotionLayerKind.Jiggle => "Make breasts, butt and belly bounce as the body moves.",
        MotionLayerKind.Tail => "Make the tail trail the body's motion.",
        _ => "Blend bones towards poses you key.",
    };

    /// <summary>What a layer does, for its panel: a fix layer says which fix.</summary>
    public static string LayerHint(MotionLayer layer) => layer.Link is { Owner: true } ? OwnerLinkHint : layer.Timing != null ? MotionKeysHint : layer.Fix?.Kind switch
    {
        MotionFixKind.MatchLoop => MatchLoopHint,
        MotionFixKind.CloseLoop => CloseLoopHint + " " + CloseLoopPinNote,
        MotionFixKind.SmoothJitter => SmoothJitterHint,
        MotionFixKind.HandShape => HandShapeHint,
        MotionFixKind.ResetRoot => ResetRootHint,
        MotionFixKind.NaturalJoints => NaturalJointsHint,
        MotionFixKind.Clipping => FixClippingHint,
        _ => LayerKindHint(layer.Kind),
    };

    /// <summary>The amount as the panel and bar show it: "150%".</summary>
    public static string AmountText(MotionLayer layer) =>
        Math.Round(layer.Amount * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "%";

    /// <summary>A weight point as its tooltip shows it: "Frame 12, 60 %".</summary>
    public static string WeightText(MotionWeight point) =>
        $"Frame {point.Frame.ToString(CultureInfo.InvariantCulture)}, {Math.Round(point.Value * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}%";

    /// <summary>A layer's bar label: its name, its amount when it isn't full strength, "off" when turned off.</summary>
    public static string LayerLabel(MotionLayer layer) =>
        !layer.Enabled ? layer.Name + " · off"
        : Math.Abs(layer.Amount - 1) > 1e-4f || layer.Kind == MotionLayerKind.Amplitude ? $"{layer.Name} · {AmountText(layer)}"
        : layer.Name;

    /// <summary>
    /// A warning when the active bone layers move bones outside the IVCS + YAS layout that the clip
    /// doesn't animate already: saving gives them tracks at indices other players' skeletons may lack,
    /// and sync plugins refuse such files. Null when none do, or before the game's skeleton is known. The layers
    /// are read on <paramref name="skeleton"/>, the editing skeleton, and the game's skeleton is <paramref name="model"/>'s
    /// (null: the clip's own race).
    /// </summary>
    public static string? LayerBonesWarning(TimelineDocument doc, AnimationClip clip, SkeletonDescription? skeleton, string? model = null)
    {
        if (!doc.MotionChanged || AnimationBones.Standard(clip, SkeletonStandard.Vanilla, model) is not { } game)
            return null;
        var vanilla = game.Skeleton.Bones.Select(bone => bone.Name).ToHashSet(StringComparer.Ordinal);
        var animated = AnimationBones.Animated(clip).ToHashSet(StringComparer.Ordinal);
        var moved = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var layer in doc.Motion.Where(MayChange))
        {
            // A link or a penetration gives tracks to the bones its solve may turn, as a pin does; an impact or a jiggle to the bones it jiggles,
            // a tail to the tail's.
            if (layer.Kind is MotionLayerKind.Link or MotionLayerKind.Penetration or MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail)
            {
                moved.UnionWith(LinkedBones(layer, skeleton));
                continue;
            }
            // A match gives tracks to the loop's bones it moves off rest; a close loop only reshapes what the other layers move, so it names none.
            if (MotionEdits.IsMatch(layer))
            {
                moved.UnionWith(MatchedBones(layer, clip, skeleton));
                continue;
            }
            // An amplitude only scales motion that is there, so it never adds a track; a smooth only calms it.
            if (layer.Kind is MotionLayerKind.Amplitude or MotionLayerKind.Fix)
                continue;
            // A symmetry gives tracks to the bones it copies onto, as the bake finds them; a pin to the bones it bends.
            if (layer.Kind == MotionLayerKind.Symmetry)
            {
                moved.UnionWith(CopiedBones(doc, layer, clip, skeleton));
                continue;
            }
            if (layer.Kind == MotionLayerKind.Pin)
            {
                moved.UnionWith(PinnedBones(layer, skeleton));
                continue;
            }
            if (layer.Kind == MotionLayerKind.Idle)
            {
                moved.UnionWith(MotionIdles.Moved(layer));
                continue;
            }
            if (layer.Kind == MotionLayerKind.CopyMotion)
            {
                moved.UnionWith(MotionCopies.Moved(layer));
                continue;
            }
            if (layer.Kind == MotionLayerKind.ExpressionMix)
            {
                moved.UnionWith(MotionExpressionMixes.Moved(layer));
                continue;
            }
            if (layer.Kind == MotionLayerKind.MouthShapes)
            {
                moved.UnionWith(skeleton is { } shaped ? MotionMouths.Moved(layer, shaped) : MotionMouths.Moved(layer));
                continue;
            }
            // A swing, a noise, a look or a repeat gives its bones motion, a smooth motion only reshapes what is there. A repeat over
            // every bone only plays motion the clip has, so it names none.
            if (layer.Kind is MotionLayerKind.Swing or MotionLayerKind.Noise or MotionLayerKind.LookAt or MotionLayerKind.Repeat)
            {
                moved.UnionWith(layer.Bones);
                continue;
            }
            if (layer.Kind == MotionLayerKind.Smooth)
                continue;
            // A balance moves the hips; the legs it bends to keep the feet down are tracks every clip has.
            if (layer.Kind == MotionLayerKind.Balance)
            {
                moved.Add(PinChains.Hips);
                continue;
            }
            foreach (var key in layer.Keys)
                foreach (var bone in key.Bones.Keys)
                    if (layer.Bones.IsEmpty || layer.Bones.Contains(bone))
                        moved.Add(bone);
        }
        var outside = moved.Where(bone => !animated.Contains(bone) && !AnimationBones.InStandard(bone, SkeletonStandard.IvcsYas, vanilla)).ToArray();
        if (outside.Length == 0)
            return null;
        var names = string.Join(", ", outside.Take(3).Select(AnimationPresentation.BoneName)) + (outside.Length > 3 ? $" and {outside.Length - 3} more" : "");
        return $"Bone layers move {names}, which other players' skeletons may not have. Sync plugins can refuse the saved file.";
    }

    /// <summary>
    /// How many keys and bones a layer has, for its tooltip; an amplitude, a fix, a swing or a smooth motion has no keys, only the bones
    /// it is limited to. A link says whose bone it follows, its partner named by <paramref name="nameOf"/> (see <see cref="LinkSummary"/>);
    /// a penetration whose opening it follows, or whom it opens for.
    /// </summary>
    public static string LayerContent(MotionLayer layer, Func<Guid?, string?>? nameOf = null)
    {
        if (layer is { Kind: MotionLayerKind.Link, Link: { Owner: true } owned })
            return OwnerLinkText(owned);
        if (layer is { Kind: MotionLayerKind.Link, Link: { } link })
            return $"Follows {Possessive(PartnerName(link, nameOf), false)} {link.PartnerBone}";
        if (layer is { Kind: MotionLayerKind.Penetration, Penetration: { } penetration })
            return PenetrationText(penetration, PartnerName(MotionPenetrations.AsLink(layer), nameOf));
        if (layer is { Kind: MotionLayerKind.Impact, Impact: { } impact })
            return $"{ImpactAreasText(impact.Areas)}, hit by {ImpactHitBy(impact, MotionImpacts.HasPartner(impact) ? nameOf?.Invoke(impact.Partner) : null)}";
        if (layer is { Kind: MotionLayerKind.Jiggle, Jiggle: { } jiggle })
            return JiggleText(jiggle);
        if (layer is { Kind: MotionLayerKind.Tail, Tail: { } tail })
            return TailText(tail);
        if (layer.Kind == MotionLayerKind.Pin)
        {
            if (layer.Pins.IsEmpty)
                return "No pins";
            var pins = layer.Pins.Length == 1 ? "1 pin" : $"{Whole(layer.Pins.Length)} pins";
            var planted = layer.Pins.Count(pin => pin.Planted);
            if (planted == layer.Pins.Length)
                return pins + " · planted";
            var keyCount = layer.Keys.Length;
            var keyText = keyCount == 0 ? "no keys" : keyCount == 1 ? "1 key" : $"{Whole(keyCount)} keys";
            return planted == 0 ? $"{pins} · {keyText}" : $"{pins} · {Whole(planted)} planted · {keyText}";
        }
        if (layer.Kind == MotionLayerKind.Idle)
            return layer.Idle is { } idle ? $"From {idle.Donor}" : "No motion read yet";
        if (layer.Kind == MotionLayerKind.CopyMotion)
            return layer.Copy is { } copy ? $"From {copy.Donor}" : "No motion read yet";
        if (layer.Kind == MotionLayerKind.ExpressionMix)
            return MotionExpressionMixes.Summary(layer.Mix);
        if (layer.Kind == MotionLayerKind.MouthShapes)
            return MouthShapesViews.Summary(layer.Mouth);
        if (layer.Kind == MotionLayerKind.Balance)
            return "Hips and feet";
        if (layer.Kind == MotionLayerKind.LookAt)
        {
            var turned = layer.Bones.Length == 0 ? "no bones" : layer.Bones.Length == 1 ? "1 bone" : $"{Whole(layer.Bones.Length)} bones";
            if (layer.Look?.Follow is { } follow)
                return $"Follows {AnimationPresentation.BoneName(follow)} · {turned}";
            return (layer.Keys.Length == 0 ? "No keys" : layer.Keys.Length == 1 ? "1 key" : $"{Whole(layer.Keys.Length)} keys") + " · " + turned;
        }
        if (layer.Kind == MotionLayerKind.Symmetry)
            return (layer.From == MotionSide.Left ? "From the left · " : "From the right · ") +
                   (layer.Bones.Length == 1 ? "1 bone" : $"{Whole(layer.Bones.Length)} bones");
        if (layer.Fix is { Kind: MotionFixKind.HandShape, Hand: { } hand })
            return hand.Side switch { MotionHandSide.Left => "Left hand", MotionHandSide.Right => "Right hand", _ => "Both hands" };
        if (layer.Fix is { Kind: MotionFixKind.ResetRoot, Axes: var axes })
        {
            var turn = layer.Components.HasFlag(PoseComponents.Rotation) ? axes : MotionAxes.None;
            var parts = ResetAxes.Where(a => turn.HasFlag(a.Axis)).Select(a => a.Label).ToList();
            if (layer.Components.HasFlag(PoseComponents.Position))
                parts.Insert(0, "Offset");
            return parts.Count == 0 ? "Root · nothing" : "Root · " + string.Join(", ", parts);
        }
        var limited = layer.Kind is MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Swing or MotionLayerKind.Smooth or MotionLayerKind.Noise or
            MotionLayerKind.Repeat;
        var bones = limited
            ? layer.Bones.Length
            : layer.Keys.SelectMany(key => key.Bones.Keys).Distinct(StringComparer.Ordinal).Count();
        // A swing or a noise without bones moves nothing; the other limited kinds then change every bone.
        if (limited)
            return bones == 0 ? layer.Kind is MotionLayerKind.Swing or MotionLayerKind.Noise ? "No bones" : "All bones" : bones == 1 ? "1 bone" : $"{Whole(bones)} bones";
        var keys = layer.Keys.Length;
        return (keys == 1 ? "1 key" : $"{Whole(keys)} keys") + " · " + (bones == 1 ? "1 bone" : $"{Whole(bones)} bones");
    }

    /// <summary>The ways a layer can take its keys to the next one, in menu order. A key can also have its own curve.</summary>
    public static readonly ImmutableArray<MotionInterpolation> LayerEases =
        [MotionInterpolation.Linear, MotionInterpolation.Smooth, MotionInterpolation.Flow, MotionInterpolation.EaseIn, MotionInterpolation.EaseOut, MotionInterpolation.Step];

    public static string EaseName(MotionInterpolation mode) => mode switch
    {
        MotionInterpolation.Linear => "Linear",
        MotionInterpolation.Smooth => "Smooth",
        MotionInterpolation.Flow => "Flow",
        MotionInterpolation.EaseIn => "Slow start",
        MotionInterpolation.EaseOut => "Slow end",
        MotionInterpolation.Step => "Hold",
        _ => "Custom",
    };

    public static string EaseHint(MotionInterpolation mode) => mode switch
    {
        MotionInterpolation.Linear => "Same speed all the way.",
        MotionInterpolation.Smooth => "Starts slow and ends slow.",
        MotionInterpolation.Flow => "Moves through the keys without stopping.",
        MotionInterpolation.EaseIn => "Starts slow, ends at full speed.",
        MotionInterpolation.EaseOut => "Starts at full speed, ends slow.",
        MotionInterpolation.Step => "Stays put, then jumps at the next key.",
        _ => "Your own curve. Drag its two handles.",
    };

    /// <summary>How a key goes to the next one, for its tooltip: its own way, or the layer's.</summary>
    public static string KeyEaseText(MotionLayer layer, MotionKey key) =>
        key.Ease is { } own ? "To the next key: " + EaseName(own) : $"To the next key: {EaseName(layer.Interpolation)} (from layer)";

    /// <summary>
    /// A bone's row tooltip: how many of the layer's keys hold it; on the Motion keys layer with its <paramref name="plan"/>, the bone's
    /// planned keys, with a value or without (the row's diamonds, <see cref="TimelineGeometry.KeyFrames"/>).
    /// </summary>
    public static string BoneKeysText(MotionLayer layer, string bone, MotionKeyPlan? plan = null)
    {
        var keys = TimelineGeometry.KeyFrames(layer, bone, plan).Count();
        return keys == 1 ? "1 key in this layer" : $"{Whole(keys)} keys in this layer";
    }

    public static string LaneName(TimelineLane lane) => lane switch
    {
        TimelineLane.Motion => "Motion",
        TimelineLane.Expression => "Expressions",
        TimelineLane.LipSync => "Lip sync",
        TimelineLane.Sound => "Sounds",
        TimelineLane.Effect => "Effects",
        TimelineLane.Prop => "Props",
        _ => "Other",
    };

    public static Vector4 LaneColour(TimelineLane lane) => lane switch
    {
        TimelineLane.Motion => Theme.TrackMotion,
        TimelineLane.Expression => Theme.TrackExpression,
        TimelineLane.LipSync => Theme.TrackLipSync,
        TimelineLane.Sound => Theme.TrackSound,
        TimelineLane.Effect => Theme.TrackEffect,
        TimelineLane.Prop => Theme.TrackProp,
        _ => Theme.TrackOther,
    };

    /// <summary>What a double click or "Add here" on a lane creates; null for lanes nothing is added to.</summary>
    public static TimelineAddKind? AddKind(TimelineLane lane) => lane switch
    {
        TimelineLane.Expression => TimelineAddKind.Expression,
        TimelineLane.LipSync => TimelineAddKind.LipSync,
        TimelineLane.Sound => TimelineAddKind.Sound,
        TimelineLane.Effect => TimelineAddKind.Effect,
        TimelineLane.Prop => TimelineAddKind.Prop,
        _ => null,
    };

    public static string AddKindName(TimelineAddKind kind) => kind switch
    {
        TimelineAddKind.Expression => "Expression",
        TimelineAddKind.LipSync => "Lip sync",
        TimelineAddKind.Sound => "Sound",
        TimelineAddKind.Effect => "Effect",
        _ => "Prop",
    };

    /// <summary>The picker that chooses a new path or model for <paramref name="ev"/>; null when it has none.</summary>
    public static TimelineAddKind? PickerFor(TimelineEvent ev) => ev.Magic switch
    {
        "C063" => TimelineAddKind.Sound,
        "C012" or "C173" => TimelineAddKind.Effect,
        "C198" => TimelineAddKind.Prop,
        "C009" or "C010" when ev.Lane == TimelineLane.Expression => TimelineAddKind.Expression,
        "C009" or "C010" when ev.Lane == TimelineLane.LipSync => TimelineAddKind.LipSync,
        _ => null,
    };

    /// <summary>The kind's name, such as "Sound", or the magic for a kind the schema lacks.</summary>
    public static string KindName(string magic) => TmbEntrySchema.Find(magic)?.Name ?? magic;

    /// <summary>
    /// A short readable name for an event: the file name for a path, a readable motion name for an
    /// expression or lip sync, the model for a prop and the kind's name otherwise. Lips made from a sound of <paramref name="doc"/>
    /// are named after it.
    /// </summary>
    public static string EventLabel(TimelineEvent ev, TimelineDocument? doc = null)
    {
        if (doc != null && LipSyncLinks.SoundOf(doc, ev) is { } sound)
            return LipSyncLinks.Label(sound);
        var values = ev.Values ?? ImmutableDictionary<string, double>.Empty;
        switch (ev.Magic)
        {
            case "C009" or "C010" when ev.Path.Length > 0:
                return ev.Lane is TimelineLane.Expression or TimelineLane.LipSync ? TimelineCatalogBuilder.Readable(ev.Path) : ev.Path;
            case "C198" or "C043":
                return PropModel(values.GetValueOrDefault("Model"), values.GetValueOrDefault("Body"), values.GetValueOrDefault("Variant"));
            case "C031":
                return "Prop animation " + Whole(values.GetValueOrDefault("WeaponTimeline"));
            case "C094":
                var from = values.GetValueOrDefault("StartVisibility");
                var to = values.GetValueOrDefault("EndVisibility");
                return to > from ? "Fade in" : to < from ? "Fade out" : "Hide";
        }
        if (ev.Path.Length > 0)
        {
            var name = Path.GetFileNameWithoutExtension(ev.Path.Replace('\\', '/').Split('/')[^1]);
            return name.Length > 0 ? name : ev.Path;
        }
        return KindName(ev.Magic);
    }

    /// <summary>A prop model the way the catalog lists them: "w1962 b0001 v1".</summary>
    public static string PropModel(double model, double body, double variant) =>
        $"w{Whole(model).PadLeft(4, '0')} b{Whole(body).PadLeft(4, '0')} v{Whole(variant)}";

    /// <summary>"1.2s · frame 36".</summary>
    public static string FrameText(int frames) => $"{TimelineText.Seconds(frames)} · frame {Whole(frames)}";

    /// <summary>"1s · 30 frames"; durations past the TMB range mean "until the end" in mods.</summary>
    public static string DurationText(int frames) => frames > TimelineDocument.MaxFrames
        ? "until the end"
        : $"{TimelineText.Seconds(frames)} · {Whole(frames)} {(frames == 1 ? "frame" : "frames")}";

    /// <summary>How long a face without time control shows (see <see cref="TimelineDocument.Holds"/>).</summary>
    public static string HoldText(TimelineDocument doc, TimelineEvent ev) =>
        doc.HeldEnd(ev) < doc.Length ? "Holds until the next expression" : "Holds until the end";

    /// <summary>A face's fade into the face that takes over (see <see cref="TimelineDocument.FadeOut"/>).</summary>
    public static string FadeOutText(string by, int frames) => $"Fades into {by} over {DurationText(frames)}";

    /// <summary>
    /// A face's fade in over the face playing as it starts (see <see cref="TimelineDocument.FadeIn"/>): its length, or how far it gets
    /// when the face ends before the fade does.
    /// </summary>
    public static string FadeInText(string over, int from, int to, int end) => end >= to
        ? $"Fades in from {over} over {DurationText(to - from)}"
        : $"Fades in from {over}, reaching {Math.Round(TimelineDocument.FadeWeight((end - from) / (float)(to - from)) * 100)}% before it ends";

    /// <summary>How long a kept face shows (see <see cref="TimelineDocument.Kept"/>).</summary>
    public const string KeptText = "Stays after the timeline ends until another expression replaces it";

    /// <summary>How long a looping face loops (see <see cref="TimelineDocument.Loops"/>), then what it does.</summary>
    public static string LoopText(TimelineEvent ev) =>
        $"Loops for about {LoopMinutes(ev)} minutes, then returns to neutral";

    /// <summary>The minutes a face starting at <paramref name="ev"/>'s start loops: up to the last frame a timeline reaches.</summary>
    public static int LoopMinutes(TimelineEvent ev) =>
        (int)Math.Max(1, Math.Round((TimelineDocument.MaxFrames - ev.Start) / (double)TimelineDocument.Fps / 60));

    /// <summary>
    /// The Keep switch's tooltip. A moving face (a mod's animated one) loops on an expression's
    /// timeline; anywhere else, or when <paramref name="tooShort"/> to loop, it holds still once kept.
    /// </summary>
    public static string KeepTip(TimelineEvent ev, bool moves, bool loops, bool tooShort = false) =>
        loops ? $"Keep this face on after the expression ends. Loops for about {LoopMinutes(ev)} minutes, then returns to neutral unless another expression replaces it."
        : tooShort ? "Keep this face on after the timeline ends, until another expression replaces it. It holds still once kept. " + TimelineDocument.TooShortToLoop
        : moves ? "Keep this face on after the timeline ends, until another expression replaces it. It holds still once kept."
        : "Keep this face on after the timeline ends, until another expression replaces it.";

    /// <summary>"2.5s · 75 frames", with the old length when it changed.</summary>
    public static string LengthText(TimelineDocument doc)
    {
        var text = $"{TimelineText.Seconds(doc.Length)} · {Whole(doc.Length)} frames";
        return doc.LengthChanged ? $"{text} · was {TimelineText.Seconds(doc.SourceLength)}" : text;
    }

    /// <summary>
    /// A note when the file's header gives another length than the motion's (mods only), which a save fixes, or null.
    /// It hides while the length is changed, when the motion's loaded length no longer holds.
    /// </summary>
    public static string? HeaderNote(TimelineDocument doc) =>
        doc.LengthChanged || doc.HeaderLength == doc.SourceLength
            ? null
            : doc.HeaderLength < 0
                ? "The file's header gives an endless length (-1). It stays that way."
                : $"The file's header says {TimelineText.Seconds(doc.HeaderLength)}, but the motion lasts {TimelineText.Seconds(doc.SourceLength)}. Saving fixes it.";

    /// <summary>A field's value as read-only text.</summary>
    public static string FieldText(TimelineField field, double value)
    {
        switch (field.Kind)
        {
            case TimelineFieldKind.Bool:
                return value != 0 ? "Yes" : "No";
            case TimelineFieldKind.Choice:
                foreach (var (label, option) in field.Options)
                    if (option == value)
                        return label;
                return Whole(value);
            case TimelineFieldKind.Flags:
                var bits = (long)value;
                var names = new List<string>();
                foreach (var (label, option) in field.Options)
                    if ((bits & (long)option) != 0)
                        names.Add(label);
                return names.Count == 0 ? "None" : string.Join(", ", names);
            case TimelineFieldKind.Float:
                return value.ToString("0.###", CultureInfo.InvariantCulture);
            default:
                return Whole(value);
        }
    }

    /// <summary>
    /// What stops a save, shown above the Save button; null when nothing does. Events past the end
    /// only warn (see <see cref="PastEndWarning"/>).
    /// </summary>
    public static string? SaveProblem(bool editable, string? readOnlyReason, bool inPlace, bool canReplace, bool lengthChanged,
        SkeletonResolution? resolution, bool motionChanged = false)
    {
        if (!editable)
            return readOnlyReason ?? "This timeline can't be edited.";
        if (inPlace && !canReplace)
            return NoWritableSource;
        // A new length and bone layers both bake the motion, on the skeleton the clip was made for.
        if ((lengthChanged || motionChanged) && resolution is not { State: SkeletonResolutionState.Matched, Selected: not null })
            return resolution?.Reason ?? (lengthChanged
                ? "Choose the skeleton this animation was made for before changing its length."
                : "Choose the skeleton this animation was made for before changing its motion.");
        return null;
    }

    /// <summary>
    /// The bones a symmetry layer in <paramref name="doc"/> copies onto when saved, as the bake finds them:
    /// pairs the clip tracks or an earlier layer moves, on <paramref name="skeleton"/>, the editing skeleton. None
    /// before it is known, or for a picked bone the skeleton lacks, which applying the layer reports.
    /// </summary>
    private static IEnumerable<string> CopiedBones(TimelineDocument doc, MotionLayer layer, AnimationClip clip, SkeletonDescription? skeleton)
    {
        if (skeleton == null)
            return [];
        try
        {
            var moving = MotionSymmetry.Animated(skeleton, AnimationBones.TracksOn(clip, skeleton), doc.Motion, doc.Motion.IndexOf(layer));
            return [.. MotionSymmetry.Plan(skeleton, layer, moving).Pairs.Select(pair => skeleton.Bones[pair.Target].Name)];
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    /// <summary>
    /// The bones a match can move off rest when saved: the loop's within the layer's limit that <paramref name="skeleton"/>,
    /// the editing skeleton, has and the loop holds away from their rest pose. None before the skeleton is known.
    /// </summary>
    public static IEnumerable<string> MatchedBones(MotionLayer layer, AnimationClip clip, SkeletonDescription? skeleton)
    {
        if (layer.Fix is not { LoopFirst: { } first, LoopSecond: { } second } || skeleton == null)
            return [];
        return skeleton.Bones.Where(bone => (layer.Bones.IsEmpty || layer.Bones.Contains(bone.Name)) &&
                first.TryGetValue(bone.Name, out var at) && second.TryGetValue(bone.Name, out var next) &&
                !(AtRest(at, bone.Reference) && AtRest(next, bone.Reference)))
            .Select(bone => bone.Name);
    }

    // The loose end of the bake's own "no track" comparison: a loop pose read back from a decode is a little off rest.
    private static bool AtRest(BoneTransform value, BoneTransform rest) =>
        Vector3.Distance(value.Position, rest.Position) <= 1e-5f &&
        1 - Math.Abs(Quaternion.Dot(Quaternion.Normalize(value.Rotation), Quaternion.Normalize(rest.Rotation))) <= 1e-5f;

    /// <summary>The finger and thumb bones a hand layer turns on <paramref name="skeleton"/>; none before the skeleton is known.</summary>
    public static IEnumerable<string> HandBones(MotionHand hand, SkeletonDescription? skeleton) =>
        skeleton != null
            ? HandSides(hand.Side).SelectMany(side => HandRig.For(skeleton, side)?.Chains ?? []).SelectMany(chain => chain.Bones).Select(bone => skeleton.Bones[bone].Name)
            : [];

    /// <summary>The sides a hand layer set to <paramref name="side"/> shapes.</summary>
    public static MotionSide[] HandSides(MotionHandSide side) => side switch
    {
        MotionHandSide.Both => [MotionSide.Left, MotionSide.Right],
        MotionHandSide.Left => [MotionSide.Left],
        _ => [MotionSide.Right],
    };

    /// <summary>
    /// The bones a pin layer changes when saved: each pin's bone and the bones it bends, on <paramref name="skeleton"/>,
    /// the editing skeleton. None before the skeleton is known, or for a pin the skeleton can't resolve, which applying
    /// the layer reports.
    /// </summary>
    public static IEnumerable<string> PinnedBones(MotionLayer layer, SkeletonDescription? skeleton)
    {
        if (skeleton == null)
            return [];
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var pin in PinLayers.Acting(layer))
            try
            {
                names.UnionWith(PinLayers.Changed(skeleton, pin).Select(bone => skeleton.Bones[bone].Name));
            }
            catch (InvalidDataException)
            {
                // Applying the layer reports the missing bone.
            }
        return names;
    }

    /// <summary>
    /// The bones a link or penetration layer may change when saved (<see cref="MotionLinks.Moved"/>, <see cref="MotionPenetrations.Moved"/>),
    /// on <paramref name="skeleton"/>, the editing skeleton. None before the skeleton is known, or for a layer the skeleton can't resolve,
    /// which applying the layer reports.
    /// </summary>
    public static IEnumerable<string> LinkedBones(MotionLayer layer, SkeletonDescription? skeleton)
    {
        if (skeleton == null)
            return [];
        try
        {
            var moved = layer.Kind switch
            {
                MotionLayerKind.Penetration => MotionPenetrations.Moved(skeleton, layer),
                MotionLayerKind.Impact => MotionImpacts.Moved(skeleton, layer),
                MotionLayerKind.Jiggle => MotionJiggles.Moved(skeleton, layer),
                MotionLayerKind.Tail => MotionTails.Moved(skeleton, layer),
                _ => MotionLinks.Moved(skeleton, layer),
            };
            return moved.Select(bone => skeleton.Bones[bone].Name).ToArray();
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    /// <summary>
    /// Whether <paramref name="layer"/> may change the motion as the views read it: a link, a look at a partner or a penetration, once it
    /// is on with a pull, whether or not its partner's track is there (<see cref="MotionLinks.MayChange"/>, <see cref="MotionLooks.MayChange"/>,
    /// <see cref="MotionPenetrations.MayChange"/>), any other kind when it is active.
    /// </summary>
    private static bool MayChange(MotionLayer layer) =>
        layer.Kind == MotionLayerKind.Link ? MotionLinks.MayChange(layer)
        : MotionEvaluator.Active(layer) || MotionLooks.MayChange(layer) || MotionPins.MayChange(layer) || MotionPenetrations.MayChange(layer) ||
          MotionImpacts.MayChange(layer);

    /// <summary>
    /// What stops saving with <paramref name="doc"/>'s bones left out and a repair onto <paramref name="repair"/>,
    /// as the old rebakes refused them; null when nothing does. Bone layers on a bone left out would be lost,
    /// and a repair onto the skeleton the clip was already made for changes nothing. The layers are read on
    /// <paramref name="editing"/>, the editing skeleton; the repair's standard is <paramref name="model"/>'s (null: the clip's own race).
    /// </summary>
    public static string? BonesProblem(TimelineDocument doc, AnimationClip clip, SkeletonDescription? editing, SkeletonStandard? repair, string? model = null)
    {
        var excluded = doc.ExcludedBones;
        if (AnimationBones.Problem(clip, excluded) is { } exclusion)
            return exclusion;
        if (!excluded.IsEmpty)
        {
            var left = excluded.ToHashSet(StringComparer.Ordinal);
            var moved = doc.Motion.Where(MayChange)
                .SelectMany(layer => layer.Kind switch
                {
                    MotionLayerKind.Link or MotionLayerKind.Penetration or MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail =>
                        LinkedBones(layer, editing),
                    MotionLayerKind.Fix when layer.Fix is { Kind: MotionFixKind.HandShape, Hand: { } hand } => HandBones(hand, editing),
                    MotionLayerKind.Fix when layer.Fix?.Kind == MotionFixKind.ResetRoot =>
                        editing?.Bones.Where(bone => bone.Parent < 0).Select(bone => bone.Name) ?? Enumerable.Empty<string>(),
                    MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Swing or MotionLayerKind.Smooth or MotionLayerKind.Noise or
                        MotionLayerKind.LookAt or MotionLayerKind.Repeat => layer.Bones.AsEnumerable(),
                    MotionLayerKind.Symmetry => CopiedBones(doc, layer, clip, editing),
                    MotionLayerKind.Pin => PinnedBones(layer, editing),
                    MotionLayerKind.Idle => MotionIdles.Moved(layer),
                    MotionLayerKind.CopyMotion => MotionCopies.Moved(layer),
                    MotionLayerKind.ExpressionMix => MotionExpressionMixes.Moved(layer),
                    MotionLayerKind.MouthShapes => editing is { } shaped ? MotionMouths.Moved(layer, shaped) : MotionMouths.Moved(layer),
                    MotionLayerKind.Balance => MotionBalances.Moved.AsEnumerable(),
                    _ => layer.Keys.SelectMany(key => key.Bones.Keys),
                })
                .Where(left.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (moved.Length > 0)
                return $"Bone layers move {string.Join(", ", moved.Take(3).Select(AnimationPresentation.BoneName))}" +
                       (moved.Length > 3 ? $" and {moved.Length - 3} more" : "") + ", which you unticked under Bones. Tick it again or remove it from the layer.";
        }
        if (repair is not { } target)
            return null;
        var name = AnimationBones.StandardName(target);
        if (AnimationBones.Plan(clip, target, excluded, model) is not { } plan)
            return $"No {name} skeleton was found for this animation's model.";
        if (plan.Kept.IsEmpty)
            return $"None of the bones this animation moves are on the {name} skeleton.";
        // The clip's own skeleton, not the editing one: with a repair or a rebuild that is the target itself. A rebuild
        // still changes the race.
        if (model == null && excluded.IsEmpty && clip.Resolution?.Selected?.Skeleton.Fingerprint == plan.Target.Skeleton.Fingerprint)
            return $"The animation was already made for the {name} skeleton. Choose Keep its own.";
        return null;
    }

    /// <summary>
    /// A warning about events that start at or after the motion's end, or null when none do. Vanilla
    /// never has any; whether the game still plays them is untested, so the warning doesn't promise.
    /// </summary>
    public static string? PastEndWarning(TimelineDocument doc)
    {
        var count = TimelineEdits.PastEnd(doc).Length;
        return count switch
        {
            0 => null,
            1 => "1 event starts after the end and may not play.",
            _ => $"{Whole(count)} events start after the end and may not play.",
        };
    }

    /// <summary>The warning about effects that stop although the animation goes on, or null when none do.</summary>
    public static string? EffectLoopWarning(ImmutableArray<TimelineEffectCheck.Problem> problems)
    {
        var names = problems.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count switch
        {
            0 => null,
            1 => string.Join(" ", problems.Select(p => p.Text)),
            _ => $"{Whole(names.Count)} effects stop{(problems.All(p => p.FirstLoop) ? " after their first loop" : "")}: {string.Join(", ", names)}.",
        };
    }

    /// <summary>
    /// The catalog key for a clip: the player's face skeleton among the loaded files, else the clip's
    /// race with face <see cref="DefaultFace"/>, so sounds, effects and props still list. Null when
    /// the clip names no human race.
    /// </summary>
    public static TimelineCatalogKey? CatalogKey(IEnumerable<string> loadedPaths, string clipGamePath, string? modRoot)
    {
        foreach (var path in loadedPaths)
            if (path.Contains("/skeleton/face/", StringComparison.OrdinalIgnoreCase) &&
                TimelineCatalogKey.FromFaceSkeleton(path, SafeRoot(modRoot)) is { } key)
                return key;
        if (RaceOf(clipGamePath) is not { } race)
            return null;
        try { return new TimelineCatalogKey(race, DefaultFace, SafeRoot(modRoot)); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The open clip's file is no longer the one the game plays (<see cref="ChangedCapture"/>, <see cref="ResolvesElsewhere"/>).</summary>
    public const string FileChanged = PlaybackRules.FileChanged;

    /// <summary>
    /// The banner over a clip whose file changed: the unsaved edits stay on the file read, so it names the mod In place still saves
    /// into (user ruling 2026-11-19); <see cref="FileChanged"/> alone for a file In place can't write, such as the game's own.
    /// </summary>
    public static string FileChangedBanner(AnimationResource read) =>
        AnimationResources.CanReplace(read) && (read.ModName ?? read.ModDirectory) is { Length: > 0 } mod
            ? $"{FileChanged} In place saves to {mod}."
            : FileChanged;

    /// <summary>
    /// Whether the collection now resolves <paramref name="read"/>'s game path to <paramref name="resolved"/>, another file than the
    /// one read: a mod switched on or off. Null when it can't tell: a preview's temporary file stands in for the clip's while it shows.
    /// </summary>
    public static bool? ResolvesElsewhere(string resolved, AnimationResource read)
    {
        if (AnimationPreviewRules.IsPreviewFile(resolved))
            return null;
        return !string.Equals(FileKey(resolved), FileKey(read.ResolvedPath), StringComparison.OrdinalIgnoreCase);
    }

    // A mod's file by its full path; the game's own (or a file swap's) by its game path.
    private static string FileKey(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : path.Replace('\\', '/');

    /// <summary>
    /// What changed under the open clip, which closing the changed-file banner hides it for: the file the game plays now
    /// (<see cref="FileKey"/>), and its hash when the listener heard it.
    /// </summary>
    public readonly record struct FileChange(string Path, string? Hash);

    /// <summary>
    /// The change the banner shows for: the file <paramref name="heard"/> (<see cref="ChangedCapture"/>) heard for the clip, else
    /// <paramref name="resolvedNow"/>, where the collection resolves it now (<see cref="ResolvesElsewhere"/>).
    /// </summary>
    public static FileChange ChangeOf(AnimationTimelineSource current, AnimationCapture? heard, string? resolvedNow) =>
        heard != null && SourceOf(current, heard) is { } file
            ? new FileChange(FileKey(file.ResolvedPath), file.Hash)
            : new FileChange(FileKey(resolvedNow ?? ""), null);

    /// <summary>
    /// Whether the changed-file banner shows for <paramref name="change"/> (user ruling 2026-11-23): not while the workspace's actor is
    /// gone, as there is nothing to reload onto; not for the change it was closed for (<paramref name="closed"/>, null for none), the
    /// same file whether heard or only resolved there. A different change shows it and lets the closed one go; a file only resolved
    /// when closed takes the hash heard later, so a change of that file's contents shows it again.
    /// </summary>
    public static bool ShowsFileChanged(bool actorGone, FileChange change, ref FileChange? closed)
    {
        if (actorGone)
            return false;
        if (closed is not { } was)
            return true;
        if (string.Equals(was.Path, change.Path, StringComparison.OrdinalIgnoreCase) &&
            (was.Hash == null || change.Hash == null || was.Hash == change.Hash))
        {
            if (was.Hash == null && change.Hash != null)
                closed = change;
            return false;
        }
        closed = null;
        return true;
    }

    /// <summary>
    /// The newest capture of <paramref name="current"/>'s clip in <paramref name="history"/> (newest first) when it heard a
    /// file other than the one read and the one opened: the file changed in the mods since. Null when unknown or unchanged.
    /// Captures that heard a preview's temporary file are skipped: after a preview stops, the character goes back to its
    /// idle, so the capture heard during the preview stays the clip's newest (seen in game 2026-10-14). With <paramref name="readUtc"/>, when
    /// the read the clip came from began: a newest capture heard before it can't say the game plays another file now (in game 2026-11-26: a
    /// clip opened from the game's file, read from a first mod the listener heard, then saved into a second and read again, showed the banner
    /// for the first mod's capture).
    /// </summary>
    public static AnimationCapture? ChangedCapture(IEnumerable<AnimationCapture> history, AnimationTimelineSource current, DateTime? readUtc = null)
    {
        var newest = history.FirstOrDefault(capture => capture.Id == current.Capture.Id &&
                                                       !AnimationPreviewRules.IsPreviewFile(SourceOf(current, capture)?.ResolvedPath));
        return newest != null && !(newest.CapturedUtc < readUtc) && SourceOf(current, newest)?.Hash is { Length: > 0 } hash &&
               hash != current.Resource.Hash && hash != SourceOf(current, current.Capture)?.Hash
            ? newest
            : null;
    }

    /// <summary>
    /// The capture a Reload waiting since it played the clip at <paramref name="playedUtc"/> opens: the clip's newest capture in
    /// <paramref name="history"/>, heard since that play, when it heard a file other than the one read. Unlike <see cref="ChangedCapture"/>
    /// the file opened counts: the Reload's redraw made the game load what the collection resolves now, so after a save into a mod
    /// that is then switched off, the game's file comes back (seen in game 2026-11-23). Null while it redraws (no play yet), and for
    /// captures from before the play; preview files are skipped as in <see cref="ChangedCapture"/>.
    /// </summary>
    public static AnimationCapture? ReloadCapture(IEnumerable<AnimationCapture> history, AnimationTimelineSource current, DateTime? playedUtc)
    {
        if (playedUtc is not { } played)
            return null;
        var newest = history.FirstOrDefault(capture => capture.Id == current.Capture.Id &&
                                                       !AnimationPreviewRules.IsPreviewFile(SourceOf(current, capture)?.ResolvedPath));
        return newest != null && newest.CapturedUtc >= played && SourceOf(current, newest)?.Hash is { Length: > 0 } hash &&
               hash != current.Resource.Hash
            ? newest
            : null;
    }

    /// <summary>The file <paramref name="capture"/> heard for the open clip: an expression's own timeline, else the clip's animation.</summary>
    private static AnimationResource? SourceOf(AnimationTimelineSource current, AnimationCapture capture) =>
        current.Standalone
            ? capture.ExpressionTimeline is { } timeline && timeline.GamePath == current.Resource.GamePath ? timeline : null
            : capture.Sources.FirstOrDefault(resource => resource.GamePath == current.Clip.GamePath);

    /// <summary>The race number in a chara/human/cXXXX/ path, or null.</summary>
    public static ushort? RaceOf(string gamePath)
    {
        var parts = gamePath.Replace('\\', '/').Split('/');
        for (var i = 0; i + 2 < parts.Length; i++)
            if (parts[i].Equals("chara", StringComparison.OrdinalIgnoreCase) && parts[i + 1].Equals("human", StringComparison.OrdinalIgnoreCase) &&
                parts[i + 2] is { Length: 5 } race && race[0] is 'c' or 'C' &&
                ushort.TryParse(race.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is > 0 and <= 9999)
                return code;
        return null;
    }

    /// <summary>
    /// The files a save or preview packages: every file of each import whose game path an event of
    /// <paramref name="doc"/> still uses. Imports nothing uses any more are left out. Two imports
    /// needing different files at one path (effects name their textures' paths themselves) are
    /// refused rather than letting one silently replace the other.
    /// </summary>
    public static ImmutableDictionary<string, byte[]> AddedFiles(TimelineDocument doc, IEnumerable<TimelineImport> imports)
    {
        var files = ImmutableDictionary.CreateBuilder<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var import in Used(doc, imports))
            foreach (var (gamePath, bytes) in import.Files)
            {
                if (files.TryGetValue(gamePath, out var other) && !other.AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException($"Two imports need different files at {gamePath}. Remove one of them.");
                files[gamePath] = bytes;
            }
        return files.ToImmutable();
    }

    /// <summary>
    /// The private copies of the props <paramref name="doc"/> took from other mods (see <see cref="PropCopies.Of"/>), which
    /// a save packages beside the animation: their files, and the material version folders that share each material.
    /// A snapshot file gone or unreadable gives <c>Error</c>, the save's failure text, and nothing to add.
    /// </summary>
    public static (ImmutableDictionary<string, byte[]> Files, ImmutableDictionary<string, string> Aliases, string? Error) PropAdded(
        TimelineDocument doc, Func<string, byte[]?> game)
    {
        try
        {
            var copy = PropCopies.Of(doc, game);
            return (copy.Files, copy.Aliases, null);
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return (ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, string>.Empty, e.Message);
        }
    }

    /// <summary>
    /// For the files <see cref="AddedFiles"/> packages that are edited copies, the game path of the
    /// file each copies (<see cref="TimelineImport.Beside"/>), so a save maps them where it is.
    /// </summary>
    public static ImmutableDictionary<string, string> AddedBeside(TimelineDocument doc, IEnumerable<TimelineImport> imports)
    {
        var beside = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var import in Used(doc, imports))
            foreach (var (gamePath, original) in import.Beside ?? ImmutableDictionary<string, string>.Empty)
                if (import.Files.ContainsKey(gamePath))
                    beside[gamePath] = original;
        return beside.ToImmutable();
    }

    /// <summary>
    /// How each added copy the save packages is built again from its original as the save finds it
    /// (<see cref="TimelineImport.Rebuild"/>), by game path, for the imports <paramref name="doc"/> uses.
    /// </summary>
    public static ImmutableDictionary<string, Func<byte[], byte[]>> AddedRebuild(TimelineDocument doc, IEnumerable<TimelineImport> imports)
    {
        var rebuild = ImmutableDictionary.CreateBuilder<string, Func<byte[], byte[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var import in Used(doc, imports))
            foreach (var (gamePath, build) in import.Rebuild ?? ImmutableDictionary<string, Func<byte[], byte[]>>.Empty)
                if (import.Files.ContainsKey(gamePath))
                    rebuild[gamePath] = build;
        return rebuild.ToImmutable();
    }

    /// <summary>The imports whose game path an event of <paramref name="doc"/> uses.</summary>
    internal static IEnumerable<TimelineImport> Used(TimelineDocument doc, IEnumerable<TimelineImport> imports)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!doc.Events.IsDefault)
            foreach (var ev in doc.Events)
                if (ev.Path.Length > 0)
                    used.Add(ev.Path);
        return imports.Where(import => used.Contains(import.GamePath));
    }

    /// <summary>
    /// A game path typed for a sound or effect, lowercased with forward slashes; null with a short
    /// reason when it is not one the game can load or has the wrong extension.
    /// </summary>
    public static string? GamePath(string text, TimelineAddKind kind, out string? error)
    {
        error = null;
        var extension = kind switch { TimelineAddKind.Sound => ".scd", TimelineAddKind.Effect => ".avfx", _ => null };
        if (extension == null)
        {
            error = "Only sounds and effects take a game path.";
            return null;
        }
        var path = text.Trim().Trim('"').Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (path.Length == 0)
        {
            error = "Enter a game path first.";
            return null;
        }
        if (!path.EndsWith(extension, StringComparison.Ordinal))
        {
            error = $"The {AddKindName(kind).ToLowerInvariant()} path must end in {extension}.";
            return null;
        }
        if (!AnimationDependencies.SafeGamePath(path))
        {
            error = "The game can't load that path. Use letters, digits, / _ - and . only.";
            return null;
        }
        return path;
    }

    /// <summary> A library folder typed for new sounds or effects, as a game path folder; null with the reason when the game can't load files there. </summary>
    public static string? LibraryFolder(string text, TimelineAddKind kind, out string? error)
    {
        var folder = text.Trim().Trim('"').Replace('\\', '/').Trim('/');
        error = folder.Length == 0 ? "Enter a folder first." : null;
        if (error != null || GamePath($"{folder}/x{(kind == TimelineAddKind.Sound ? ".scd" : ".avfx")}", kind, out error) is not { } path)
            return null;
        return path[..path.LastIndexOf('/')];
    }

    /// <summary>The clip band's legend.</summary>
    public const string ClipLegend = "Clip";

    /// <summary>The clip band's right-click menu: cut at the pointer, remove to the part's end or from its start, remove the part, play it again.</summary>
    public static readonly ImmutableArray<string> ClipMenu = ["Cut here", "Remove from here to the end", "Remove from the start to here", "Remove part", "Repeat part"];

    /// <summary>A part's label on the clip band: the motion's own frames it keeps, "again" when <paramref name="again"/> (it plays
    /// them a second time), with its speed when it plays slower or faster, or for a blend part how long the blend is.</summary>
    public static string PartLabel(MotionPart part, double frames, bool again)
    {
        if (part.Blend)
            return string.Create(CultureInfo.InvariantCulture, $"Blend, {frames:0} frames");
        var range = again ? $"{part.From} - {part.To} again" : $"{part.From} - {part.To}";
        return part.Stretch != 1 ? $"{range} · {SpeedPercent(part.Stretch)}" : range;
    }

    /// <summary>The Length popup's row for what a longer clip does, and its two buttons: stretch the motion, or play it again.</summary>
    public const string Longer = "Longer";

    public static readonly ImmutableArray<string> LongerChoices = ["Stretch the motion", "Play it again"];

    public const string StretchTip = "Stretches the motion to fill the new frames.";

    public const string PlayOnTip = "Plays the motion again from its start to fill the new frames.";

    /// <summary>The Length field's tooltip: with Play it again on, a shorter length cuts the end instead of squeezing.</summary>
    public static string LengthTip(bool playOn) => playOn
        ? "Plays the motion again to reach this length. A shorter length cuts the end. Press Enter to apply."
        : "Stretches the motion to this length. Press Enter to apply, or drag the ruler's end.";

    /// <summary>The ruler end's tooltip.</summary>
    public static string LengthHandleTip(bool playOn) => playOn
        ? "Drag to change the length. Shorter cuts the end."
        : "Drag to change the length.";

    /// <summary>The header's length readout tooltip once the length changed: only stretching resamples.</summary>
    public static string NewLengthTip(bool playOn) => playOn
        ? "The new length. Click to change it."
        : "The new length. Saving resamples the motion to match. Click to change it.";

    /// <summary>Why a repeat or Play it again did nothing: the clip would pass 10 minutes.</summary>
    public const string RepeatTooLong = "That would make the clip longer than 10 minutes.";

    /// <summary>Why Play it again did nothing: a short clip would play again too many times.</summary>
    public const string RepeatTooManyParts = "That would repeat the clip too many times.";

    /// <summary>Why a timing edit did nothing: an actor whose clip is linked is reading or saving.</summary>
    public static string TimingBusy(string name) => $"{name}'s clip is busy.";

    /// <summary>Why a timing edit did nothing: a linked clip's motion keys are still being found.</summary>
    public static string TimingKeysUnknown(string name) => $"{name}'s motion keys are still being found.";

    /// <summary>Why a timing edit did nothing: a linked clip refused it, for <paramref name="reason"/>.</summary>
    public static string TimingRefusedOn(string name, string reason) => $"{name}'s clip: {reason}";

    /// <summary>Why a timing edit did nothing: on a linked clip it would come out different.</summary>
    public static string TimingMismatch(string name) => $"{name}'s clip can't apply this edit.";

    /// <summary>A linked undo also took back <paramref name="steps"/> later edits on <paramref name="name"/>'s clip.</summary>
    public static string TimingAlsoUndid(string name, int steps) => steps == 1 ? $"Also undid 1 later edit on {name}." : $"Also undid {steps} later edits on {name}.";

    /// <summary>A linked undo or redo the other clips can't follow any more (unlinked, reopened).</summary>
    public const string TimingUndoneHereOnly = "Undone on this clip only.";

    /// <summary>A linked redo the other clips can't follow any more (unlinked, reopened).</summary>
    public const string TimingRedoneHereOnly = "Redone on this clip only.";

    /// <summary>The clip band's chain marker: the actors whose clips share this clip's timing.</summary>
    public static string TimingLinkedWith(IEnumerable<string> names) => $"Timing linked with {string.Join(", ", names)}";

    /// <summary>The clip menu item that stops this clip's timing link.</summary>
    public const string UnlinkTiming = "Unlink timing";

    /// <summary>Why a cut, a repeat or a Motion keys edit did nothing: the layer's changes need its keys, which are still being searched.</summary>
    public const string MotionKeysPending = "Motion keys are still being found.";

    /// <summary>Why Reverse timing did nothing on the Motion keys layer.</summary>
    public const string MotionKeysOrder = "Motion keys can't change order.";

    /// <summary>The layer menu's item that adds a key pose to the Motion keys layer at the playhead, and its tooltip.</summary>
    public const string AddMotionKeyName = "Add key at the playhead";

    public const string AddMotionKeyTip = "Adds a key pose for every moving bone.";

    /// <summary>
    /// The Motion keys layer's summary line: its bones, its key poses and the user's changes, counted by kind for key poses then
    /// bone keys ("2 key poses moved, 1 added · 1 bone key deleted"), then the keys posed. Pins hold a key's value in place and aren't
    /// the user's. On a clip that <paramref name="loops"/> the first and last frames are one key, posed together, so they count once.
    /// </summary>
    public static string MotionKeysSummary(int bones, int poses, MotionLayer layer, bool loops = false)
    {
        bool Posed(MotionKey key) => key.Bones.Values.Any(value => !MotionKeyPlans.IsIdentity(value));
        var posed = layer.Keys.Count(Posed);
        if (loops && layer.End > 0 && layer.Keys.Any(key => key.Frame == 0 && Posed(key)) && layer.Keys.Any(key => key.Frame == layer.End && Posed(key)))
            posed--;
        return MotionKeysSummary(bones, poses, layer.Timing ?? new MotionKeyTiming(), posed);
    }

    /// <summary>
    /// <see cref="MotionKeysSummary(int, int, MotionLayer, bool)"/> from the layer's <paramref name="timing"/> and how many of its keys
    /// carry a value change, <paramref name="posed"/> ("3 keys posed"), after the timing's changes.
    /// </summary>
    public static string MotionKeysSummary(int bones, int poses, MotionKeyTiming timing, int posed = 0)
    {
        // Per key poses (0) and bone keys (1): moved, added, deleted.
        var counts = new int[2, 3];
        foreach (var move in timing.Moves)
            if (move.Change is MotionKeyChange.Moved or MotionKeyChange.Added or MotionKeyChange.Deleted)
                counts[move.Bone == null ? 0 : 1, (int)move.Change]++;
        var groups = new List<string>();
        for (var target = 0; target < 2; target++)
        {
            var parts = new List<string>();
            for (var change = 0; change < 3; change++)
            {
                if (counts[target, change] is var count and > 0)
                {
                    var verb = (MotionKeyChange)change switch { MotionKeyChange.Moved => "moved", MotionKeyChange.Added => "added", _ => "deleted" };
                    parts.Add(parts.Count == 0 ? $"{Counted(count, target == 0 ? "key pose" : "bone key")} {verb}" : $"{Whole(count)} {verb}");
                }
            }
            if (parts.Count > 0)
                groups.Add(string.Join(", ", parts));
        }
        if (posed > 0)
            groups.Add($"{Counted(posed, "key")} posed");
        return $"{Counted(bones, "bone")} · {Counted(poses, "key pose")} · " + (groups.Count == 0 ? "No changes yet" : string.Join(" · ", groups));
    }

    /// <summary>"1 bone", "43 bones".</summary>
    private static string Counted(int count, string thing) => count == 1 ? $"1 {thing}" : $"{Whole(count)} {thing}s";

    /// <summary>
    /// The tooltip while a key of the Motion keys layer is dragged, on two lines: where a key pose (<paramref name="bone"/> null) or
    /// one bone's key is and was, and what retimes.
    /// </summary>
    public static string MotionKeyDragText(int frame, int was, string? bone) => bone == null
        ? string.Create(CultureInfo.InvariantCulture, $"Frame {frame} (was {was}).\nThe motion around it stretches.")
        : string.Create(CultureInfo.InvariantCulture, $"{bone}: frame {frame} (was {was}).\nOnly this bone retimes.");

    /// <summary>A part's speed as a percentage of normal: 100 over its stretch, so 6 frames played over 18 is 33%.</summary>
    public static string SpeedPercent(double stretch) => string.Create(CultureInfo.InvariantCulture, $"{100 / stretch:0}%");

    /// <summary>The part panel's length field for a part that plays its own motion, and its button back to stretch 1.</summary>
    public const string PlaysOver = "Plays over";

    public const string NormalSpeed = "Normal speed";

    /// <summary>Added to the clip band's tooltip on the right edge of a part that isn't a blend.</summary>
    public const string StretchEdgeTip = "Shift+drag to play it slower or faster.";

    /// <summary>The part panel's blend button, for a part that plays its own motion and for a blend part.</summary>
    public const string ReplaceWithBlend = "Replace with blend";

    public const string PlayItsMotion = "Play its motion";

    /// <summary>The blend button's tooltip: what it does, or why it can't.</summary>
    public static string BlendTip(bool blend, bool can) => blend
        ? "Plays this part's own motion again."
        : can
            ? "Blends from the previous part into the next over these frames, keeping the same length. (B)"
            : "Only a part between two non-blend parts can be a blend.";

    /// <summary>A blend part's frames in the part panel: where it plays.</summary>
    public static string BlendRange(double start, double end) => string.Create(CultureInfo.InvariantCulture,
        $"Blends from the previous part into the next. Plays at {start:0} to {end:0}.");

    /// <summary>A blend part's length field in the part panel, and its tooltip.</summary>
    public const string BlendFrames = "Blend frames";

    public const string BlendFramesTip = "Blend length. Everything after it shifts, changing the clip length.";

    /// <summary>How a blend part goes from pose to pose, in the part panel.</summary>
    public const string Transition = "Transition";

    public const string TransitionTip = "Natural steps, sits down or gets up as a person would. Direct glides from pose to pose.";

    public static string TransitionName(bool natural) => natural ? "Natural" : "Direct";

    /// <summary>Which foot a natural blend moves first, in the part panel.</summary>
    public const string FirstStep = "First step";

    public static string FirstStepName(FirstStep first) => first switch
    {
        Services.Animations.Motion.FirstStep.Left => "Left",
        Services.Animations.Motion.FirstStep.Right => "Right",
        _ => "Auto",
    };

    public const string TransitionLoading = "Loading game animations";

    /// <summary>What a natural blend came out as, in the part panel; true when it blends directly for lack of frames.</summary>
    public static (string Text, bool Short) TransitionLine(TransitionResult result)
    {
        var (one, other) = result.Steps.LeftFirst ? ("left", "right") : ("right", "left");
        return result.Route switch
        {
            TransitionRoute.Steps => (result.Steps.Count switch
            {
                1 => $"Steps {one}.",
                2 => $"Steps {one}, then {other}.",
                _ => $"Steps {one}, {other}, then {one}.",
            }, false),
            TransitionRoute.InPlace => ("The feet stay in place.", false),
            TransitionRoute.Guide => ($"Follows the game's {result.Guide}.", false),
            TransitionRoute.TooShort => ("Too short. Blends directly.", true),
            TransitionRoute.NeedsGuides => ("Could not load the game's animations. Blends directly.", false),
            _ => ("No natural transition fits. Blends directly.", false),
        };
    }

    /// <summary>Makes a blend that is too short as long as a natural one needs.</summary>
    public static string UseFrames(int frames) => $"Use {frames} frames";

    /// <summary>The clip band's tooltip on a blend part's own edge, and on its neighbour's edge next to it.</summary>
    public const string BlendEdgeTip = "Drag to change the blend length. Everything after it shifts.";

    public const string RollEdgeTip = "Drag to move this edge. Changes the blend without changing the length.";

    /// <summary>A part's body: what a drag does there, and what a right-click and B do.</summary>
    public const string PartMoveTip = "Drag to move this part. A blend fills the gap.";

    public const string FirstPartTip = "The first part has nothing to blend from.";

    public const string ClipBodyTip = "Right-click to cut here or remove before or after. Press B to blend over the selected part.";

    /// <summary>A join panel's note when a blend part is on one side of it.</summary>
    public const string JoinBesideBlend = "The blend next to this join already lines up the motion, so the join does nothing.";

    /// <summary>The ruler's mark where frames were cut out: how many.</summary>
    public static string RemovedMarker(int frames) => $"-{frames}";

    /// <summary>What a cut took with it, for the status line; null when it took nothing.</summary>
    public static string? RemovalStatus(CutRemoval removed)
    {
        var events = removed.Events == 1 ? "1 event" : $"{removed.Events} events";
        var keys = removed.Keys == 1 ? "1 key" : $"{removed.Keys} keys";
        return (removed.Events, removed.Keys) switch
        {
            (0, 0) => null,
            (_, 0) => $"Removed {events} with the cut.",
            (0, _) => $"Removed {keys} with the cut.",
            _ => $"Removed {events} and {keys} with the cut.",
        };
    }

    /// <summary>The loop seam's badge at the end of the clip band.</summary>
    public static string SeamBadge(SeamState state) => state switch
    {
        SeamState.Pops => "Pops",
        SeamState.Stalls => "Stalls",
        _ => "Loops cleanly",
    };

    /// <summary>A pose match's tooltip on the clip band: the frame it repeats and how closely.</summary>
    public static string MatchText(PoseMatch match, int playhead) => string.Create(CultureInfo.InvariantCulture,
        $"Same pose and motion as frame {playhead}: {match.MeanAngle:0.0} deg apart, worst bone {match.WorstAngle:0.0} deg.");

    /// <summary>Under a pose match's tooltip.</summary>
    public const string MatchHint = "Click to go here. Right-click to keep only this loop.";

    /// <summary>A pose match's right-click menu item, and its tooltip: the frames it keeps, the later one playing the first again.</summary>
    public const string KeepLoop = "Keep only this loop";

    public static string KeepLoopTip(int from, int to) => $"Keeps frames {from} to {to}, then the loop starts again. Removes the rest.";

    /// <summary>The jump a join or the seam blends away: the pose gap, the bone that moves farthest, and the speeds on both sides.</summary>
    public static string GapText(JoinGap gap)
    {
        var worst = gap.WorstBone.Length > 0 ? string.Create(CultureInfo.InvariantCulture, $", worst {gap.WorstBone} {gap.WorstAngle:0.0} deg") : "";
        var move = gap.WorstMove * 1000 >= .05f ? string.Create(CultureInfo.InvariantCulture, $"Move gap {gap.WorstMoveBone} {gap.WorstMove * 1000:0.0} mm. ") : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"Pose gap {gap.MeanAngle:0.0} deg{worst}. {move}Speed in {gap.SpeedIn:0.00}, out {gap.SpeedOut:0.00} deg per frame.");
    }

    /// <summary>A greyed-out bone's hover on the Bones map: the bone is on a bigger standard skeleton, picked with <paramref name="choice"/>.</summary>
    public static string WiderBoneHint(string bone, string choice) =>
        $"{bone}\nNot on this animation's skeleton. Choose {choice} under Skeleton in the Timeline window to pose it.";

    /// <summary>
    /// Whether <paramref name="bone"/>, at <paramref name="index"/> on the skeleton a save writes, is another bone on the character's
    /// skeleton <paramref name="live"/> (by index): a track there would move that one. False while the character's skeleton is unknown.
    /// </summary>
    public static bool LandsElsewhere(string bone, int index, IReadOnlyList<string>? live) =>
        live != null && (index >= live.Count || live[index] != bone);

    /// <summary>The hover of a bone that <see cref="LandsElsewhere"/>: what the character has at its index.</summary>
    public static string LandsElsewhereHint(int index, IReadOnlyList<string> live) => index < live.Count
        ? $"At index {index}, your character's skeleton has {AnimationPresentation.BoneName(live[index])}. Keys here would move that bone instead."
        : $"Your character's skeleton has no bone at index {index}. Keys here won't play.";

    /// <summary>The warning while Live plays a rebuilt clip: how many of its bones the clip's own skeleton lacks.</summary>
    public static string LiveUnshown(int bones) =>
        bones == 1 ? "Live can't show 1 bone until you save." : $"Live can't show {bones} bones until you save.";

    /// <summary>Preview's tooltip line when the preview was built from another document or skeleton choice.</summary>
    public const string PreviewStale = "Changed since the last preview. Press Preview again.";

    /// <summary>Preview's tooltip line when edits or a rebuild show on the character only once built.</summary>
    public const string PreviewNeeded = "Press Preview to see your changes.";

    /// <summary>A loop that slows to a stop at its end: over how many frames.</summary>
    public static string StallText(int frames) => $"The motion holds still before the loop starts again (last {frames} frames).";

    /// <summary>Which side of a join its blend changes.</summary>
    public static string PlacementName(JoinPlacement placement) => placement switch
    {
        JoinPlacement.Before => "Before",
        JoinPlacement.After => "After",
        _ => "Centred",
    };

    /// <summary>Under the seam's place when it isn't Before: the loop's own start changes.</summary>
    public const string SeamPlacementNote = "This changes the loop's first frames, which the startup leads into.";

    /// <summary>Under the loop seam's gap when the cut motion runs cleanly into its start and the bone layers make it jump.</summary>
    public const string LayersJumpText = "Bone layers cause this jump.";

    /// <summary>A loop whose end and start move at different speeds: which way the speed jumps.</summary>
    public static string JumpText(float speedIn, float speedOut) => speedIn < speedOut
        ? "The loop restarts faster than it ends."
        : "The loop restarts slower than it ends.";

    /// <summary>The loop seam's ease field in the side panel, its sides and its tooltip.</summary>
    public const string EaseLegend = "Ease";

    public static readonly string[] EaseSides = ["Start", "End"];

    public const string EaseTip = "The faster side slows to match, then catches up over these frames. Length stays the same.";

    /// <summary>A part's frames: the motion's own it keeps, whether it plays them again, and where it plays now.</summary>
    public static string PartRange(MotionPart part, double start, double end, bool again) => string.Create(CultureInfo.InvariantCulture,
        $"Source frames {part.From} to {part.To}{(again ? ", played again." : ".")} Plays at {start:0} to {end:0}.");

    /// <summary>The warning mark's tooltip on a sound that plays across a cut.</summary>
    public const string CrossesCutTip = "This sound plays across a cut.";

    /// <summary>What a sound across a cut does: its audio is cut with the motion, or it plays whole.</summary>
    public static readonly ImmutableArray<string> SoundCutChoices = ["Cut with the motion", "Leave whole"];

    /// <summary>Under a sound across a cut that plays whole.</summary>
    public const string LeaveWholeNote = "Plays whole. After the cut, it is out of sync with the motion.";

    /// <summary>Why saving waits: sounds across a cut without a choice.</summary>
    public static string SoundCutsFooter(int sounds) => sounds == 1
        ? "1 sound plays across a cut. Pick an option before saving."
        : $"{sounds} sounds play across a cut. Pick an option for each before saving.";

    /// <summary>A sound's panel fact when it plays across a repeat, and what it does there: its audio plays again, or plays straight on.</summary>
    public const string AcrossRepeat = "Across a repeat";

    public static readonly ImmutableArray<string> SoundRepeatChoices = ["Play it again", "Let it play on"];

    public const string CrossesRepeatTip = "This sound plays across a repeat.";

    /// <summary>Under a sound across a repeat that plays straight on.</summary>
    public const string PlayOnNote = "Plays straight on. After the repeat, it is out of sync with the motion.";

    /// <summary>Why saving waits: sounds across a repeat without a choice.</summary>
    public static string SoundRepeatsFooter(int sounds) => sounds == 1
        ? "1 sound plays across a repeat. Pick an option before saving."
        : $"{sounds} sounds play across a repeat. Pick an option for each before saving.";

    /// <summary>A blend longer than the parts around it can take: the frames it really uses.</summary>
    public static string ShortenedText(double used) => string.Create(CultureInfo.InvariantCulture, $"Uses {used:0} frames: the parts around it are shorter.");

    /// <summary>Where a sound's or effect's game path comes from, under its field.</summary>
    public static string PathOriginText(TimelinePathOrigin origin, string? modName) => origin switch
    {
        TimelinePathOrigin.Game => "Game file",
        TimelinePathOrigin.Mod => $"From mod: {modName}",
        _ => "Not in your collection. It plays only for people who have a mod with this file, such as a music library.",
    };

    /// <summary>Whether <paramref name="gamePath"/> is a copy or import Instant Edit made: only the mod it was saved into has it.</summary>
    public static bool IsOwnCopy(string gamePath) =>
        gamePath.StartsWith("sound/instant_edit/", StringComparison.OrdinalIgnoreCase) || gamePath.StartsWith("vfx/instant_edit/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Under the File field of a sound, or an <paramref name="effect"/>, that plays an Instant Edit copy no mod has.</summary>
    public static string MissingCopyText(bool effect) => effect ? "No mod has this file. It won't show." : "No mod has this file. It stays silent.";

    /// <summary>
    /// How many sounds and effects of <paramref name="doc"/> play an Instant Edit copy (<see cref="IsOwnCopy"/>) that no mod in the collection has,
    /// as <paramref name="missing"/> says for a path (null while it is read). A file the next save adds (<paramref name="adds"/>) doesn't count.
    /// </summary>
    public static (int Sounds, int Effects) MissingCopies(TimelineDocument doc, Func<string, bool> adds, Func<string, bool?> missing)
    {
        var events = doc.Events.IsDefault ? [] : doc.Events;
        int sounds = 0, effects = 0;
        foreach (var ev in events)
        {
            if (ev.Lane is not (TimelineLane.Sound or TimelineLane.Effect) || !IsOwnCopy(ev.Path) || adds(ev.Path) || missing(ev.Path) != true)
                continue;
            if (ev.Lane == TimelineLane.Sound)
                sounds++;
            else
                effects++;
        }
        return (sounds, effects);
    }

    /// <summary>The save row's line for <see cref="MissingCopies"/>; null when there are none.</summary>
    public static string? MissingCopyWarning(int sounds, int effects)
    {
        static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
        return (sounds, effects) switch
        {
            (0, 0) => null,
            (1, 0) => "1 sound has no file. It stays silent.",
            (_, 0) => $"{sounds} sounds have no file. They stay silent.",
            (0, 1) => "1 effect has no file. It won't show.",
            (0, _) => $"{effects} effects have no file. They won't show.",
            _ => $"{Count(sounds, "sound")} and {Count(effects, "effect")} have no file. They won't play.",
        };
    }

    /// <summary>
    /// <paramref name="ev"/> playing the game path typed in its File field; the same event when the
    /// path doesn't change, null with the reason <see cref="GamePath"/> gives when it isn't one.
    /// </summary>
    public static TimelineEvent? WithPath(TimelineEvent ev, string text, out string? error)
    {
        // A kind without a game path (an expression, a prop) gets GamePath's own refusal.
        var path = GamePath(text, PickerFor(ev) ?? TimelineAddKind.Prop, out error);
        if (path == null)
            return null;
        return string.Equals(path, ev.Path, StringComparison.Ordinal) ? ev : ev with { Path = path };
    }

    /// <summary>
    /// <paramref name="doc"/> with a pending import moved from <paramref name="from"/> to <paramref name="to"/>: every event that plays it plays
    /// the new path with its look and pin, and its sound edits (and alternatives that play it) follow.
    /// </summary>
    public static TimelineDocument Renamed(TimelineDocument doc, string from, string to)
    {
        bool Old(string? path) => string.Equals(path, from, StringComparison.OrdinalIgnoreCase);
        var events = doc.Events.IsDefault ? doc.Events : [.. doc.Events.Select(ev => Old(ev.Path) ? ev with { Path = to } : ev)];
        var edits = ImmutableDictionary.CreateBuilder<TimelineSoundKey, TimelineSoundEdit>();
        foreach (var (key, edit) in doc.SoundEdits)
        {
            var alternatives = edit.Alternatives.IsDefault ? edit.Alternatives
                : [.. edit.Alternatives.Select(alternative => Old(alternative.Import) ? alternative with { Import = to } : alternative)];
            edits[Old(key.Path) ? key with { Path = to } : key] = edit with { Alternatives = alternatives };
        }
        return doc with { Events = events, SoundEdits = edits.ToImmutable() };
    }

    /// <summary>
    /// Whether a pending library import is renamed to <paramref name="path"/> (true) or the event repoints to the file that is there. Taken is judged from
    /// the library's files when the reader has them, else from the pending imports and the game; a save refuses what clashes in the library.
    /// </summary>
    public static bool RenamesImport(TimelineLibraryFiles? library, IEnumerable<string> pending, Func<string, bool> gameHas, string path) =>
        library != null ? !TimelineLibraries.Taken(library, pending, gameHas)(path)
            : !pending.Contains(path, StringComparer.OrdinalIgnoreCase) && !gameHas(path);

    /// <summary>A face picker's line about the list of the mods' expression sets: while it is read or built, why it failed, or that it is off; null otherwise.</summary>
    public static string? FaceLibraryNote(FaceLibraryStatus status) => status.State switch
    {
        FaceLibraryState.Loading => "Loading expression sets from your mods",
        FaceLibraryState.Building => status.Total > 0
            ? $"Scanning mods for expression sets: {status.Progress} of {status.Total}"
            : "Scanning mods for expression sets",
        FaceLibraryState.Failed => "Could not list expression sets from your mods. " + (status.Error ?? ""),
        FaceLibraryState.Off => "Expression sets from your mods are off in Settings.",
        _ => null,
    };

    /// <summary>Settings' line about a ready list of the mods' expression sets.</summary>
    public static string FaceLibrarySummary(FaceLibraryStatus status) =>
        $"{(status.Libraries == 1 ? "1 expression set" : $"{status.Libraries} expression sets")} from " +
        $"{(status.Mods == 1 ? "1 mod" : $"{status.Mods} mods")}" + (status.BuiltUtc is { } built ? $", built {built.ToLocalTime():g}." : ".");

    /// <summary>
    /// A picker row's tooltip: the motion <paramref name="path"/> and which of the expression libraries
    /// that hold it (<paramref name="packs"/>, none for a face always loaded) it comes from here
    /// (<paramref name="choice"/>, see <see cref="TimelineEdits.ChoosePack"/>); a face that mixes sets names <paramref name="library"/>.
    /// </summary>
    public static string PackTip(string path, ImmutableArray<string> packs, string? documentPack, TimelinePackChoice choice,
        string library = FaceLibraryMod.AutoLibraryName) =>
        packs.IsDefaultOrEmpty ? path
        : choice.Pack == null ? $"{path}\nNeeds the {packs[0]} expressions."
        : string.Equals(choice.Pack, documentPack, StringComparison.OrdinalIgnoreCase) ? $"{path}\nFrom this timeline's {choice.Pack} expressions."
        : choice.Switches ? $"{path}\nSwitches this timeline to the {choice.Pack} expressions."
        : choice.Mixes ? $"{path}\nFrom the {choice.Pack} expressions.\nSaving copies it into {library}."
        : $"{path}\nNeeds the {choice.Pack} expressions.";

    /// <summary>Seconds as whole frames, rounded half away from zero.</summary>
    public static int Frames(float seconds) => TimelineSnap.Round(seconds * (double)TimelineDocument.Fps);

    /// <summary>
    /// How many frames a sound of <paramref name="seconds"/> takes, rounded up past a tenth of a frame (an MS-ADPCM block's padding, a few
    /// milliseconds, doesn't add a frame to a cut that ends on one); 0 when unknown.
    /// </summary>
    public static int SoundFrames(float? seconds) =>
        seconds is { } value && float.IsFinite(value) && value > 0
            ? (int)Math.Min(TimelineDocument.MaxFrames, Math.Max(1, Math.Ceiling(value * (double)TimelineDocument.Fps - .1)))
            : 0;

    /// <summary>The mod name a timeline save suggests.</summary>
    public static string DefaultModName(string clipModName) => clipModName + " Timeline";

    /// <summary>The option an actor's save goes into by default: named after the actor, "You" without a name.</summary>
    public static string ActorOptionName(string? actorName) => string.IsNullOrWhiteSpace(actorName) ? "You" : actorName.Trim();

    /// <summary>The Partners page's inline question before a preset goes; its workspace's unsaved edits go with it.</summary>
    public static string DeleteQuestion(string name, bool unsaved) => unsaved ? $"Delete {name}? Unsaved edits will be lost." : $"Delete {name}?";

    /// <summary>
    /// The inline question before the window closes over unsaved changes: today's for one workspace, else every workspace
    /// with some named ("You", then the partners).
    /// </summary>
    public static string CloseQuestion(IReadOnlyList<string> names) => names.Count <= 1
        ? "This timeline has unsaved changes. Close without saving?"
        : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} have unsaved changes. Close without saving?";

    /// <summary>
    /// The header's frame and time: the playhead's frame and the total frames, its time and the total time. While it is
    /// <paramref name="playing"/> the time has whole seconds, so the text keeps still; paused it has two decimals.
    /// </summary>
    public static (string Frame, string Frames, string Time, string Length) TimePair(int playhead, int length, bool playing) =>
        (playhead.ToString(CultureInfo.InvariantCulture), length.ToString(CultureInfo.InvariantCulture),
            playing ? string.Create(CultureInfo.InvariantCulture, $"{playhead / TimelineDocument.Fps}s") : HeaderSeconds(playhead), HeaderSeconds(length));

    private static string HeaderSeconds(int frames) => string.Create(CultureInfo.InvariantCulture, $"{frames / (double)TimelineDocument.Fps:0.00}s");

    /// <summary>Live's tooltip for every actor at once: on, whom it is on for; off, why it can't come on (<paramref name="blocked"/>) or what it does.</summary>
    public static string LiveTip(bool on, IReadOnlyList<string> actors, string? blocked) =>
        on ? $"On for {string.Join(", ", actors)}." : blocked ?? "Shows your edits as you make them.";

    /// <summary>
    /// Preview's tooltip: why it can't start (<paramref name="blocked"/>), else why an actor needs it now (<paramref name="wanted"/>),
    /// else that it isn't needed.
    /// </summary>
    public static string PreviewTip(string? blocked, string? wanted) => blocked ?? wanted ?? "Not needed now.";

    /// <summary>The lines under "Preview": before it is built, while it builds, while it waits its turn, and once it was built for this clip.</summary>
    public const string PreviewHint = "Build and play", PreviewBuildingHint = "Building", PreviewWaitingHint = "Waiting", PreviewBuiltHint = "Built, play again";

    /// <summary>
    /// The Preview switch from what it reads: whether a press goes through, its second line and its tooltip (<see cref="PreviewTip"/>).
    /// <paramref name="refused"/> and <paramref name="blocked"/> are the rules' block, <paramref name="job"/> and <paramref name="waiting"/>
    /// the state's build running and wait. A preview waiting its turn with no build of its own running can be pressed again: the press
    /// starts the wait over (ruling 2026-11-27); a save, no playback and past this clip's end still hold it, as they come before the wait.
    /// </summary>
    public static (bool Enabled, string Hint, string Tip) PreviewSwitch(PreviewRefusal refused, string? blocked, string? wanted, bool job, bool waiting, bool built) =>
        (refused == PreviewRefusal.None || refused == PreviewRefusal.Building && waiting && !job,
            job ? PreviewBuildingHint : waiting ? PreviewWaitingHint : built ? PreviewBuiltHint : PreviewHint, PreviewTip(blocked, wanted));

    /// <summary>A partner targeted while it still spawns: its dock page waits.</summary>
    public static string Spawning(string name) => $"{name} is still spawning.";

    /// <summary>A partner's initials for the folded dock: the first letters of its first two words, or its first two letters.</summary>
    public static string Initials(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length switch
        {
            0 => "?",
            1 => words[0][..Math.Min(2, words[0].Length)],
            _ => $"{words[0][0]}{words[1][0]}",
        };
    }

    private static string? SafeRoot(string? modRoot)
    {
        if (string.IsNullOrWhiteSpace(modRoot))
            return null;
        try { return Path.IsPathFullyQualified(modRoot) ? modRoot : null; }
        catch (ArgumentException) { return null; }
    }

    private static string Whole(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
}
