using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>One soft area a jiggle layer bounces: whether it is ticked, and its own strength (1 is 100%, up to <see cref="MotionJiggles.MaxPart"/>).</summary>
internal sealed record JigglePart(JiggleArea Area, bool On = true, float Strength = 1);

/// <summary>
/// How a jiggle layer bounces the body's soft areas: each ticked part's bones (<see cref="BodyJiggleBones"/>) trail the body's motion
/// like flesh on a spring, so they lag about a fifth of a second behind each move and swing on when it stops. <paramref name="Settle"/>
/// (0 to 1) is how soon the swing dies down: at 0 it bounces on, at 1 it settles without swinging past. The layer's amount is the
/// overall strength. Journals written before it load with none.
/// </summary>
internal sealed record MotionJiggle(ImmutableArray<JigglePart> Parts = default, float Settle = MotionJiggles.DefaultSettle)
{
    public ImmutableArray<JigglePart> Parts { get; init; } = Parts.IsDefault ? MotionJiggles.DefaultParts : Parts;
}

/// <summary>
/// Jiggle layers: their settings checked, and their bounce played onto a whole clip. Each bone's tip, a lever's length out along its
/// own X axis (where the body's physics bones point), is followed by a spring that feels only the body's changes of speed: steady
/// motion leaves it where it is, a start leaves it behind and a stop carries it on. The spring's offset from the tip turns the bone
/// toward its part across the bone and moves the bone part of the way. Needs the motion before and after a frame, so the single-pose evaluation leaves it out.
/// </summary>
internal static class MotionJiggles
{
    /// <summary>The largest part strength, and the Settle a new layer starts with.</summary>
    public const float MaxPart = 3, DefaultSettle = .3f;

    /// <summary>
    /// The spring's own rate. Low enough that at a thrust's beat (1.2 to 2 a second) the flesh trails the body by 0.14 to 0.2 seconds,
    /// as modded animations with jiggle variants key it (vault <c>Animation Editing/Jiggle in Animations.md</c>).
    /// </summary>
    public const float NaturalHz = 1;

    /// <summary>How far out along the bone the spring pulls (metres), and the share of the spring's offset the bone moves by.</summary>
    public const float Lever = .1f, MoveShare = .5f;

    /// <summary>The most a bone turns (degrees) or moves (metres), whatever the strengths.</summary>
    public const float MaxTurn = 75, MaxMove = .15f;

    /// <summary>The steps the spring takes between two samples, and how long a looping clip plays before its bounce is read (seconds).</summary>
    private const int Steps = 8;
    private const float Settling = 20;

    /// <summary>
    /// The areas a jiggle layer offers, in the panel's order. Not the thighs: the game mutes every clip's tracks on their jiggle
    /// bones (measured 2026-12-08), and the user ruled against moving the leg bones instead.
    /// </summary>
    public static readonly ImmutableArray<JiggleArea> Areas = [JiggleArea.Breasts, JiggleArea.Butt, JiggleArea.Belly];

    /// <summary>Every area ticked at full strength: what a new layer and a payload without parts hold.</summary>
    public static readonly ImmutableArray<JigglePart> DefaultParts = [.. Areas.Select(area => new JigglePart(area))];

    /// <summary>Throws <see cref="InvalidDataException"/> when a setting is out of range; <paramref name="name"/> names the layer.</summary>
    internal static void Validate(MotionJiggle jiggle, string name)
    {
        var parts = jiggle.Parts.IsDefault ? [] : jiggle.Parts;
        if (parts.Any(part => part == null || !Areas.Contains(part.Area)) || parts.Select(part => part.Area).Distinct().Count() != parts.Length)
            throw new InvalidDataException($"{name} lists a part twice or a part that can't be read.");
        if (parts.Any(part => !In(part.Strength, 0, MaxPart)) || !In(jiggle.Settle, 0, 1))
            throw new InvalidDataException($"{name} has a jiggle setting out of range.");
    }

    private static bool In(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;

    /// <summary>Whether a jiggle bounces anything: a part ticked with some strength.</summary>
    public static bool Moves(MotionJiggle jiggle) => jiggle.Parts.Any(part => part is { On: true, Strength: > 0 });

    /// <summary>Whether two jiggles hold the same settings.</summary>
    public static bool Same(MotionJiggle? a, MotionJiggle? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Settle == b.Settle && a.Parts.SequenceEqual(b.Parts);

    /// <summary>
    /// <paramref name="jiggle"/> kept valid: one part per area it offers, in their order, a missing one unticked, and strengths and
    /// settle in range (one that isn't a number at its default). The same record when it already is.
    /// </summary>
    public static MotionJiggle Fitted(MotionJiggle jiggle)
    {
        static float Fit(float value, float max, float fallback) => float.IsFinite(value) ? Math.Clamp(value, 0, max) : fallback;
        ImmutableArray<JigglePart> parts = [.. Areas.Select(area => jiggle.Parts.FirstOrDefault(part => part?.Area == area) is { } part
            ? part with { Strength = Fit(part.Strength, MaxPart, 1) } : new JigglePart(area, false))];
        var settle = Fit(jiggle.Settle, 1, DefaultSettle);
        return parts.SequenceEqual(jiggle.Parts) && settle.Equals(jiggle.Settle) ? jiggle : jiggle with { Parts = parts, Settle = settle };
    }

    /// <summary><paramref name="area"/>'s part of <paramref name="jiggle"/>; unticked when it lists none.</summary>
    public static JigglePart Part(MotionJiggle jiggle, JiggleArea area) =>
        jiggle.Parts.FirstOrDefault(part => part?.Area == area) ?? new JigglePart(area, false);

    /// <summary><paramref name="jiggle"/> with <paramref name="part"/> in its area's place (<see cref="Fitted"/>).</summary>
    public static MotionJiggle WithPart(MotionJiggle jiggle, JigglePart part) =>
        Fitted(jiggle with { Parts = [part, .. jiggle.Parts.Where(other => other?.Area != part.Area)] });

    /// <summary>The spring's damping ratio for <paramref name="settle"/>: from 0.1, which bounces on, to 1, which never swings past.</summary>
    public static float Damping(float settle) => .1f + .9f * Math.Clamp(settle, 0, 1);

    /// <summary>
    /// The bones the layer bounces, by index, ascending, each with its part's strength: every ticked part's bones the skeleton has
    /// (<see cref="BodyJiggleBones.Topmost"/>), without one that hangs below another of them, so nothing turns twice. A part the
    /// skeleton has no bones for adds none.
    /// </summary>
    public static (int Bone, float Strength)[] Plan(SkeletonDescription skeleton, MotionLayer layer, Dictionary<string, int> index)
    {
        if (layer.Jiggle is not { } jiggle)
            return [];
        var strengths = new Dictionary<int, float>();
        foreach (var part in jiggle.Parts)
            if (part is { On: true, Strength: > 0 })
                foreach (var side in BodyJiggleBones.Sides(part.Area))
                    foreach (var bone in BodyJiggleBones.Topmost(skeleton, index, part.Area, side))
                        strengths.TryAdd(bone, part.Strength);
        bool Carried(int bone)
        {
            for (var b = skeleton.Bones[bone].Parent; b >= 0; b = skeleton.Bones[b].Parent)
                if (strengths.ContainsKey(b))
                    return true;
            return false;
        }
        return [.. strengths.Where(pair => !Carried(pair.Key)).OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value))];
    }

    /// <summary>The bones jiggle layer <paramref name="layer"/> writes, by index, ascending (<see cref="Plan"/>). None for other layers.</summary>
    public static ImmutableArray<int> Moved(SkeletonDescription skeleton, MotionLayer layer) =>
        layer.Kind == MotionLayerKind.Jiggle ? [.. Plan(skeleton, layer, MotionEvaluator.Index(skeleton)).Select(planned => planned.Bone)] : [];

    /// <summary>
    /// A jiggle layer over the whole clip; only the bones it bounces are written, never their scale. The springs run over the whole
    /// clip on the motion as it comes in, from rest on a clip that plays once; on a looping clip they run round the loop until they
    /// settle into it, so its seam is clean. The layer's weight (fades, weight points and amount) then scales what each sample takes.
    /// </summary>
    public static void Apply(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float loop, float end, CancellationToken token)
    {
        var rotate = layer.Components.HasFlag(PoseComponents.Rotation);
        var move = layer.Components.HasFlag(PoseComponents.Position);
        var plan = Plan(clip.Skeleton, layer, index);
        if (plan.Length == 0 || !rotate && !move || clip.Samples < 2)
            return;
        var skeleton = clip.Skeleton;
        var last = plan[^1].Bone;
        var samples = clip.Samples;
        // The motion as it comes in: each planned bone's tip and turn, and its parent's turn, in model space.
        var tips = new Vector3[plan.Length, samples];
        var turns = new Quaternion[plan.Length, samples];
        var parents = new Quaternion[plan.Length, samples];
        var model = new MotionTransform[last + 1];
        for (var s = 0; s < samples; s++)
        {
            if ((s & 63) == 0)
                token.ThrowIfCancellationRequested();
            for (var b = 0; b <= last; b++)
            {
                var parent = skeleton.Bones[b].Parent;
                var local = clip.Get(s, b);
                model[b] = parent < 0 ? local with { Rotation = Quaternion.Normalize(local.Rotation) } : MotionEvaluator.Compose(model[parent], local);
            }
            for (var p = 0; p < plan.Length; p++)
            {
                var bone = plan[p].Bone;
                var parent = skeleton.Bones[bone].Parent;
                tips[p, s] = model[bone].Position + Vector3.Transform(new Vector3(Lever, 0, 0), model[bone].Rotation);
                turns[p, s] = model[bone].Rotation;
                parents[p, s] = parent >= 0 ? model[parent].Rotation : Quaternion.Identity;
            }
        }
        var damping = Damping(layer.Jiggle!.Settle);
        var offsets = new Vector3[samples];
        for (var p = 0; p < plan.Length; p++)
        {
            token.ThrowIfCancellationRequested();
            Trail(clip, tips, p, damping, loop > 0, offsets);
            var bone = plan[p].Bone;
            for (var s = 0; s < samples; s++)
            {
                var weight = MotionEvaluator.Weight(layer, clip.Frame(s), end) * plan[p].Strength;
                if (weight <= 0)
                    continue;
                var by = offsets[s] * weight;
                var local = clip.Get(s, bone);
                if (rotate)
                    local = local with { Rotation = Quaternion.Normalize(local.Rotation * Lean(Vector3.Transform(by, Quaternion.Inverse(turns[p, s])))) };
                if (move)
                {
                    var shift = by * MoveShare;
                    if (shift.Length() > MaxMove)
                        shift *= MaxMove / shift.Length();
                    local = local with { Position = local.Position + Vector3.Transform(shift, Quaternion.Inverse(parents[p, s])) };
                }
                clip.Set(s, bone, local);
            }
        }
    }

    /// <summary>
    /// The turn, in the bone's own space, that leans it toward <paramref name="offset"/> (the spring's offset from the tip, in the bone's
    /// space): the tip, a lever out along X, swings to point through the offset's part across the bone; at most <see cref="MaxTurn"/>.
    /// The part along the bone is left to the move: a lag along the bone longer than the lever would otherwise turn it right round,
    /// flipping side with the least sway.
    /// </summary>
    private static Quaternion Lean(Vector3 offset)
    {
        var across = new Vector3(0, offset.Y, offset.Z);
        var length = across.Length();
        if (length < 1e-7f)
            return Quaternion.Identity;
        var angle = Math.Min(MathF.Atan2(length, Lever), MaxTurn * MathF.PI / 180);
        return Quaternion.CreateFromAxisAngle(Vector3.Cross(Vector3.UnitX, across / length), angle);
    }

    /// <summary>
    /// Runs the spring of plan bone <paramref name="p"/> over the clip and writes its offset from the tip at each sample into
    /// <paramref name="offsets"/>. Between two samples the tip moves at a steady speed, so the spring feels nothing but its own pull;
    /// at each sample the tip's change of speed throws it the other way. A clip that plays once starts it at rest, already moving with
    /// the tip; a loop plays round until it has run <see cref="Settling"/> seconds, from the seam's change of speed, and keeps its last lap.
    /// </summary>
    internal static void Trail(MotionClip clip, Vector3[,] tips, int p, float damping, bool loops, Vector3[] offsets)
    {
        var samples = clip.Samples;
        var omega = 2 * MathF.PI * NaturalHz;
        Vector3 Speed(int s)
        {
            var dt = clip.Time(s + 1) - clip.Time(s);
            return dt > 1e-6f ? (tips[p, s + 1] - tips[p, s]) / dt : Vector3.Zero;
        }
        var offset = Vector3.Zero;
        var velocity = Vector3.Zero;
        var laps = loops ? Math.Clamp((int)MathF.Ceiling(Settling / Math.Max(clip.Duration, 1e-3f)), 3, 400) : 1;
        for (var lap = 0; lap < laps; lap++)
        {
            // Into the loop's first sample the tip comes from its last lap's last speed; a clip played once starts moving with it.
            var before = loops ? Speed(samples - 2) : Speed(0);
            offsets[0] = offset;
            for (var s = 0; s < samples - 1; s++)
            {
                var speed = Speed(s);
                velocity -= speed - before;
                before = speed;
                var dt = (clip.Time(s + 1) - clip.Time(s)) / Steps;
                for (var step = 0; step < Steps; step++)
                {
                    velocity += (-omega * omega * offset - 2 * damping * omega * velocity) * dt;
                    offset += velocity * dt;
                }
                offsets[s + 1] = offset;
            }
        }
    }
}
