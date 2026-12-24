using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>A shape a mouth shapes key puts the mouth in. Saved as numbers; new shapes only ever go at the end.</summary>
internal enum MouthShape : byte
{
    Rest,
    A,
    E,
    Ee,
    O,
    Oo,
    M,
}

/// <summary>
/// One key of a mouth shapes layer: on <paramref name="Frame"/> (timeline frames, as <see cref="MotionKey.Frame"/>) the mouth reaches
/// <paramref name="Shape"/>, its recipe times <paramref name="Amount"/> (0 to <see cref="MotionMouths.MaxAmount"/>).
/// </summary>
internal sealed record MouthKey(int Frame, MouthShape Shape, float Amount);

/// <summary>
/// The five shapes a mouth shapes layer builds its shapes from, read once for its face: each its bones' hint-1 changes by name, 10 floats
/// each, as <see cref="MotionExpression.Changes"/>. <paramref name="Open"/> is the face's lip at its widest without the jaw,
/// <paramref name="Jaw"/> Scared's jaw and lower lip corners (the lip's own at its widest when Scared can't be read; played evened,
/// <see cref="MouthEvening"/>), <paramref name="Round"/>, <paramref name="Wide"/> and <paramref name="Press"/>
/// the lips of Pucker Up, Big Grin and Annoyed. A base that can't be read is empty.
/// </summary>
internal sealed record MouthBases(
    ImmutableDictionary<string, ImmutableArray<float>> Open,
    ImmutableDictionary<string, ImmutableArray<float>> Jaw,
    ImmutableDictionary<string, ImmutableArray<float>> Round,
    ImmutableDictionary<string, ImmutableArray<float>> Wide,
    ImmutableDictionary<string, ImmutableArray<float>> Press)
{
    /// <summary>No bases: a layer pasted onto a face, waiting for that face's (<see cref="MotionMouths.Fill"/>).</summary>
    public static MouthBases Empty { get; } = new(None, None, None, None, None);

    private static ImmutableDictionary<string, ImmutableArray<float>> None => ImmutableDictionary<string, ImmutableArray<float>>.Empty;
}

/// <summary>
/// What a mouth shapes layer plays on a face: its keys by frame, the frames each key eases in over, its side (null for both) and
/// its face's bases.
/// </summary>
internal sealed record MotionMouth(ImmutableArray<MouthKey> Keys, int Blend, MotionSide? Side, MouthBases Bases)
{
    public ImmutableArray<MouthKey> Keys { get; init; } = Keys.IsDefault ? [] : Keys;
}

/// <summary>
/// How much of each base every shape uses, as a vector over (Close, Open, Jaw, Round, Wide, Press). Close takes the mouth back to the
/// face's rest; the others play their base. Tuned in game: the numbers change only here.
/// </summary>
internal static class MouthRecipes
{
    /// <summary>The parts of a vector, in order; the bases follow Close in <see cref="MouthBases"/>' order.</summary>
    public const int Close = 0, Open = 1, Jaw = 2, Round = 3, Wide = 4, Press = 5, Parts = 6;

    // One row per MouthShape, in its order.
    private static readonly float[,] Table =
    {
        // Close Open  Jaw   Round Wide  Press
        { 0,     0,    0,    0,    0,    0 }, // Rest
        { 0,     1,    2,    0,    0,    0 }, // A
        { 0,     .5f,  1,    0,    .7f,  0 }, // E
        { 0,     .2f,  .3f,  0,    1,    0 }, // Ee
        { 0,     .6f,  1.3f, .7f,  0,    0 }, // O
        { 0,     .15f, .3f,  1,    0,    0 }, // Oo
        { 1,     0,    0,    0,    0,    1 }, // M
    };

    /// <summary>How much of <paramref name="part"/> <paramref name="shape"/> uses at Amount 1.</summary>
    public static float Weight(MouthShape shape, int part) => Table[(int)shape, part];

    /// <summary>The table and the evening's numbers as text, for the key of a clip baked from them, so a retune bakes again.</summary>
    public static string Signature { get; } =
        string.Join(',', Table.Cast<float>().Select(value => value.ToString("R", CultureInfo.InvariantCulture))) + ';' +
        string.Join(',', new[] { MouthEvening.TargetGap, MouthEvening.MinScale, MouthEvening.MaxScale }.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
}

/// <summary>
/// Evens how far a face's mouth opens: the factor its Jaw base plays at, so A at Amount 1 parts the centre lips by
/// <see cref="TargetGap"/> on every face (measured 2026-11-29: unevened, the bases part them 5-13 mm on nine faces). Worked out from
/// the bases and the face's skeleton when they play, so a layer saved before evening plays evened too. Dalamud-free.
/// </summary>
internal static class MouthEvening
{
    /// <summary>How far A at Amount 1 parts the centre lips past their reference, in metres. Tuned in game.</summary>
    public const float TargetGap = .008f;
    /// <summary>
    /// The least and most the Jaw base is scaled by. The least reaches a modded Scared whose jaw opens A about 37 mm (2026-12-06: at .25 it
    /// stayed at 10 mm).
    /// </summary>
    public const float MinScale = .1f, MaxScale = 6;
    // The least the jaw has to part the lips (metres) at MaxScale for the gap to count as measured.
    private const float MinGap = .0005f;
    // Halvings of the scale range; the gap comes within about a micrometre of the target.
    private const int Steps = 32;

    /// <summary>The centre lips the gap is measured between: the mean of the upper pair to the mean of the lower pair, in model space.</summary>
    public static readonly ImmutableArray<string> UpperLips = ["j_f_ulip_01_l", "j_f_ulip_01_r"], LowerLips = ["j_f_dlip_01_l", "j_f_dlip_01_r"];

    private static readonly ConditionalWeakTable<SkeletonDescription, ConditionalWeakTable<MouthBases, StrongBox<float>>> Held = new();

    /// <summary>
    /// The factor <paramref name="bases"/>' Jaw plays at on <paramref name="skeleton"/>, within <see cref="MinScale"/> and
    /// <see cref="MaxScale"/>. 1 when the gap can't be measured: no Jaw, a lip bone missing, or a jaw that barely parts the lips.
    /// Kept per skeleton and bases.
    /// </summary>
    public static float Factor(MouthBases bases, SkeletonDescription skeleton)
    {
        var held = Held.GetValue(skeleton, _ => new());
        if (held.TryGetValue(bases, out var box))
            return box.Value;
        return held.GetValue(bases, b => new(Measure(b, skeleton))).Value;
    }

    private static float Measure(MouthBases bases, SkeletonDescription skeleton)
    {
        if (bases.Jaw.IsEmpty || Gap(bases, skeleton, MinScale) is not { } low || Gap(bases, skeleton, MaxScale) is not { } high || high - low < MinGap)
            return 1;
        if (low >= TargetGap)
            return MinScale;
        if (high <= TargetGap)
            return MaxScale;
        float from = MinScale, to = MaxScale;
        for (var step = 0; step < Steps; step++)
        {
            var mid = (from + to) / 2;
            if (Gap(bases, skeleton, mid) < TargetGap)
                from = mid;
            else
                to = mid;
        }
        return (from + to) / 2;
    }

    /// <summary>
    /// How far A at Amount 1 parts the centre lips past their reference on <paramref name="skeleton"/>'s reference pose, in metres, with
    /// the Jaw base at <paramref name="scale"/>. Null when the skeleton lacks a centre lip bone.
    /// </summary>
    public static float? Gap(MouthBases bases, SkeletonDescription skeleton, float scale)
    {
        var bones = skeleton.Bones;
        var index = new Dictionary<string, int>(bones.Length, StringComparer.Ordinal);
        for (var b = 0; b < bones.Length; b++)
            index.TryAdd(bones[b].Name, b);
        if (!UpperLips.Concat(LowerLips).All(index.ContainsKey))
            return null;
        var rest = new MotionTransform[bones.Length];
        for (var b = 0; b < bones.Length; b++)
            rest[b] = MotionTransform.From(bones[b].Reference);
        var pose = (MotionTransform[])rest.Clone();
        for (var part = MouthRecipes.Open; part < MouthRecipes.Parts; part++)
        {
            var k = MouthRecipes.Weight(MouthShape.A, part) * (part == MouthRecipes.Jaw ? scale : 1);
            if (!(k > 0))
                continue;
            foreach (var (bone, c) in MotionMouths.Base(bases, part))
                if (index.TryGetValue(bone, out var b))
                    pose[b] = MotionExpressionMixes.ApplyDelta(pose[b], c.AsSpan(), k);
        }
        return Between(skeleton, pose, index) - Between(skeleton, rest, index);
    }

    private static float Between(SkeletonDescription skeleton, MotionTransform[] pose, Dictionary<string, int> index)
    {
        var model = MotionEvaluator.ModelSpace(skeleton, pose);
        Vector3 Mean(ImmutableArray<string> pair) => (model[index[pair[0]]].Position + model[index[pair[1]]].Position) / 2;
        return Vector3.Distance(Mean(UpperLips), Mean(LowerLips));
    }
}

/// <summary>
/// The mouth shapes layer's play: the shape vector its keys blend to at a frame, and that vector played onto a pose. Its edits and checks.
/// </summary>
internal static class MotionMouths
{
    /// <summary>The most a key's Amount is: twice its recipe.</summary>
    public const float MaxAmount = 2;
    /// <summary>The frames a key eases in over: at least, by default and at most.</summary>
    public const int MinBlend = 1, DefaultBlend = 4, MaxBlend = 12;
    /// <summary>The most keys one layer holds.</summary>
    public const int MaxKeys = 512;

    /// <summary>A new layer's: no keys, a 4-frame blend, both sides and no bases yet.</summary>
    public static MotionMouth Default { get; } = new([], DefaultBlend, null, MouthBases.Empty);

    /// <summary>The base vector part <paramref name="part"/> (<see cref="MouthRecipes.Open"/> to <see cref="MouthRecipes.Press"/>) plays.</summary>
    internal static ImmutableDictionary<string, ImmutableArray<float>> Base(MouthBases bases, int part) => part switch
    {
        MouthRecipes.Open => bases.Open,
        MouthRecipes.Jaw => bases.Jaw,
        MouthRecipes.Round => bases.Round,
        MouthRecipes.Wide => bases.Wide,
        _ => bases.Press,
    };

    /// <summary>
    /// The shape vector over (Close, Open, Jaw, Round, Wide, Press) at <paramref name="frame"/> (timeline frames) of a layer starting at
    /// <paramref name="layerStart"/>. Each key's target is its recipe times its Amount, reached on its frame: the mouth eases on a smoothstep
    /// from the previous key's target (Rest for the first) over the <see cref="MotionMouth.Blend"/> frames before it, or over the gap since the
    /// previous key (the layer's start for the first) when that is shorter. Rest before the first key's ease; the last target holds after it.
    /// </summary>
    public static float[] Vector(MotionMouth mouth, int layerStart, float frame)
    {
        var vector = new float[MouthRecipes.Parts];
        var keys = mouth.Keys;
        if (keys.IsEmpty || !float.IsFinite(frame))
            return vector;
        // The first key on or after the frame.
        var at = 0;
        while (at < keys.Length && keys[at].Frame < frame)
            at++;
        if (at == keys.Length)
        {
            Add(vector, keys[^1], 1);
            return vector;
        }
        var key = keys[at];
        var from = Math.Max(at == 0 ? layerStart : keys[at - 1].Frame, key.Frame - mouth.Blend);
        // A sample a hair before its frame (frames come from float seconds) is on it, so a key on the layer's start shows there.
        var t = frame >= key.Frame - MotionEvaluator.FrameTolerance ? 1 : frame <= from ? 0 : AnimationPoseRules.SmoothStep((frame - from) / (key.Frame - from));
        if (at > 0)
            Add(vector, keys[at - 1], 1 - t);
        Add(vector, key, t);
        return vector;
    }

    private static void Add(float[] vector, MouthKey key, float k)
    {
        if (!(k > 0))
            return;
        for (var part = 0; part < MouthRecipes.Parts; part++)
            vector[part] += MouthRecipes.Weight(key.Shape, part) * key.Amount * k;
    }

    /// <summary>Whether <paramref name="mouth"/> changes <paramref name="bone"/> for its side: a bone on that side or in the middle.</summary>
    public static bool Allowed(string bone, MotionMouth mouth) => Allowed(bone, mouth.Side);

    private static bool Allowed(string bone, MotionSide? side)
    {
        if (side is not { } only)
            return true;
        var on = MotionMirror.Side(bone);
        return on == '\0' || on == (only == MotionSide.Left ? 'l' : 'r');
    }

    /// <summary>Whether Close takes <paramref name="bone"/> back to its reference: a mouth bone (<see cref="LipSyncClip.IsMouth"/>) the side allows.</summary>
    private static bool Closes(string bone, MotionSide? side) => LipSyncClip.IsMouth(bone) && Allowed(bone, side);

    /// <summary>
    /// Plays <paramref name="layer"/>'s mouth onto one pose at <paramref name="frame"/> and <paramref name="weight"/> (its Strength through
    /// its fades and weight points). Close first: each mouth bone of <paramref name="skeleton"/> the side allows goes toward its reference by
    /// Close times the weight (at most all the way), turning on a slerp, moving and scaling on a lerp. Then each base in order, as the mix plays
    /// a change (<see cref="MotionExpressionMixes.ApplyDelta"/>), by its part times the weight, on the bones the side allows and the skeleton
    /// has; Jaw also times the face's evening factor (<see cref="MouthEvening.Factor"/>). A layer waiting for its bases plays nothing.
    /// </summary>
    public static void Apply(Span<MotionTransform> pose, MotionLayer layer, SkeletonDescription skeleton, Dictionary<string, int> index, float weight, float frame)
    {
        if (layer.Mouth is not { } mouth || !(weight > 0) || Waiting(mouth))
            return;
        Play(pose, Vector(mouth, layer.Start, frame), mouth.Bases, mouth.Side, skeleton, index, weight);
    }

    /// <summary>
    /// Plays the shape <paramref name="vector"/> (over Close to Press, as <see cref="Vector"/> gives one) of <paramref name="bases"/> onto one
    /// pose at <paramref name="weight"/>, on the bones <paramref name="side"/> allows (null for both), as <see cref="Apply"/> describes: the
    /// Mouth shapes layer's and lips made from a sound alike.
    /// </summary>
    public static void Play(Span<MotionTransform> pose, ReadOnlySpan<float> vector, MouthBases bases, MotionSide? side, SkeletonDescription skeleton,
        Dictionary<string, int> index, float weight)
    {
        if (weight > 0 && vector.Length >= MouthRecipes.Parts)
            new MouthPlay(bases, side, skeleton, index).Play(pose, vector, weight);
    }

    /// <summary>
    /// Bases to play on many poses of one skeleton: the bones Close and each part change are found once, the first time one is played. For
    /// one bake on one thread; never kept past it or shared.
    /// </summary>
    internal sealed class MouthPlay(MouthBases bases, MotionSide? side, SkeletonDescription skeleton, Dictionary<string, int> index)
    {
        private readonly MotionExpressionMixes.BoneChange[]?[] parts = new MotionExpressionMixes.BoneChange[]?[MouthRecipes.Parts];
        private (int Bone, MotionTransform Reference)[]? closing;

        /// <summary>Plays <paramref name="vector"/> onto one pose at <paramref name="weight"/>, as <see cref="MotionMouths.Play"/> describes.</summary>
        public void Play(Span<MotionTransform> pose, ReadOnlySpan<float> vector, float weight)
        {
            if (!(weight > 0) || vector.Length < MouthRecipes.Parts)
                return;
            var close = Math.Min(1, vector[MouthRecipes.Close] * weight);
            if (close > 0)
                foreach (var (b, rest) in closing ??= Closing())
                    if (b < pose.Length)
                        pose[b] = new(Vector3.Lerp(pose[b].Position, rest.Position, close), MotionEvaluator.Slerp(pose[b].Rotation, rest.Rotation, close),
                            Vector3.Lerp(pose[b].Scale, rest.Scale, close));
            for (var part = MouthRecipes.Open; part < MouthRecipes.Parts; part++)
            {
                var k = vector[part] * weight;
                if (!(k > 0))
                    continue;
                if (part == MouthRecipes.Jaw)
                    k *= MouthEvening.Factor(bases, skeleton);
                foreach (var (b, c) in parts[part] ??= MotionExpressionMixes.Resolve(Base(bases, part), index, bone => Allowed(bone, side)))
                    pose[b] = MotionExpressionMixes.ApplyDelta(pose[b], c.AsSpan(), k);
            }
        }

        /// <summary>The mouth bones Close takes back, each with its reference.</summary>
        private (int, MotionTransform)[] Closing() =>
            [.. Enumerable.Range(0, skeleton.Bones.Length).Where(b => Closes(skeleton.Bones[b].Name, side)).Select(b => (b, MotionTransform.From(skeleton.Bones[b].Reference)))];
    }

    /// <summary>Whether a key of <paramref name="mouth"/> uses <paramref name="part"/>.</summary>
    private static bool Uses(MotionMouth mouth, int part) => mouth.Keys.Any(key => key.Amount > 0 && MouthRecipes.Weight(key.Shape, part) > 0);

    /// <summary>
    /// Whether <paramref name="mouth"/> moves anything: it isn't waiting for its bases, and a key closes the mouth or plays a base that
    /// changes a bone it allows.
    /// </summary>
    public static bool Moves(MotionMouth mouth) =>
        !Waiting(mouth) && (Uses(mouth, MouthRecipes.Close) ||
                            Enumerable.Range(MouthRecipes.Open, MouthRecipes.Parts - MouthRecipes.Open)
                                .Any(part => Uses(mouth, part) && Base(mouth.Bases, part).Keys.Any(bone => Allowed(bone, mouth))));

    /// <summary>
    /// The bones <paramref name="layer"/>'s bases change: those of the bases its keys use that it allows. Close also takes the mouth bones
    /// back to their reference, which only a skeleton names (<see cref="Moved(MotionLayer, SkeletonDescription)"/>).
    /// </summary>
    public static IEnumerable<string> Moved(MotionLayer layer) =>
        layer.Mouth is not { } mouth || Waiting(mouth)
            ? []
            : Enumerable.Range(MouthRecipes.Open, MouthRecipes.Parts - MouthRecipes.Open).Where(part => Uses(mouth, part))
                .SelectMany(part => Base(mouth.Bases, part).Keys).Where(bone => Allowed(bone, mouth)).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// The bones <paramref name="layer"/> changes on <paramref name="skeleton"/>: its bases' (<see cref="Moved(MotionLayer)"/>), and when a key
    /// closes the mouth every mouth bone of the skeleton it allows.
    /// </summary>
    public static IEnumerable<string> Moved(MotionLayer layer, SkeletonDescription skeleton)
    {
        var moved = Moved(layer);
        if (layer.Mouth is { } mouth && !Waiting(mouth) && Uses(mouth, MouthRecipes.Close))
            moved = moved.Concat(skeleton.Bones.Select(bone => bone.Name).Where(bone => Closes(bone, mouth.Side)));
        return moved.Distinct(StringComparer.Ordinal);
    }

    /// <summary>Whether two mouths are the same, value by value (a record compares their arrays and bases by reference).</summary>
    public static bool Same(MotionMouth? a, MotionMouth? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Blend == b.Blend && a.Side == b.Side && a.Keys.SequenceEqual(b.Keys) &&
        Enumerable.Range(MouthRecipes.Open, MouthRecipes.Parts - MouthRecipes.Open)
            .All(part => MotionExpressionMixes.SameChanges(Base(a.Bases, part), Base(b.Bases, part)));

    /// <summary>
    /// <paramref name="mouth"/> without its bases, for a layer pasted onto a face: its bases are read for that face (<see cref="Fill"/>), and
    /// until then it plays nothing.
    /// </summary>
    public static MotionMouth Unread(MotionMouth mouth) => Waiting(mouth) ? mouth : mouth with { Bases = MouthBases.Empty };

    /// <summary>Whether <paramref name="mouth"/> has no bases yet, so it waits for <see cref="Fill"/>.</summary>
    public static bool Waiting(MotionMouth mouth) =>
        Enumerable.Range(MouthRecipes.Open, MouthRecipes.Parts - MouthRecipes.Open).All(part => Base(mouth.Bases, part).IsEmpty);

    /// <summary>
    /// <paramref name="mouth"/> with the bases <paramref name="read"/> for its face, when it waits for them. The same instance when it doesn't,
    /// or when the read has none either.
    /// </summary>
    public static MotionMouth Fill(MotionMouth mouth, MouthBases read) =>
        Waiting(mouth) && !Waiting(mouth with { Bases = read }) ? mouth with { Bases = read } : mouth;

    /// <summary>
    /// <paramref name="layer"/> with its mouth's keys moved to the frames <paramref name="map"/> gives (a key it maps to null goes) and
    /// kept valid: by frame, one per frame (the later key winning), at most <see cref="MaxKeys"/>, each Amount within 0 to
    /// <see cref="MaxAmount"/>, and the blend within its limits. A key outside the layer's span stays where it is, as a bone key does.
    /// <paramref name="dropped"/> counts the keys that went or merged away. The layer itself when it has no mouth or nothing changes.
    /// </summary>
    public static MotionLayer Fitted(MotionLayer layer, Func<int, int?> map, out int dropped)
    {
        dropped = 0;
        if (layer.Mouth is not { } mouth)
            return layer;
        var placed = new SortedDictionary<int, MouthKey>();
        foreach (var key in mouth.Keys.OrderBy(key => key.Frame))
        {
            // A key mapped off the document's frames goes, so the layer still reads back (Validate).
            if (map(key.Frame) is not { } frame || frame is < 0 or > TimelineDocument.MaxFrames)
            {
                dropped++;
                continue;
            }
            if (placed.ContainsKey(frame))
                dropped++;
            placed[frame] = key with { Frame = frame, Amount = float.IsFinite(key.Amount) ? Math.Clamp(key.Amount, 0, MaxAmount) : 1 };
        }
        ImmutableArray<MouthKey> keys = [.. placed.Values.Take(MaxKeys)];
        dropped += placed.Count - keys.Length;
        var blend = Math.Clamp(mouth.Blend, MinBlend, MaxBlend);
        return blend == mouth.Blend && keys.SequenceEqual(mouth.Keys) ? layer : layer with { Mouth = mouth with { Keys = keys, Blend = blend } };
    }

    /// <summary>Throws when <paramref name="mouth"/> can't be read: its keys, blend, side or bases.</summary>
    public static void Validate(MotionMouth mouth, string name)
    {
        if (mouth.Keys.Length > MaxKeys || mouth.Blend is < MinBlend or > MaxBlend || mouth.Side is { } side && !Enum.IsDefined(side) ||
            !Ordered(mouth.Keys) || mouth.Bases is not { } bases ||
            Enumerable.Range(MouthRecipes.Open, MouthRecipes.Parts - MouthRecipes.Open).Select(part => Base(bases, part))
                .Any(changes => changes == null || changes.Any(pair => string.IsNullOrEmpty(pair.Key) || !MotionExpressionMixes.Readable(pair.Value))))
            throw new InvalidDataException($"{name} has mouth shapes that can't be read.");
    }

    // Keys by frame within a document's frames (as bone keys), one per frame, each with a shape that exists and an Amount within 0 to MaxAmount.
    private static bool Ordered(ImmutableArray<MouthKey> keys)
    {
        var before = -1;
        foreach (var key in keys)
        {
            if (key == null || key.Frame <= before || key.Frame > TimelineDocument.MaxFrames || !Enum.IsDefined(key.Shape) || !float.IsFinite(key.Amount) || key.Amount is < 0 or > MaxAmount)
                return false;
            before = key.Frame;
        }
        return true;
    }
}
