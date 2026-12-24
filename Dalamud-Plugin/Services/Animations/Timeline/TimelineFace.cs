using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// The face a face session's bone layers edit: where its motion starts on the timeline (<paramref name="Anchor"/>, an
/// expression's first face event), how long it was when loaded and how long it is now, in frames. A still face
/// (<see cref="Still"/>) is one shape, as every vanilla face is: a pose of <see cref="TimelineDocument.PoseFrames"/>
/// frames or fewer that the game holds. A moving one plays its own length from the anchor.
/// </summary>
internal sealed record TimelineFace(int Anchor, int SourceFrames, int Frames)
{
    /// <summary>One shape the game holds, not a face that moves.</summary>
    public bool Still => Frames <= TimelineDocument.PoseFrames;

    /// <summary>Whether the face's own length changed since it was loaded.</summary>
    public bool LengthChanged => Frames != SourceFrames;

    /// <summary>The timeline frame the face's motion ends at.</summary>
    public int End => Anchor + Frames;

    /// <summary>
    /// The key of the face file's own entry naming the face, for a face opened on its own: shown over <see cref="Span"/> and
    /// locked, as saves write it at the face's length and the face plays nothing without it. Null for an expression's face.
    /// </summary>
    public string? Own { get; init; }

    /// <summary>How long the face shows from its anchor: as long as an expression holds a still face, a moving one's own length.</summary>
    public int Span => Still ? TimelineDocument.ExpressionLength : Frames;

    /// <summary>Why the face file's own entry (<see cref="Own"/>) is locked.</summary>
    public const string OwnReason = "The face itself. Its length is set under Length.";

    /// <summary>The face's own frame at <paramref name="timelineFrame"/>: always its first for a still face.</summary>
    public float FaceFrame(float timelineFrame) => Still ? 0 : Math.Clamp(timelineFrame - Anchor, 0, Frames);

    /// <summary>
    /// How long the canvas is with this face over a timeline of <paramref name="baseLength"/> frames: a still face is held
    /// as long as an expression lasts, a moving one is shown whole even past the timeline, as the game plays it.
    /// </summary>
    public int ShownLength(int baseLength) => Math.Max(baseLength, Still ? Anchor + TimelineDocument.ExpressionLength : End);

    /// <summary>
    /// The face file a face event playing <paramref name="motion"/> plays from, for the character's race and face folder
    /// (<paramref name="key"/>): the always-loaded face.pap when it holds the motion (<paramref name="resident"/>), else
    /// a face pack the timeline loads: its own (<paramref name="pack"/>), then those of the action timeline that plays it
    /// (<paramref name="timelinePacks"/>), as a vanilla emote's face events sit in its PAP's own timeline, which names none.
    /// Of those, the first <paramref name="holding"/> lists for the motion, else the first: the catalog knows only the
    /// game's packs, not a mod's. Null when there is no pack.
    /// </summary>
    public static string? FacePath(TimelineCatalogKey key, string motion, string? pack, IReadOnlySet<string> resident,
        IEnumerable<string>? timelinePacks = null, ImmutableArray<string> holding = default)
    {
        var folder = $"chara/human/c{key.Race:D4}/animation/{key.Face}";
        if (resident.Contains(motion))
            return $"{folder}/resident/face.pap";
        var loaded = new[] { pack }.Concat(timelinePacks ?? []).OfType<string>()
            .Where(name => name.Length > 0 && TmbFile.IsSafePackName(name)).ToList();
        var chosen = holding.IsDefaultOrEmpty ? null : loaded.FirstOrDefault(name => holding.Contains(name, StringComparer.OrdinalIgnoreCase));
        return (chosen ?? loaded.FirstOrDefault()) is { } file ? $"{folder}/nonresident/{file}.pap" : null;
    }

    /// <summary>
    /// The timeline length a face is shown over: an expression's header length, or for a face opened on its own (whose
    /// own timeline says 0) the game's expression length.
    /// </summary>
    public static int BaseLength(TimelineDocument doc) => TimelineDocument.ExpressionFrames(doc.HeaderLength);

    /// <summary>Whether a face takes a layer of <paramref name="kind"/> (and <paramref name="fix"/>): the ones that rely on body bones are left out.</summary>
    public static bool Allows(MotionLayerKind kind, MotionFixKind? fix) => kind switch
    {
        MotionLayerKind.Offset or MotionLayerKind.Amplitude or MotionLayerKind.Pose or MotionLayerKind.Symmetry or MotionLayerKind.Swing
            or MotionLayerKind.Smooth or MotionLayerKind.Noise or MotionLayerKind.Repeat or MotionLayerKind.ExpressionMix or MotionLayerKind.MouthShapes => true,
        MotionLayerKind.Fix => fix == MotionFixKind.SmoothJitter,
        _ => false,
    };

    /// <summary>
    /// Whether a layer of <paramref name="kind"/> only changes a face over time, so a still face (one shape) leaves it out
    /// (<see cref="OneShape"/>): a swing, a noise, a repeat, a smooth motion, an amplitude or the Smooth jitter fix. Measured 2026-12-02:
    /// on a moving Smile a swing on the tongue swung 6.6 degrees a bone.
    /// </summary>
    public static bool NeedsMoving(MotionLayerKind kind) =>
        kind is MotionLayerKind.Swing or MotionLayerKind.Noise or MotionLayerKind.Repeat or MotionLayerKind.Smooth or MotionLayerKind.Amplitude
            or MotionLayerKind.Fix;

    /// <summary>
    /// <paramref name="layers"/>, in the face's own frames (<see cref="ToFace"/>), as a still face takes them. A still face is one shape: its
    /// file's samples are equal, and the game plays that one frame stretched over the whole expression. Measured 2026-12-02 on a still Smile:
    /// its control ran at 1/150 speed over a file of 3 samples, a noise on the jaw made the middle sample 10 degrees off, so the jaw swelled
    /// 0 to 10 degrees and back over the 5 s, saved too, and an offset fading in showed nothing. So the layers that only change a face over
    /// time (<see cref="NeedsMoving"/>) are left out, and every other layer applies whole from the first frame, wherever its span starts and
    /// without its fades and weight points, holding each bone's first key (<see cref="FirstKey"/>), as later ones would change the shape between the
    /// samples. The same layers give the same array, made once: Live asks every frame.
    /// </summary>
    public static ImmutableArray<MotionLayer> OneShape(ImmutableArray<MotionLayer> layers)
    {
        if (layers.IsDefaultOrEmpty)
            return layers;
        var source = ImmutableCollectionsMarshal.AsArray(layers)!;
        if (Shaped.TryGetValue(source, out var made))
            return made.Layers;
        ImmutableArray<MotionLayer> shaped =
        [
            .. layers.Where(layer => !NeedsMoving(layer.Kind)).Select(layer => FirstKey(layer) with
            {
                Start = 0, End = Math.Max(layer.End, TimelineDocument.PoseFrames), FadeIn = 0, FadeOut = 0, Weights = [],
            }),
        ];
        Shaped.AddOrUpdate(source, new FacedLayers(0, shaped));
        return shaped;
    }

    // The layer with one bone key, each bone's first, and its first mouth shapes key, on the first frame.
    private static MotionLayer FirstKey(MotionLayer layer) => layer with
    {
        Keys = layer.Keys.IsEmpty ? layer.Keys : [FirstValues(layer)],
        Mouth = layer.Mouth is { Keys: [var first, ..] } mouth ? mouth with { Keys = [first with { Frame = 0 }] } : layer.Mouth,
    };

    // A key names only the bones set there, so each bone takes the first key that names it. A pose takes a bone's position from the
    // first key that moves it, as its other keys only turn the bone.
    private static MotionKey FirstValues(MotionLayer layer)
    {
        var bones = layer.Keys[0].Bones.ToBuilder();
        var moved = layer.Keys[0].Moved.ToList();
        foreach (var key in layer.Keys.Skip(1))
        {
            foreach (var (bone, value) in key.Bones)
                bones.TryAdd(bone, value);
            if (layer.Kind != MotionLayerKind.Pose)
                continue;
            foreach (var bone in key.Moved.Except(moved, StringComparer.Ordinal).ToList())
            {
                bones[bone] = bones[bone] with { Position = key.Bones[bone].Position };
                moved.Add(bone);
            }
        }
        return layer.Keys[0] with { Frame = 0, Bones = bones.ToImmutable(), Moved = [.. moved] };
    }

    // The last one-shape layers made from each array of face layers.
    private static readonly ConditionalWeakTable<MotionLayer[], FacedLayers> Shaped = new();

    /// <summary>The layers <paramref name="face"/> plays, in its own frames: a still face's as one shape (<see cref="OneShape"/>).</summary>
    public static ImmutableArray<MotionLayer> Played(ImmutableArray<MotionLayer> layers, TimelineFace face) =>
        face.Still ? OneShape(ToFace(layers, face.Anchor)) : ToFace(layers, face.Anchor);

    /// <summary>
    /// <paramref name="layers"/> in the face's own frames: their spans, keys, mouth shapes keys and repeat sources moved back by <paramref name="anchor"/>,
    /// as the face's motion starts there. What lies before the face's first frame never plays: a layer starting earlier
    /// covers the face from its first frame, its fade in shortened by as much, and a key there holds what its earlier keys had
    /// come to; a layer over earlier frames only is left out. A layer a face doesn't take is refused. The same layers at the same anchor
    /// give the same array, made once: Live asks every frame and builds again only for other layers.
    /// </summary>
    public static ImmutableArray<MotionLayer> ToFace(ImmutableArray<MotionLayer> layers, int anchor)
    {
        foreach (var layer in layers)
            if (!Allows(layer.Kind, layer.Fix?.Kind) || !layer.Pins.IsEmpty || layer.Idle != null || layer.Copy != null || layer.Timing != null)
                throw new InvalidDataException($"{layer.Name} can't be used on a face.");
        if (anchor == 0)
            return layers;
        var source = ImmutableCollectionsMarshal.AsArray(layers)!;
        if (Faced.TryGetValue(source, out var made) && made.Anchor == anchor)
            return made.Layers;
        var moved = MoveToFace(layers, anchor);
        Faced.AddOrUpdate(source, new FacedLayers(anchor, moved));
        return moved;
    }

    // The last face layers made from each document's layers, by its array: the arrays are immutable, and an entry goes with its array.
    private static readonly ConditionalWeakTable<MotionLayer[], FacedLayers> Faced = new();

    private sealed record FacedLayers(int Anchor, ImmutableArray<MotionLayer> Layers);

    private static ImmutableArray<MotionLayer> MoveToFace(ImmutableArray<MotionLayer> layers, int anchor)
    {
        var face = ImmutableArray.CreateBuilder<MotionLayer>(layers.Length);
        foreach (var layer in layers)
        {
            var end = layer.End - anchor;
            if (end <= 0)
                continue;
            var start = Math.Max(0, layer.Start - anchor);
            var keys = layer.Keys.Where(key => key.Frame > anchor).Select(key => key with { Frame = key.Frame - anchor }).ToList();
            if (AtStart(layer, anchor) is { } held)
                keys.Insert(0, held with { Frame = 0 });
            var fadeIn = Math.Clamp(layer.FadeIn - (start - (layer.Start - anchor)), 0, end - start);
            // Weight points move back with the keys. A layer starting before the face's first frame gets a point there with the weight
            // it had, so neither the points before it nor its full weight at its own start come back on the face.
            var weights = layer.Weights.Select(point => point with { Frame = point.Frame - anchor }).Where(point => point.Frame >= 0).ToList();
            if (layer.Start < anchor && !layer.Weights.IsEmpty && !weights.Any(point => point.Frame == 0))
                weights.Insert(0, new MotionWeight(0, MotionEvaluator.WeightAt(layer, anchor)));
            var moved = layer with
            {
                Start = start, End = end, FadeIn = fadeIn, FadeOut = Math.Min(layer.FadeOut, end - start - fadeIn), Keys = [.. keys],
            };
            // A repeat's source moves back with them; one before the face's first frame starts there. So do mouth shapes keys, the last
            // before it holding there as a key does.
            face.Add(MotionMouths.Fitted(MotionRepeats.Moved(moved with { Weights = MotionEvaluator.FitWeights(moved, weights) }, (frame, _) => frame - anchor),
                frame => Math.Max(0, frame - anchor), out _));
        }
        return face.ToImmutable();
    }

    /// <summary>
    /// The key a face starting at <paramref name="anchor"/> begins <paramref name="layer"/> with: the layer's own there, and every bone
    /// only its earlier keys have at the value it has come to (<see cref="MotionEvaluator.KeyValue"/>), going on the last earlier key's
    /// way. A position counts only from the keys that move the bone, as a pose reads it. Null when no key reaches the start.
    /// </summary>
    private static MotionKey? AtStart(MotionLayer layer, int anchor)
    {
        var own = layer.Keys.FirstOrDefault(key => key.Frame == anchor);
        // An offset acting near its keys has let go of those farther back than its reach.
        var early = layer.Keys.Where(key => key.Frame < anchor && (layer.Kind != MotionLayerKind.Offset || layer.Reach <= 0 || anchor - key.Frame < layer.Reach)).ToList();
        if (early.Count == 0)
            return own;
        var bones = own?.Bones ?? ImmutableDictionary<string, BoneTransform>.Empty;
        foreach (var bone in early.SelectMany(key => key.Bones.Keys).Distinct().Where(bone => own?.Bones.ContainsKey(bone) != true))
            bones = bones.SetItem(bone, MotionEvaluator.KeyValue(layer, bone, anchor)!.Value.ToBone());
        var moved = own?.Moved ?? [];
        foreach (var bone in early.SelectMany(key => key.Moved).Distinct().Where(bone => own?.Moved.Contains(bone) != true))
        {
            var moving = layer with { Keys = [.. layer.Keys.Where(key => key.Moved.Contains(bone))] };
            bones = bones.SetItem(bone, bones[bone] with { Position = MotionEvaluator.KeyValue(moving, bone, anchor)!.Value.Position });
            moved = moved.Add(bone);
        }
        return (own ?? early[^1]) with { Bones = bones, Moved = moved };
    }

    /// <summary>
    /// <paramref name="motion"/>, the face's motion in its own frames, on the timeline: held at its first frame until
    /// <paramref name="anchor"/>, where the face starts, so the timeline's frames sample it as Live and the save play it.
    /// The motion itself for a face that starts at frame 0.
    /// </summary>
    public static MotionClip Delayed(MotionClip motion, int anchor)
    {
        if (anchor <= 0)
            return motion;
        var frames = Math.Max(1, (int)TimelineDocument.Frames(motion.Duration));
        var shown = new MotionClip(motion.Skeleton, (anchor + frames) / (float)TimelineDocument.Fps, anchor + frames + 1)
        {
            SourceTracks = motion.SourceTracks, ReferenceFollowers = motion.ReferenceFollowers, BlendHint = motion.BlendHint, Loops = motion.Loops,
            HipsOnHara = motion.HipsOnHara,
        };
        for (var sample = 0; sample < shown.Samples; sample++)
        {
            var pose = motion.Pose(Math.Max(0, sample - anchor));
            for (var bone = 0; bone < pose.Length; bone++)
                shown.Set(sample, bone, pose[bone]);
        }
        return shown;
    }

    /// <summary>
    /// <paramref name="doc"/> as a face session: its face starts at <paramref name="anchor"/> and lasts
    /// <paramref name="faceFrames"/> frames, over a timeline of <paramref name="baseLength"/>. Opening isn't a length change.
    /// </summary>
    public static TimelineDocument Open(TimelineDocument doc, int anchor, int faceFrames, int baseLength)
    {
        var face = new TimelineFace(anchor, faceFrames, faceFrames);
        var length = face.ShownLength(baseLength);
        return doc with { Face = face, Length = length, SourceLength = length };
    }

    /// <summary>
    /// <paramref name="doc"/> with its face lasting <paramref name="frames"/> frames (1 to <see cref="TimelineDocument.MaxLength"/>)
    /// and the canvas as long as it shows it over <paramref name="baseLength"/>; the same document when nothing changes.
    /// </summary>
    public static TimelineDocument WithFrames(TimelineDocument doc, int frames, int baseLength)
    {
        if (doc.Face is not { } face)
            return doc;
        var next = face with { Frames = Math.Clamp(frames, 1, TimelineDocument.MaxLength) };
        var length = next.ShownLength(baseLength);
        return next == face && length == doc.Length ? doc : Owned(doc with { Face = next, Length = length });
    }

    /// <summary>
    /// <paramref name="doc"/>, the face file's own timeline, opened as a face on its own lasting <paramref name="faceFrames"/>
    /// frames over a timeline of <paramref name="baseLength"/>: its entry naming <paramref name="motion"/> becomes the face's
    /// own (<see cref="Own"/>). Without one it opens as any face.
    /// </summary>
    public static TimelineDocument OpenOwn(TimelineDocument doc, string motion, int faceFrames, int baseLength)
    {
        var opened = Open(doc, 0, faceFrames, baseLength);
        var own = doc.Events.IsDefault ? null
            : doc.Events.FirstOrDefault(e => e.Magic is "C009" or "C010" && e.Lane == TimelineLane.Expression && e.Path == motion);
        return own == null ? opened : Owned(opened with { Face = opened.Face! with { Own = own.Key } });
    }

    /// <summary>
    /// <paramref name="doc"/> with its face's own entry (<see cref="Own"/>) locked and lasting the face's <see cref="Span"/>;
    /// the same document without one.
    /// </summary>
    public static TimelineDocument Owned(TimelineDocument doc)
    {
        if (doc.Face is not { Own: { } key } face || doc.Events.IsDefault)
            return doc;
        return doc with
        {
            Events = [.. doc.Events.Select(e => e.Key != key ? e
                : e with { Duration = face.Span, Resizable = false, Access = TimelineAccess.Locked, LockReason = OwnReason })],
        };
    }

    /// <summary>
    /// The document the face's own clip is baked with: <paramref name="faceFile"/> (the face entry's embedded timeline,
    /// as read when loaded) at the face's length, with <paramref name="session"/>'s layers in the face's frames, its
    /// left-out bones and its motion from a hold.
    /// </summary>
    public static TimelineDocument BakeDocument(TimelineDocument session, TimelineDocument faceFile)
    {
        var face = session.Face ?? throw new InvalidOperationException("This timeline has no face animation.");
        return faceFile with
        {
            Face = null,
            Length = face.Frames,
            SourceLength = face.SourceFrames,
            Motion = ToFace(session.Motion, face.Anchor),
            NextMotionKey = session.NextMotionKey,
            ExcludedBones = session.ExcludedBones,
            Replacement = session.Replacement,
        };
    }
}
