using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A part of the face an expression mix changes. Saved as numbers. Brows to Nose follow <see cref="PoseMap.FaceGroups"/>' order;
/// Other is every bone in no group.
/// </summary>
internal enum FacePart : byte
{
    Brows,
    Eyes,
    Mouth,
    Jaw,
    Tongue,
    Cheeks,
    Nose,
    Other,
}

/// <summary>
/// One expression in a mix: its emote's face key, its name and how much of it applies (1 as the game plays it).
/// <paramref name="Changes"/> are its bones' changes by name, 10 floats each (rotation x y z w, position x y z, scale x y z):
/// the hint-1 delta against the bone's reference.
/// </summary>
internal sealed record MotionExpression(string Key, string Name, float Weight, ImmutableDictionary<string, ImmutableArray<float>> Changes);

/// <summary>
/// What an expression mix layer adds onto a face: the used expressions in the order they apply, the face parts it changes and
/// its side (null for both).
/// </summary>
internal sealed record MotionExpressionMix(ImmutableArray<MotionExpression> Expressions, ImmutableArray<FacePart> Parts, MotionSide? Side = null)
{
    public ImmutableArray<MotionExpression> Expressions { get; init; } = Expressions.IsDefault ? [] : Expressions;
    public ImmutableArray<FacePart> Parts { get; init; } = Parts.IsDefault ? [] : Parts;
}

/// <summary>One standalone expression as read for the open face: its changes, or the reason it can't be read.</summary>
internal sealed record ExpressionFace(string Key, string Name, ImmutableDictionary<string, ImmutableArray<float>>? Changes, string? Problem);

/// <summary>
/// The game's expressions added together on a face: each expression's change read from its clip, the mix's edits and checks,
/// and its play onto a pose. A change plays as the game plays a hint-1 face over another, so one expression at 100% on the
/// neutral face is that expression.
/// </summary>
internal static class MotionExpressionMixes
{
    /// <summary>The most an expression may apply: twice as far as the game plays it.</summary>
    public const float MaxWeight = 2;
    /// <summary>The most expressions one mix holds.</summary>
    public const int MaxExpressions = 64;
    // A bone turning less than this (degrees), moving less than this (metres) or scaling less than this keeps no change.
    private const float StillAngle = 1e-4f, StillMove = 1e-7f, StillScale = 1e-6f;
    private const int Stride = 10;

    /// <summary>Every face part, Other included.</summary>
    public static readonly ImmutableArray<FacePart> AllParts = [.. Enum.GetValues<FacePart>()];

    /// <summary>A new mix: no expressions, every part, both sides.</summary>
    public static MotionExpressionMix Default { get; } = new([], AllParts);

    /// <summary>
    /// The changes of the expression <paramref name="clip"/> plays, from its first sample (or <paramref name="sample"/>): each bone's
    /// hint-1 delta against its reference, as the game stores it. Bones that don't move are left out. Throws when a change can't be
    /// mixed: a bone scaled to 0 or less, or a value that isn't a number.
    /// </summary>
    public static ImmutableDictionary<string, ImmutableArray<float>> Changes(MotionClip clip, int sample = 0)
    {
        var changes = ImmutableDictionary.CreateBuilder<string, ImmutableArray<float>>(StringComparer.Ordinal);
        var bones = clip.Skeleton.Bones;
        for (var b = 0; b < bones.Length; b++)
        {
            var d = AnimationRetarget.Encode(clip.Get(sample, b), MotionTransform.From(bones[b].Reference), 1);
            if (Degrees(d.Rotation) < StillAngle && d.Position.Length() < StillMove && MathF.Abs(d.Scale.X - 1) < StillScale &&
                MathF.Abs(d.Scale.Y - 1) < StillScale && MathF.Abs(d.Scale.Z - 1) < StillScale)
                continue;
            ImmutableArray<float> change = [d.Rotation.X, d.Rotation.Y, d.Rotation.Z, d.Rotation.W, d.Position.X, d.Position.Y, d.Position.Z, d.Scale.X, d.Scale.Y, d.Scale.Z];
            // A change a saved mix would refuse (a bone scaled to 0 or less, a value that isn't a number) can't go in one.
            if (!Readable(change))
                throw new InvalidDataException("This expression has a bone change that can't be mixed.");
            changes[bones[b].Name] = change;
        }
        return changes.ToImmutable();
    }

    private static float Degrees(Quaternion q) => 2 * MathF.Atan2(new Vector3(q.X, q.Y, q.Z).Length(), MathF.Abs(q.W)) * 180 / MathF.PI;

    /// <summary>The face part <paramref name="bone"/> is in: the first face group that holds it, or Other.</summary>
    public static FacePart PartOf(string bone)
    {
        for (var i = 0; i < PoseMap.FaceGroups.Length; i++)
            if (PoseMap.FaceGroups[i].Contains(bone))
                return (FacePart)i;
        return FacePart.Other;
    }

    /// <summary>Whether <paramref name="mix"/> changes <paramref name="bone"/>: its part is on, and it is on the mix's side or in the middle.</summary>
    public static bool Allowed(string bone, MotionExpressionMix mix)
    {
        if (!mix.Parts.Contains(PartOf(bone)))
            return false;
        if (mix.Side is not { } side)
            return true;
        var on = MotionMirror.Side(bone);
        return on == '\0' || on == (side == MotionSide.Left ? 'l' : 'r');
    }

    /// <summary>
    /// <paramref name="parts"/> with <paramref name="part"/> turned on or off. Other is on only while every part in
    /// <paramref name="present"/> (the parts the face has) is on. In <see cref="FacePart"/> order.
    /// </summary>
    public static ImmutableArray<FacePart> Toggle(ImmutableArray<FacePart> parts, FacePart part, IReadOnlyCollection<FacePart> present)
    {
        var on = parts.IsDefault ? new HashSet<FacePart>() : new HashSet<FacePart>(parts);
        if (!on.Remove(part))
            on.Add(part);
        on.Remove(FacePart.Other);
        if (present.Where(p => p != FacePart.Other).All(on.Contains))
            on.Add(FacePart.Other);
        return [.. AllParts.Where(on.Contains)];
    }

    /// <summary>
    /// <paramref name="mix"/> with <paramref name="face"/> at <paramref name="weight"/> (kept within 0 to <see cref="MaxWeight"/>):
    /// added with its changes when new, its weight changed when there, removed at 0. A face read now gives the entry its current
    /// changes (a mod's replaced face, a mix pasted from another face); one that can't be read keeps the saved ones. Expressions
    /// keep name order. A new face that can't be read, or a new one past <see cref="MaxExpressions"/>, changes nothing.
    /// </summary>
    public static MotionExpressionMix WithWeight(MotionExpressionMix mix, ExpressionFace face, float weight)
    {
        weight = float.IsFinite(weight) ? Math.Clamp(weight, 0, MaxWeight) : 0;
        var at = -1;
        for (var i = 0; i < mix.Expressions.Length && at < 0; i++)
            if (string.Equals(mix.Expressions[i].Key, face.Key, StringComparison.Ordinal))
                at = i;
        // A saved entry plays from its own changes, so it stays editable when its face can't be read now.
        if (face.Changes == null && at < 0)
            return mix;
        if (weight <= 0)
            return at < 0 ? mix : mix with { Expressions = mix.Expressions.RemoveAt(at) };
        if (at >= 0)
            return mix with { Expressions = mix.Expressions.SetItem(at, mix.Expressions[at] with { Weight = weight, Changes = face.Changes ?? mix.Expressions[at].Changes }) };
        if (mix.Expressions.Length >= MaxExpressions)
            return mix;
        return mix with
        {
            Expressions = [.. mix.Expressions.Append(new MotionExpression(face.Key, face.Name, weight, face.Changes!)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)],
        };
    }

    /// <summary>
    /// <paramref name="mix"/> with every expression's changes dropped, for a mix pasted onto a face: its changes are read for that
    /// face (<see cref="Fill"/>), and until then it changes nothing.
    /// </summary>
    public static MotionExpressionMix Unread(MotionExpressionMix mix) =>
        mix.Expressions.All(e => e.Changes.IsEmpty) ? mix
            : mix with { Expressions = [.. mix.Expressions.Select(e => e with { Changes = ImmutableDictionary<string, ImmutableArray<float>>.Empty })] };

    /// <summary>Whether an expression of <paramref name="mix"/> has no changes yet, so it waits for <see cref="Fill"/>.</summary>
    public static bool Waiting(MotionExpressionMix mix) => mix.Expressions.Any(e => e.Changes.IsEmpty);

    /// <summary>
    /// <paramref name="mix"/> with each expression that has no changes taking those <paramref name="read"/> has for its face; one the
    /// read can't play keeps none. The same instance when none changes.
    /// </summary>
    public static MotionExpressionMix Fill(MotionExpressionMix mix, IReadOnlyList<ExpressionFace> read)
    {
        var expressions = mix.Expressions;
        for (var i = 0; i < expressions.Length; i++)
            if (expressions[i].Changes.IsEmpty && read.FirstOrDefault(face => face.Key == expressions[i].Key) is { Changes: { IsEmpty: false } changes })
                expressions = expressions.SetItem(i, expressions[i] with { Changes = changes });
        return expressions == mix.Expressions ? mix : mix with { Expressions = expressions };
    }

    /// <summary>Whether <paramref name="mix"/> moves anything: an expression above 0 that changes a bone it allows.</summary>
    public static bool Moves(MotionExpressionMix mix) =>
        mix.Expressions.Any(e => e.Weight > 0 && e.Changes.Keys.Any(bone => Allowed(bone, mix)));

    /// <summary>The bones <paramref name="layer"/>'s mix changes: those its used expressions change that it allows.</summary>
    public static IEnumerable<string> Moved(MotionLayer layer) =>
        layer.Mix is not { } mix
            ? []
            : mix.Expressions.Where(e => e.Weight > 0).SelectMany(e => e.Changes.Keys).Where(bone => Allowed(bone, mix)).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Plays <paramref name="layer"/>'s mix onto one pose at <paramref name="weight"/> (its amount through its fades): each
    /// expression in list order, its change scaled by its weight times the layer's, turned before the bone's own turn and
    /// its position (the game's hint-1 play), its scale multiplied in. Turns, moves and scales always apply; bones the mix
    /// doesn't allow or the skeleton lacks are skipped.
    /// </summary>
    public static void Apply(Span<MotionTransform> pose, MotionLayer layer, Dictionary<string, int> index, float weight)
    {
        if (weight > 0)
            Play(pose, Resolve(layer, index), weight);
    }

    /// <summary>One bone's change, with the bone found on a skeleton.</summary>
    internal readonly record struct BoneChange(int Bone, ImmutableArray<float> Change);

    /// <summary>An expression's weight and the changes it plays on a skeleton, in the order they apply.</summary>
    internal readonly record struct ResolvedExpression(float Weight, BoneChange[] Changes);

    /// <summary>
    /// <paramref name="layer"/>'s mix found once on the skeleton <paramref name="index"/> names, to <see cref="Play"/> on many poses: its
    /// expressions above 0 in list order, with the bones it allows and the skeleton has.
    /// </summary>
    internal static ResolvedExpression[] Resolve(MotionLayer layer, Dictionary<string, int> index) =>
        layer.Mix is not { } mix
            ? []
            : [.. mix.Expressions.Where(e => e.Weight > 0).Select(e => new ResolvedExpression(e.Weight, Resolve(e.Changes, index, bone => Allowed(bone, mix))))];

    /// <summary><paramref name="changes"/> on the bones <paramref name="index"/> has and <paramref name="allowed"/> takes, in their own order.</summary>
    internal static BoneChange[] Resolve(ImmutableDictionary<string, ImmutableArray<float>> changes, Dictionary<string, int> index, Func<string, bool> allowed)
    {
        var resolved = new List<BoneChange>(changes.Count);
        foreach (var (bone, c) in changes)
            if (index.TryGetValue(bone, out var b) && allowed(bone))
                resolved.Add(new(b, c));
        return [.. resolved];
    }

    /// <summary>Plays a resolved mix onto one pose at <paramref name="weight"/>, as <see cref="Apply"/> describes.</summary>
    internal static void Play(Span<MotionTransform> pose, ResolvedExpression[] mix, float weight)
    {
        foreach (var e in mix)
        {
            var k = e.Weight * weight;
            if (!(k > 0))
                continue;
            foreach (var (b, c) in e.Changes)
                pose[b] = ApplyDelta(pose[b], c.AsSpan(), k);
        }
    }

    /// <summary>
    /// <paramref name="pose"/> with the hint-1 change <paramref name="c"/> (rotation x y z w, position x y z, scale x y z) played on it
    /// <paramref name="k"/> times as strongly: turned before the bone's own turn and its position, its scale multiplied in.
    /// </summary>
    public static MotionTransform ApplyDelta(MotionTransform pose, ReadOnlySpan<float> c, float k)
    {
        var q = new Quaternion(c[0], c[1], c[2], c[3]);
        var dq = Quaternion.Normalize(MotionEvaluator.Pow(q.W < 0 ? -q : q, k));
        var p = new Vector3(c[4], c[5], c[6]) * k;
        var s = new Vector3(MathF.Pow(c[7], k), MathF.Pow(c[8], k), MathF.Pow(c[9], k));
        return new(p + Vector3.Transform(pose.Position, dq), Quaternion.Normalize(dq * pose.Rotation), s * pose.Scale);
    }

    /// <summary>Throws when <paramref name="mix"/> can't be read: its expressions, weights, changes, parts or side.</summary>
    public static void Validate(MotionExpressionMix mix, string name)
    {
        if (mix.Expressions.Length > MaxExpressions ||
            mix.Expressions.Any(e => e == null || e.Key == null || e.Name == null || e.Changes == null || !float.IsFinite(e.Weight) || e.Weight < 0 ||
                                     e.Weight > MaxWeight || e.Changes.Any(pair => string.IsNullOrEmpty(pair.Key) || !Readable(pair.Value))) ||
            mix.Expressions.Select(e => e.Key).Distinct(StringComparer.Ordinal).Count() != mix.Expressions.Length ||
            mix.Parts.Any(part => !Enum.IsDefined(part)) || mix.Side is { } side && !Enum.IsDefined(side))
            throw new InvalidDataException($"{name} has an expression mix that can't be read.");
    }

    // Ten finite values with a turn that has a length and a scale above 0 on every axis (a weight's power of it stays a number).
    internal static bool Readable(ImmutableArray<float> change) =>
        !change.IsDefault && change.Length == Stride && change.All(float.IsFinite) &&
        change[0] * change[0] + change[1] * change[1] + change[2] * change[2] + change[3] * change[3] > 1e-12f &&
        change[7] > 0 && change[8] > 0 && change[9] > 0;

    /// <summary>Whether two mixes are the same, value by value (a record compares their arrays and changes by reference).</summary>
    public static bool Same(MotionExpressionMix? a, MotionExpressionMix? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Side == b.Side && a.Parts.SequenceEqual(b.Parts) && a.Expressions.Length == b.Expressions.Length &&
        a.Expressions.Zip(b.Expressions).All(pair => pair.First.Key == pair.Second.Key && pair.First.Name == pair.Second.Name &&
                                                     pair.First.Weight.Equals(pair.Second.Weight) && SameChanges(pair.First.Changes, pair.Second.Changes));

    internal static bool SameChanges(ImmutableDictionary<string, ImmutableArray<float>> a, ImmutableDictionary<string, ImmutableArray<float>> b) =>
        ReferenceEquals(a, b) || a.Count == b.Count && a.All(bone => b.TryGetValue(bone.Key, out var other) && other.SequenceEqual(bone.Value));

    /// <summary>The mixed expressions' names in list order, such as "Smile, Surprised"; "No expressions" for none.</summary>
    public static string Summary(MotionExpressionMix? mix) =>
        mix is { Expressions.Length: > 0 } ? string.Join(", ", mix.Expressions.Select(e => e.Name)) : "No expressions";
}
