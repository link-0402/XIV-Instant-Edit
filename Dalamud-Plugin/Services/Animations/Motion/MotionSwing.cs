using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// How a swing layer swings its bones: <paramref name="Count"/> full swings back and forth over the layer, toward
/// <paramref name="Direction"/> degrees in the floor plane (0 side to side, 90 front to back) and back the other way. Each bone leans
/// across its own length toward the direction, so a hanging tail, an arm and the spine all swing that way; the end of each chain
/// leans <paramref name="Tilt"/> degrees, shared out along the chain. <paramref name="Follow"/> (0 to 1) is how far the lower bones
/// trail the top one: at 1 the end of a chain runs half a swing behind it. <paramref name="Twist"/> turns the bones about their own
/// length, shared out the same way; <paramref name="Shape"/> from 0 (a sine) to 1 lingers longer at each end. With
/// <paramref name="TwinsOpposite"/>, the right bone of a swung left and right pair swings half a swing behind. <paramref name="Holds"/>
/// are the feet and hands that stay where they are while the bones above them swing. <paramref name="Mirrored"/> (<see cref="MotionFlip"/>)
/// twists the other way and swings the left bone of a pair behind instead. Saved by <see cref="MotionSwingJson"/>, which
/// reads the swings saved before Follow.
/// </summary>
[JsonConverter(typeof(MotionSwingJson))]
internal sealed record MotionSwing(int Count = 2, float Direction = 0, float Tilt = 10, float Twist = 0, float Follow = .4f, float Shape = 0,
    bool TwinsOpposite = true, SwingHolds Holds = SwingHolds.None, bool Mirrored = false);

/// <summary>The ends a swing layer holds where they are. Saved as numbers.</summary>
[Flags]
internal enum SwingHolds : byte
{
    None = 0,
    FootL = 1,
    FootR = 2,
    HandL = 4,
    HandR = 8,
    All = FootL | FootR | HandL | HandR,
}

/// <summary>Swing layers: their settings checked, and their motion played onto a pose or a whole clip.</summary>
internal static class MotionSwings
{
    /// <summary>The most swings and the largest Tilt or Twist (degrees).</summary>
    public const int MaxCount = 64;
    public const float MaxAngle = 90;

    /// <summary>How far behind the top the end of a chain runs at Follow 1, in swings; and at most per bone down it.</summary>
    public const float MaxLag = .5f, MaxLagPerBone = .25f;

    /// <summary>The share of a swing over which a layer that doesn't wrap eases in at its start and out at its end.</summary>
    public const float EaseSwing = .25f;

    /// <summary>Each end a swing can hold and its bone.</summary>
    public static readonly ImmutableArray<(SwingHolds Hold, string Bone)> HoldBones =
        [(SwingHolds.FootL, PinChains.FootL), (SwingHolds.FootR, PinChains.FootR), (SwingHolds.HandL, "j_te_l"), (SwingHolds.HandR, "j_te_r")];

    /// <summary>Bones that swing as if they stood up, whatever their children: the root, the body, the hips and the head.</summary>
    private static readonly ImmutableHashSet<string> Upright = ["n_root", PinChains.Body, PinChains.Hips, "j_kao"];

    /// <summary>Throws <see cref="InvalidDataException"/> when a setting is out of range; <paramref name="name"/> names the layer.</summary>
    internal static void Validate(MotionSwing swing, string name)
    {
        if (swing.Count is < 1 or > MaxCount || !In(swing.Direction, -180, 180) || !In(swing.Tilt, 0, MaxAngle) || !In(swing.Twist, 0, MaxAngle) ||
            !In(swing.Follow, 0, 1) || !In(swing.Shape, 0, 1) || (swing.Holds & ~SwingHolds.All) != 0)
            throw new InvalidDataException($"{name} has a swing setting out of range.");
    }

    private static bool In(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;

    /// <summary>
    /// What the layer holds: each ticked end the skeleton has below a swung bone, with the chain from below the hips and below every
    /// swung bone down to it, so holding it never undoes the swing (<see cref="HipSolver.Chains"/>). Empty without holds.
    /// </summary>
    public static ImmutableArray<HipAnchor> Anchors(SkeletonDescription skeleton, MotionLayer layer, Dictionary<string, int> index)
    {
        if (layer.Swing is not { Holds: not SwingHolds.None } swing)
            return [];
        var swung = layer.Bones.Where(index.ContainsKey).Select(name => index[name]).ToArray();
        // An end under no swung bone doesn't move, so it has nothing to hold.
        var ends = HoldBones.Where(end => swing.Holds.HasFlag(end.Hold) && index.TryGetValue(end.Bone, out var bone) &&
                                          swung.Any(above => PinChains.IsBelow(skeleton, bone, above)))
            .Select(end => end.Bone);
        return HipSolver.Chains(skeleton, HipSolver.Candidates(skeleton, ends), layer.Bones.Contains);
    }

    /// <summary>
    /// The layer's bones in skeleton order, parents first. A bone with no swung bone above it starts a chain; each bone's nearest
    /// swung bone above it is its parent in the chain (<see cref="SwingBone.Above"/>, an index into the plan). Each takes an even part
    /// of what its chain above has left, so the shares add up to 1 at the end of every branch (<see cref="SwingBone.Share"/>, the
    /// running total). <see cref="SwingBone.Lag"/> is how far, in swings, it runs behind its chain's top: Follow times
    /// <see cref="MaxLag"/> at the deepest bone (<see cref="SwingBone.Most"/>), but at most <see cref="MaxLagPerBone"/> for each bone
    /// down, and evenly between. Throws for a bone the skeleton lacks.
    /// </summary>
    public static SwingBone[] Plan(SkeletonDescription skeleton, MotionLayer layer, Dictionary<string, int> index)
    {
        var swing = layer.Swing ?? new MotionSwing();
        var bones = skeleton.Bones;
        var picked = new HashSet<int>();
        foreach (var name in layer.Bones)
            picked.Add(index.TryGetValue(name, out var bone) ? bone : throw MotionEvaluator.Missing(name));
        // Each swung bone's nearest swung bone above it, how many swung bones lie above it and, at most, below it, and its chain's top.
        var above = new Dictionary<int, int>();
        var up = new Dictionary<int, int>();
        var down = picked.ToDictionary(b => b, _ => 0);
        var top = new Dictionary<int, int>();
        foreach (var b in picked)
        {
            var count = 0;
            top[b] = b;
            for (var parent = (int)bones[b].Parent; parent >= 0; parent = bones[parent].Parent)
                if (picked.Contains(parent))
                {
                    if (count++ == 0)
                        above[b] = parent;
                    top[b] = parent;
                }
            up[b] = count;
        }
        // Children come after their parents, so the deepest runs reach the top last to first.
        foreach (var b in picked.OrderByDescending(b => b))
            if (above.TryGetValue(b, out var parent))
                down[parent] = Math.Max(down[parent], down[b] + 1);
        var used = new Dictionary<int, float>();
        foreach (var b in picked.Order())
        {
            var before = above.TryGetValue(b, out var parent) ? used[parent] : 0;
            used[b] = before + (1 - before) / (1 + down[b]);
        }
        var order = picked.Order().ToArray();
        var at = order.Select((b, i) => (b, i)).ToDictionary(pair => pair.b, pair => pair.i);
        // The bone points at its swung children; else at its own children; else on from its parent.
        int[] Aim(int b)
        {
            int[] aim = [.. picked.Where(c => above.TryGetValue(c, out var p) && p == b)];
            return aim.Length > 0 ? aim : [.. Enumerable.Range(b + 1, bones.Length - b - 1).Where(c => bones[c].Parent == b && bones[c].Reference.Position.LengthSquared() > 1e-8f)];
        }
        bool IsUpright(int b) => Upright.Contains(bones[b].Name) || bones[b].Parent < 0;
        var rest = MotionEvaluator.ModelSpace(skeleton, [.. bones.Select(bone => new MotionTransform(bone.Reference.Position, bone.Reference.Rotation, Vector3.One))]);
        return
        [
            .. order.Select(b =>
            {
                var name = bones[b].Name;
                var twin = MotionMirror.Twin(name);
                var opposite = swing.TwinsOpposite && MotionMirror.Side(name) == (swing.Mirrored ? 'l' : 'r') && twin != null && index.TryGetValue(twin, out var other) && picked.Contains(other);
                var deepest = down[top[b]];
                var most = Math.Min(MaxLag * swing.Follow, MaxLagPerBone * deepest);
                var hang = bones[top[b]].Parent;
                var length = IsUpright(top[b]) ? Vector3.UnitY : Pointing(skeleton, rest, top[b], Aim(top[b]), Vector3.UnitY);
                return new SwingBone(b, above.TryGetValue(b, out var parent) ? at[parent] : -1, used[b], most * up[b] / Math.Max(1, deepest), most, opposite ? -1 : 1,
                    IsUpright(b), Aim(b), hang, hang >= 0 ? Quaternion.Inverse(RestTurn(skeleton, hang)) : Quaternion.Identity, length);
            }),
        ];
    }

    /// <summary>How <paramref name="bone"/> is turned in the character's space at the skeleton's rest pose.</summary>
    private static Quaternion RestTurn(SkeletonDescription skeleton, int bone)
    {
        var turn = Quaternion.Identity;
        for (var b = bone; b >= 0; b = skeleton.Bones[b].Parent)
            turn = skeleton.Bones[b].Reference.Rotation * turn;
        return Quaternion.Normalize(turn);
    }

    /// <summary>How much Shape 1 slows the wave at its ends and speeds it through the middle: there it runs at 1 - this of a sine's pace.</summary>
    public const float ShapeWarp = .4f;

    /// <summary>
    /// The wave at <paramref name="phase"/> swings in: a sine from 0 up to 1, back through 0 to -1 and home. As
    /// <paramref name="shape"/> rises to 1 its timing bends so it spends longer near each end, still moving: flattening the wave
    /// instead parked the bones at each end and snapped them across, and a trailing chain stuttered (the user's tail, 2026-11-30).
    /// Whole swings are taken off first, so a phase of a whole number is exactly 0.
    /// </summary>
    public static float Wave(float phase, float shape)
    {
        var p = phase - MathF.Floor(phase);
        return MathF.Sin(2 * MathF.PI * p + ShapeWarp * shape / 2 * MathF.Sin(4 * MathF.PI * p));
    }

    /// <summary>
    /// Where a bone <paramref name="lag"/> swings behind its chain's top is in its swing at <paramref name="frame"/>, from -1 to 1. On a
    /// loop the layer covers (<see cref="MotionEvaluator.Wraps"/>) the swings fit the loop and the lag runs round the seam. Otherwise the
    /// layer's span, or up to the end of a motion <paramref name="end"/> frames long when the layer reaches it
    /// (<see cref="MotionEvaluator.ReachesEnd"/>), holds the swings and the chain's longest lag <paramref name="most"/>, so the top bone
    /// finishes first and the trailing ones after it; each bone eases in over its first <see cref="EaseSwing"/> of a swing and out over
    /// its last, so it starts and ends at rest without a snap, every bone swinging at the same rate.
    /// </summary>
    public static float Value(MotionLayer layer, float lag, float most, float frame, float loop, float end = 0)
    {
        var swing = layer.Swing ?? new MotionSwing();
        if (MotionEvaluator.Wraps(layer, loop))
            return Wave(swing.Count * frame / loop - lag, swing.Shape);
        // A layer may end a frame or a fraction past the motion it reaches; its last swing then ends with the motion.
        var stop = MotionEvaluator.ReachesEnd(layer, end) ? Math.Min(layer.End, end) : layer.End;
        var span = stop - layer.Start;
        if (span <= 0)
            return 0;
        var phase = (swing.Count + most) * (frame - layer.Start) / span - lag;
        if (phase <= 0 || phase >= swing.Count)
            return 0;
        var ease = Math.Min(1, Math.Min(phase, swing.Count - phase) / EaseSwing);
        return Wave(phase, swing.Shape) * AnimationPoseRules.SmoothStep(ease);
    }

    /// <summary>
    /// Swings <paramref name="pose"/>'s planned bones (local transforms of the whole skeleton) as the layer has them at
    /// <paramref name="frame"/>, at <paramref name="weight"/> (the layer's amount through its fades), in a motion
    /// <paramref name="end"/> frames long (0 when unknown). The held ends (<paramref name="anchors"/>, from <see cref="Anchors"/>) then go
    /// back where the pose had them.
    /// </summary>
    public static void ApplyAt(SkeletonDescription skeleton, MotionTransform[] pose, MotionLayer layer, ReadOnlySpan<SwingBone> plan, float frame,
        float loop, float weight, float end = 0, ImmutableArray<HipAnchor> anchors = default)
    {
        if (plan.IsEmpty || weight <= 0 || !layer.Components.HasFlag(PoseComponents.Rotation))
            return;
        var start = MotionEvaluator.ModelSpace(skeleton, pose);
        Swing(skeleton, pose, start, layer, plan, frame, loop, end, weight);
        if (!anchors.IsDefaultOrEmpty)
            HipSolver.HoldAnchors(skeleton, pose, MotionEvaluator.ModelSpace(skeleton, pose), anchors.AsSpan(), start);
    }

    /// <summary>
    /// A swing layer over the whole clip, sample by sample as <see cref="ApplyAt"/> has it; only the bones it swings are written, and
    /// the chains that bend to keep its held ends where they were.
    /// </summary>
    public static void Apply(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float loop, float end, CancellationToken token)
    {
        var plan = Plan(clip.Skeleton, layer, index);
        if (plan.Length == 0 || !layer.Components.HasFlag(PoseComponents.Rotation))
            return;
        var anchors = Anchors(clip.Skeleton, layer, index);
        int[] written = [.. plan.Select(bone => bone.Bone).Union(HipSolver.Turned(anchors.AsSpan()))];
        var pose = new MotionTransform[clip.Bones];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var frame = clip.Frame(i);
            var weight = MotionEvaluator.Weight(layer, frame, end);
            if (weight <= 0)
                continue;
            for (var b = 0; b < pose.Length; b++)
                pose[b] = clip.Get(i, b);
            ApplyAt(clip.Skeleton, pose, layer, plan, frame, loop, weight, end, anchors);
            foreach (var bone in written)
                clip.Set(i, bone, pose[bone]);
        }
    }

    /// <summary>
    /// Turns each planned bone by its own part of the swing (its share less its chain parent's) at its own point of the wave, so a
    /// trailing chain bends evenly down its length: subtracting the parent's running total at another point of the wave bent the end
    /// joints hardest, from 18 degrees at the top to 64 at the end of a tail swung 90 at Follow 100% (review, 2026-11-30). With Follow
    /// the end then leans less than Tilt; at Follow 0 it leans all of it. A chain leans about one axis, across its top bone at rest
    /// toward the direction (straight up for the root, the body, the hips and the head; across the floor when it points along the
    /// direction): each bone's own axis flipped the lower bones of a tail that hangs down and curls back up. Each bone twists about its
    /// own length, read from the pose before the swing in its parent's space, so its parent's swing carries it. The axis and the
    /// direction ride with the bone the chain hangs from, as it has turned from its rest pose: a tail swung up and down stays up and
    /// down to the hips however the motion tilts them, where against the floor it leaked sideways (the user's idle, 2026-11-30).
    /// </summary>
    private static void Swing(SkeletonDescription skeleton, MotionTransform[] pose, MotionTransform[] model, MotionLayer layer, ReadOnlySpan<SwingBone> plan,
        float frame, float loop, float end, float weight)
    {
        var swing = layer.Swing!;
        var radians = swing.Direction * MathF.PI / 180;
        var level = new Vector3(MathF.Cos(radians), 0, MathF.Sin(radians));
        var (tilt, twist) = (swing.Tilt * MathF.PI / 180, (swing.Mirrored ? -swing.Twist : swing.Twist) * MathF.PI / 180);
        for (var i = 0; i < plan.Length; i++)
        {
            var bone = plan[i];
            var part = bone.Share - (bone.Above >= 0 ? plan[bone.Above].Share : 0);
            var by = bone.Sign * part * Value(layer, bone.Lag, bone.Most, frame, loop, end) * weight;
            if (by == 0)
                continue;
            var b = bone.Bone;
            var carried = bone.Hang >= 0 ? Quaternion.Normalize(model[bone.Hang].Rotation * bone.HangRest) : Quaternion.Identity;
            var across = Vector3.Cross(bone.ChainLength, level);
            var axis = Vector3.Transform(across.LengthSquared() > 1e-6f ? Vector3.Normalize(across) : Vector3.Normalize(Vector3.Cross(Vector3.UnitY, level)), carried);
            var length = Along(skeleton, model, bone, carried);
            var parent = skeleton.Bones[b].Parent;
            var into = parent >= 0 ? Quaternion.Inverse(model[parent].Rotation) : Quaternion.Identity;
            var turn = Quaternion.CreateFromAxisAngle(Vector3.Transform(axis, into), by * tilt) *
                       Quaternion.CreateFromAxisAngle(Vector3.Transform(length, into), by * twist);
            pose[b] = pose[b] with { Rotation = Quaternion.Normalize(turn * pose[b].Rotation) };
        }
    }

    /// <summary>
    /// Which way <paramref name="bone"/> points in the character's space in <paramref name="model"/>, a unit vector; up, as
    /// <paramref name="carried"/> turns it, for an upright bone or when it can't tell.
    /// </summary>
    private static Vector3 Along(SkeletonDescription skeleton, MotionTransform[] model, SwingBone bone, Quaternion carried)
    {
        var up = Vector3.Transform(Vector3.UnitY, carried);
        return bone.Upright ? up : Pointing(skeleton, model, bone.Bone, bone.Aim, up);
    }

    /// <summary>Which way <paramref name="bone"/> points in <paramref name="model"/>, at the bones it aims at or on from its parent; <paramref name="otherwise"/> when it can't tell.</summary>
    private static Vector3 Pointing(SkeletonDescription skeleton, MotionTransform[] model, int bone, int[] aim, Vector3 otherwise)
    {
        var head = model[bone].Position;
        var sum = Vector3.Zero;
        foreach (var child in aim)
            if (model[child].Position - head is var to && to.LengthSquared() > 1e-10f)
                sum += Vector3.Normalize(to);
        if (sum.LengthSquared() < 1e-8f && skeleton.Bones[bone].Parent is var parent and >= 0)
            sum = head - model[parent].Position;
        return sum.LengthSquared() > 1e-10f ? Vector3.Normalize(sum) : otherwise;
    }
}

/// <summary>
/// One bone a swing layer swings: its index, its chain parent's place in the plan (-1 at a chain's top), its running share of Tilt
/// and Twist, how many swings it runs behind its chain's top and the most any bone of its chain does, its way (-1 for the right twin
/// of a pair swinging opposite), whether it swings as if it stood up, the bones it points at, the bone its chain hangs from (-1
/// for none) with the inverse of how that bone is turned at rest, so the swing's direction turns with it, and which way its chain's
/// top bone points at rest (up for an upright one), in the character's space.
/// </summary>
internal readonly record struct SwingBone(int Bone, int Above, float Share, float Lag, float Most, float Sign, bool Upright, int[] Aim, int Hang,
    Quaternion HangRest, Vector3 ChainLength);

/// <summary>
/// Saves a swing's settings as named values, its holds as a number. A swing saved before Follow loads as close as it can: a
/// follow-through's lag becomes the default Follow and its leftover Twist goes (it never applied); a plain swing's Delay in frames
/// becomes Follow by <see cref="DelayFrames"/>. Their Slide, Spread, Stiffness, Bounce and Hang are gone.
/// </summary>
internal sealed class MotionSwingJson : JsonConverter<MotionSwing>
{
    /// <summary>The old Delay, in frames, that loads as Follow 1.</summary>
    public const float DelayFrames = 15;

    public override MotionSwing Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Swing settings must be an object.");
        var made = new MotionSwing();
        float Number(string name, float fallback) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetSingle() : fallback;
        bool Flag(string name, bool fallback) => root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
        var count = root.TryGetProperty(nameof(MotionSwing.Count), out var counted) && counted.ValueKind == JsonValueKind.Number && counted.TryGetInt32(out var whole) ? whole : made.Count;
        var holds = root.TryGetProperty(nameof(MotionSwing.Holds), out var held) && held.ValueKind == JsonValueKind.Number && held.TryGetInt32(out var bits) ? (SwingHolds)bits : SwingHolds.None;
        var followThrough = Flag("FollowThrough", false);
        var follow = root.TryGetProperty(nameof(MotionSwing.Follow), out _) ? Number(nameof(MotionSwing.Follow), made.Follow)
            : followThrough ? made.Follow
            : Math.Clamp(Number("Delay", 3) / DelayFrames, 0, 1);
        return new MotionSwing(count, Number(nameof(MotionSwing.Direction), made.Direction), Number(nameof(MotionSwing.Tilt), made.Tilt),
            followThrough ? 0 : Number(nameof(MotionSwing.Twist), made.Twist), follow, Number(nameof(MotionSwing.Shape), made.Shape),
            Flag(nameof(MotionSwing.TwinsOpposite), made.TwinsOpposite), holds, Flag(nameof(MotionSwing.Mirrored), false));
    }

    public override void Write(Utf8JsonWriter writer, MotionSwing value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber(nameof(MotionSwing.Count), value.Count);
        writer.WriteNumber(nameof(MotionSwing.Direction), value.Direction);
        writer.WriteNumber(nameof(MotionSwing.Tilt), value.Tilt);
        writer.WriteNumber(nameof(MotionSwing.Twist), value.Twist);
        writer.WriteNumber(nameof(MotionSwing.Follow), value.Follow);
        writer.WriteNumber(nameof(MotionSwing.Shape), value.Shape);
        writer.WriteBoolean(nameof(MotionSwing.TwinsOpposite), value.TwinsOpposite);
        writer.WriteNumber(nameof(MotionSwing.Holds), (int)value.Holds);
        if (value.Mirrored)
            writer.WriteBoolean(nameof(MotionSwing.Mirrored), true);
        writer.WriteEndObject();
    }
}
