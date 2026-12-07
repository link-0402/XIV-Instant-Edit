using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A penetration layer on one pose. Giving: the shaft, a chain of bones top first, curls above the opening (a spot on the partner)
/// to pass through it, then bends on along the canal past it, and the part deep inside shrinks. Receiving: the opening's two side bones move apart and the opening bone
/// goes back along the skin (a front opening's) or in while the shaft is in.
/// Works on a sample's local transforms and their model space side by side, as <see cref="PinSolver"/> does, and keeps them in step.
/// Every ease exists so the result changes smoothly as the opening slides past a joint, past the tip or off to the side. Pure.
/// </summary>
internal static class PenetrationSolver
{
    /// <summary>The most passes the curl takes to bring the shaft through the opening.</summary>
    public const int AimPasses = 32;
    /// <summary>How far ahead of the shaft's top joint, in metres, the opening has to be for the full aim; at or behind it, none.</summary>
    public const float AimEase = 0.04f;
    /// <summary>How close the shaft comes to the opening, in metres (0.1 mm).</summary>
    public const float Tolerance = 0.0001f;
    /// <summary>A joint this far past the opening, in metres, runs along the canal.</summary>
    public const float BendLength = 0.03f;
    /// <summary>
    /// How far past the opening, in metres, a shaft joint goes before its bone starts to shrink, and over how much more it shrinks to
    /// <see cref="CollapsedScale"/>: the part inside the partner collapses so it never pokes out of her. The start keeps the shaft its
    /// full size where it enters.
    /// </summary>
    public const float CollapseStart = 0.02f, CollapseLength = 0.02f;
    /// <summary>The scale a shaft bone fully inside shrinks to; not 0, which has no inverse.</summary>
    public const float CollapsedScale = 0.01f;
    /// <summary>How far from the opening the shaft may cross its plane and be in, in metres, and over how much more that eases out.</summary>
    public const float OpeningRadius = 0.025f, RadiusEase = 0.01f;
    /// <summary>The depth, in metres, at which the side bones are fully apart.</summary>
    public const float OpenDepth = 0.02f;
    /// <summary>
    /// How far the opening bone goes for each side's move: a hand-posed clip had the front one 41 mm back with its sides 50 to 60 mm
    /// apart each (measured 2026-11-21). The skin carries about half of the bone's move.
    /// </summary>
    public const float PullShare = .75f;
    // The shaft bends along the canal only while it passes this close to the opening, eased out from the first to the second; wide
    // enough that a shaft whose aim eases out at full insertion still bends along the canal.
    private const float CloseMiss = 0.02f, FarMiss = 0.05f;
    // The shaft bends along the canal fully while it crosses the opening up to 90° off it (two actors facing each other enter 60° to
    // 70° off), easing to none at 120° off (the cosines): a shaft crossing against the canal is coming out, not going in.
    private const float FullIn = 0f, NoneIn = -0.5f;
    // A side bone this close to the canal's axis moves along the body's left or against it.
    private const float OnAxis = 0.001f;
    private const float Tiny = 1e-6f;

    /// <summary>The way into <paramref name="opening"/>: its model-space -X.</summary>
    public static Vector3 Inward(MotionTransform opening) => Vector3.Transform(-Vector3.UnitX, Quaternion.Normalize(opening.Rotation));

    /// <summary>
    /// The way back along the skin from the front <paramref name="opening"/>, toward the back one: its model-space -Y. A hand-posed
    /// clip had the bone 41 mm along it and under 4 mm in (measured 2026-11-21).
    /// </summary>
    public static Vector3 Backward(MotionTransform opening) => Vector3.Transform(-Vector3.UnitY, Quaternion.Normalize(opening.Rotation));

    /// <summary>
    /// The shaft's joints top first, then its tip: the last joint plus the last bone's own length (toward its first child off the joint,
    /// else on from its parent's joint). <paramref name="points"/> holds one more than <paramref name="shaft"/>.
    /// </summary>
    public static void Points(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> shaft, Span<Vector3> points)
    {
        if (points.Length != shaft.Length + 1)
            throw new ArgumentException("The points need one more than the shaft.", nameof(points));
        if (shaft.IsEmpty)
            return;
        for (var k = 0; k < shaft.Length; k++)
            points[k] = model[shaft[k]].Position;
        points[^1] = points[^2] + Vector3.Transform(Along(skeleton, local, shaft[^1]), Quaternion.Normalize(model[shaft[^1]].Rotation));
    }

    /// <summary>The length of the line through <paramref name="points"/>.</summary>
    public static float Length(ReadOnlySpan<Vector3> points)
    {
        var length = 0f;
        for (var k = 0; k + 1 < points.Length; k++)
            length += Vector3.Distance(points[k], points[k + 1]);
        return length;
    }

    /// <summary>
    /// Giving on one pose: the shaft curls through the opening (<see cref="Aim"/>), then bends on along the canal past it (Inside),
    /// then each shaft bone eases from where it was by <paramref name="weight"/>, and the bones inside shrink (Collapse) by that weight.
    /// Nothing at no weight, or with an opening that isn't finite.
    /// </summary>
    public static void Give(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> shaft, MotionTransform opening, float weight)
    {
        if (!(weight > 0) || shaft.IsEmpty || !Finite(opening.Position) || !Finite(opening.Rotation))
            return;
        var canal = Inward(opening);
        var along = Along(skeleton, local, shaft[^1]);
        if (!Finite(canal) || !Finite(along) || along == Vector3.Zero)
            return;
        weight = Math.Min(weight, 1);
        var count = shaft.Length;
        Span<Quaternion> was = count <= 64 ? stackalloc Quaternion[count] : new Quaternion[count];
        for (var i = 0; i < count; i++)
            was[i] = local[shaft[i]].Rotation;
        Span<float> collapse = count <= 64 ? stackalloc float[count] : new float[count];
        collapse.Clear();
        Aim(skeleton, local, model, shaft, opening.Position);
        Inside(skeleton, local, model, shaft, along, opening.Position, canal, collapse);
        if (weight < 1)
        {
            for (var i = 0; i < count; i++)
                local[shaft[i]] = local[shaft[i]] with { Rotation = MotionEvaluator.Slerp(was[i], local[shaft[i]].Rotation, weight) };
            PinSolver.Refresh(skeleton, local, model, shaft[0]);
        }
        Collapse(skeleton, local, model, shaft, collapse, weight);
    }

    /// <summary>
    /// Shrinks each shaft bone toward <see cref="CollapsedScale"/> by its share of <paramref name="collapse"/> (0 to 1, top first, never
    /// less than the bone above's) times <paramref name="weight"/>, as a scale on what the clip gives it. A bone's scale carries to
    /// the bones below, so each takes its own over the bone above's. Joints stay where they are: what reads the shaft's points (her
    /// depth, Follow) reads them as before.
    /// </summary>
    private static void Collapse(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> shaft, ReadOnlySpan<float> collapse,
        float weight)
    {
        var above = 1f;
        var first = -1;
        for (var k = 0; k < shaft.Length; k++)
        {
            var scale = 1 - (1 - CollapsedScale) * Math.Clamp(collapse[k] * weight, 0, 1);
            if (scale != above)
            {
                local[shaft[k]] = local[shaft[k]] with { Scale = local[shaft[k]].Scale * (scale / above) };
                if (first < 0)
                    first = shaft[k];
            }
            above = scale;
        }
        if (first >= 0)
            PinSolver.Refresh(skeleton, local, model, first);
    }

    /// <summary>
    /// Curls <paramref name="shaft"/> to pass through <paramref name="spot"/> (model space): the shaft is its joints and on along the last
    /// bone's length without end, so a spot nearer than the tip stays on it and one past it lies on the last bone's line. Each pass finds
    /// the shaft's point as far from the top joint as the spot is (<see cref="Crossing"/>) and takes the turn about the top joint that
    /// brings it onto the spot; a turn about the top keeps that distance, so the point moves smoothly as the spot slides, on a shaft the
    /// clip already bends too. Only the shaft before that point curls by it: each bone, top first, turns by the share of the arc from the
    /// top joint to the point that lies on it, and the bones past the point follow rigidly. The shares change smoothly as the point passes
    /// a joint, and a spot near the top never curls the shaft round on itself; for a spot past the tip every bone takes its length's
    /// share. The aim eases out as the spot nears the top joint: full from <see cref="AimEase"/> ahead of it along the first bone with a
    /// length, none at or behind its plane, each bone eased from where it was. Every joint stays where its parent has it.
    /// </summary>
    public static void Aim(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> shaft, Vector3 spot)
    {
        if (shaft.IsEmpty || !Finite(spot))
            return;
        var along = Along(skeleton, local, shaft[^1]);
        if (!Finite(along) || along == Vector3.Zero)
            return;
        // An opening at the shaft's root can't be passed through by turning: the aim fades out toward the top joint's plane, the first
        // bone with a length saying which way the shaft points there.
        var first = Vector3.Zero;
        for (var k = 0; k < shaft.Length && first == Vector3.Zero; k++)
            first = Unit(Bone(model, shaft, along, k));
        var ease = AnimationPoseRules.SmoothStep(Math.Clamp(Vector3.Dot(spot - model[shaft[0]].Position, first) / AimEase, 0, 1));
        if (!(ease > 0))
            return;
        var count = shaft.Length;
        Span<Quaternion> was = count <= 64 ? stackalloc Quaternion[count] : new Quaternion[count];
        for (var i = 0; i < count; i++)
            was[i] = local[shaft[i]].Rotation;
        for (var pass = 0; pass < AimPasses; pass++)
        {
            var point = Crossing(model, shaft, along, spot, out var segment, out var t);
            var top = model[shaft[0]].Position;
            if (Vector3.Distance(point, spot) <= Tolerance || (point - top).Length() < Tiny || (spot - top).Length() < Tiny)
                break;
            var turn = PinSolver.Between(point - top, spot - top);
            // The arc before the point; past the tip the last bone counts its own length only.
            var before = Math.Min(t, 1) * Bone(model, shaft, along, segment).Length();
            for (var k = 0; k < segment; k++)
                before += Bone(model, shaft, along, k).Length();
            if (before < Tiny)
            {
                Rotate(skeleton, local, model, shaft[0], turn);
                continue;
            }
            for (var k = 0; k <= segment; k++)
            {
                var length = Bone(model, shaft, along, k).Length();
                var on = k < segment ? length : Math.Min(t, 1) * length;
                if (on > 0)
                    Rotate(skeleton, local, model, shaft[k], MotionEvaluator.Pow(turn, on / before));
            }
        }
        if (ease >= 1)
            return;
        for (var i = 0; i < count; i++)
            local[shaft[i]] = local[shaft[i]] with { Rotation = MotionEvaluator.Slerp(was[i], local[shaft[i]].Rotation, ease) };
        PinSolver.Refresh(skeleton, local, model, shaft[0]);
    }

    /// <summary>
    /// Past the opening the shaft bends along the canal: from the shaft's point as far from its top joint as the opening is
    /// (<see cref="Crossing"/>, the point the curl brought onto it), each bone whose joint lies past it turns, top first, so its direction
    /// is its aimed one turned toward <paramref name="canal"/> by how far past its joint is (all of it from <see cref="BendLength"/> on),
    /// times how far the shaft goes in along the canal there. Only while that point is within 5 cm of the opening, eased from 2 cm. The
    /// bones up to that point stay, so the shaft still passes through the opening. Each such bone's share of <paramref name="collapse"/> is
    /// how far it shrinks: none until its joint is <see cref="CollapseStart"/> past the point, all of it <see cref="CollapseLength"/>
    /// further on, times the same gate as the bend; the bones up to the point keep 0.
    /// </summary>
    private static void Inside(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> shaft, Vector3 along,
        Vector3 opening, Vector3 canal, Span<float> collapse)
    {
        var count = shaft.Length;
        var point = Crossing(model, shaft, along, opening, out var segment, out var t);
        var miss = Vector3.Distance(point, opening);
        if (!(miss <= FarMiss) || segment + 1 >= count)
            return;
        // Every bone's direction as the curl left it, read before anything turns.
        Span<Vector3> aimed = count <= 64 ? stackalloc Vector3[count] : new Vector3[count];
        for (var k = 0; k < count; k++)
            aimed[k] = Bone(model, shaft, along, k);
        var close = 1 - AnimationPoseRules.SmoothStep(Math.Clamp((miss - CloseMiss) / (FarMiss - CloseMiss), 0, 1));
        var goingIn = AnimationPoseRules.SmoothStep(Math.Clamp((Vector3.Dot(Tangent(aimed, segment, t), canal) - NoneIn) / (FullIn - NoneIn), 0, 1));
        var share = close * goingIn;
        if (!(share > 0))
            return;
        // How far along the shaft each later joint is from the point, from the lengths: turning a bone moves the joints below it.
        var past = (1 - t) * aimed[segment].Length();
        for (var k = segment + 1; k < count; k++)
        {
            if (k > segment + 1)
                past += aimed[k - 1].Length();
            collapse[k] = share * AnimationPoseRules.SmoothStep(Math.Clamp((past - CollapseStart) / CollapseLength, 0, 1));
            var bend = share * AnimationPoseRules.SmoothStep(Math.Clamp(past / BendLength, 0, 1));
            var from = aimed[k];
            if (!(bend > 0) || from.Length() < Tiny)
                continue;
            var target = Vector3.Transform(from, MotionEvaluator.Pow(PinSolver.Between(from, canal), bend));
            var now = Bone(model, shaft, along, k);
            if (now.Length() >= Tiny)
                Rotate(skeleton, local, model, shaft[k], PinSolver.Between(now, target));
        }
    }

    /// <summary>
    /// The shaft's direction at <paramref name="t"/> along bone <paramref name="k"/>, eased across its joints: at each joint the mean of
    /// the two bones' directions, so it never jumps as the point passes one.
    /// </summary>
    private static Vector3 Tangent(ReadOnlySpan<Vector3> bones, int k, float t)
    {
        var here = Unit(bones[k]);
        var start = k > 0 ? Unit(Unit(bones[k - 1]) + here) : here;
        var end = k + 1 < bones.Length ? Unit(here + Unit(bones[k + 1])) : here;
        return Unit(Vector3.Lerp(start, end, Math.Clamp(t, 0, 1)));
    }

    /// <summary>
    /// How far along the canal the shaft reaches past the opening, 0 while it isn't in it: the most, over every entry, of how far any
    /// point from the entry up to where the shaft comes back out (the tip for the last) lies along <paramref name="inward"/>. An entry is a stretch of <paramref name="points"/> that crosses the
    /// opening's plane going in, counted in full within <see cref="OpeningRadius"/> of the opening and eased to none over
    /// <see cref="RadiusEase"/>; a first point at or past the plane is one too (full insertion), eased by its distance from the canal's
    /// axis. Taking the most, not the first entry that counts, keeps the depth from jumping as one entry eases out and another takes over.
    /// </summary>
    public static float Depth(ReadOnlySpan<Vector3> points, Vector3 opening, Vector3 inward)
    {
        if (!Finite(opening) || !Finite(inward) || inward.Length() < Tiny || points.IsEmpty)
            return 0;
        inward = Vector3.Normalize(inward);
        var depth = 0f;
        var top = Vector3.Dot(points[0] - opening, inward);
        if (top >= 0)
        {
            var offset = points[0] - opening;
            depth = Deepest(points, 0, opening, inward) * Within((offset - top * inward).Length());
        }
        for (var i = 0; i + 1 < points.Length; i++)
        {
            var from = Vector3.Dot(points[i] - opening, inward);
            var to = Vector3.Dot(points[i + 1] - opening, inward);
            if (!(from < 0 && to >= 0))
                continue;
            var crossing = Vector3.Lerp(points[i], points[i + 1], -from / (to - from));
            depth = Math.Max(depth, Deepest(points, i + 1, opening, inward) * Within(Vector3.Distance(crossing, opening)));
        }
        return depth;
    }

    /// <summary>How much a crossing <paramref name="distance"/> from the opening counts: all of it within <see cref="OpeningRadius"/>, easing to none over <see cref="RadiusEase"/>.</summary>
    private static float Within(float distance) =>
        1 - AnimationPoseRules.SmoothStep(Math.Clamp((distance - OpeningRadius) / RadiusEase, 0, 1));

    /// <summary>
    /// The most any of <paramref name="points"/> from <paramref name="from"/> on lies along <paramref name="inward"/> past the opening,
    /// up to the first back outside its plane: a later stretch in belongs to another entry. Never below 0.
    /// </summary>
    private static float Deepest(ReadOnlySpan<Vector3> points, int from, Vector3 opening, Vector3 inward)
    {
        var deepest = 0f;
        for (var j = from; j < points.Length; j++)
        {
            var depth = Vector3.Dot(points[j] - opening, inward);
            if (depth < 0)
                break;
            if (depth > deepest)
                deepest = depth;
        }
        return deepest;
    }

    /// <summary>
    /// The body's left in model space as the pose has it: the rest pose's +X or -X (the side j_asi_a_l is on at rest, +X without one),
    /// turned as the hips are turned from rest.
    /// </summary>
    public static Vector3 Left(SkeletonDescription skeleton, Dictionary<string, int> index, MotionTransform[] model)
    {
        var rest = MotionEvaluator.ModelSpace(skeleton, skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray());
        var hips = index.TryGetValue(PinChains.Hips, out var found) ? found : -1;
        var left = Vector3.UnitX;
        if (index.TryGetValue("j_asi_a_l", out var thigh) && rest[thigh].Position.X < (hips >= 0 ? rest[hips].Position.X : 0))
            left = -Vector3.UnitX;
        if (hips < 0)
            return left;
        return Vector3.Transform(left, Quaternion.Normalize(model[hips].Rotation) * Quaternion.Inverse(Quaternion.Normalize(rest[hips].Rotation)));
    }

    /// <summary>
    /// Receiving on one pose: moves the two side bones apart by <paramref name="spread"/> * min(1, depth / <see cref="OpenDepth"/>) *
    /// <paramref name="weight"/> each, the depth <see cref="Depth"/> of <paramref name="shaftPoints"/> in <paramref name="opening"/> (in
    /// <paramref name="aimed"/> when given: the opening as the partner's shaft aimed at it), each away from the canal's axis in the plane
    /// across it, as this pose has them. A side bone within 1 mm of the axis goes along <paramref name="left"/> (the left bone) or against
    /// it, taken across the canal. The opening bone goes by <see cref="PullShare"/> times that move, so the skin between the sides gives
    /// way: along <paramref name="back"/> when given (model space, any length: a front opening's <see cref="Backward"/>), else, or
    /// when that has no length, in along the canal. A side bone ends where its own move takes it whether or not it hangs under the
    /// opening. Every other bone stays.
    /// </summary>
    public static void Receive(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int opening, int sideLeft, int sideRight, Vector3 left,
        ReadOnlySpan<Vector3> shaftPoints, float spread, float weight, MotionTransform? aimed = null, Vector3? back = null) =>
        Part(skeleton, local, model, opening, sideLeft, sideRight, left, Open(shaftPoints, model[opening], aimed), spread, weight, back);

    /// <summary>
    /// How far open the shaft holds <paramref name="opening"/> (model space; <paramref name="aimed"/> instead when given), 0 to 1:
    /// min(1, <see cref="Depth"/> / <see cref="OpenDepth"/>). 0 for an opening that isn't finite.
    /// </summary>
    public static float Open(ReadOnlySpan<Vector3> shaftPoints, MotionTransform opening, MotionTransform? aimed = null)
    {
        var (at, canal) = aimed is { } into ? (into.Position, Inward(into)) : (opening.Position, Inward(opening));
        if (!Finite(at) || !Finite(canal))
            return 0;
        var open = Math.Min(1, Depth(shaftPoints, at, canal) / OpenDepth);
        return open > 0 && float.IsFinite(open) ? open : 0;
    }

    /// <summary>
    /// <see cref="Receive"/> with the opening held <paramref name="open"/> (0 to 1, as <see cref="Open"/> gives it) instead of read
    /// from the shaft: the side bones move <paramref name="spread"/> * <paramref name="open"/> * <paramref name="weight"/> each.
    /// </summary>
    public static void Part(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int opening, int sideLeft, int sideRight, Vector3 left,
        float open, float spread, float weight, Vector3? back = null)
    {
        var at = model[opening].Position;
        var canal = Inward(model[opening]);
        if (!Finite(at) || !Finite(canal) || !Finite(left))
            return;
        var amount = spread * Math.Clamp(open, 0, 1) * Math.Min(weight, 1);
        if (!(amount > 0) || !float.IsFinite(amount))
            return;
        var aside = left - Vector3.Dot(left, canal) * canal;
        // Where each side ends is read before any bone moves: the opening may carry them.
        var leftTo = sideLeft < 0 ? Vector3.Zero : model[sideLeft].Position + Away(model[sideLeft].Position - at, canal, aside) * amount;
        var rightTo = sideRight < 0 ? Vector3.Zero : model[sideRight].Position + Away(model[sideRight].Position - at, canal, -aside) * amount;
        var way = back is { } toward && Finite(toward) && toward.Length() >= Tiny ? Vector3.Normalize(toward) : canal;
        Move(skeleton, local, model, opening, way * (amount * PullShare));
        if (sideLeft >= 0)
            Move(skeleton, local, model, sideLeft, leftTo - model[sideLeft].Position);
        if (sideRight >= 0)
            Move(skeleton, local, model, sideRight, rightTo - model[sideRight].Position);
    }

    /// <summary>The way from the canal's axis across it to <paramref name="offset"/>; <paramref name="onAxis"/> for a bone on the axis. Unit, or zero.</summary>
    private static Vector3 Away(Vector3 offset, Vector3 canal, Vector3 onAxis)
    {
        var across = offset - Vector3.Dot(offset, canal) * canal;
        if (across.Length() >= OnAxis)
            return Vector3.Normalize(across);
        return Unit(onAxis);
    }

    /// <summary>Moves <paramref name="bone"/> by <paramref name="move"/> (model space) under its parent as it stands, and refreshes what hangs below.</summary>
    private static void Move(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Vector3 move)
    {
        if (bone < 0 || move == Vector3.Zero)
            return;
        var parent = skeleton.Bones[bone].Parent;
        var parentRotation = parent >= 0 ? Quaternion.Normalize(model[parent].Rotation) : Quaternion.Identity;
        local[bone] = local[bone] with { Position = local[bone].Position + Vector3.Transform(move, Quaternion.Inverse(parentRotation)) };
        PinSolver.Refresh(skeleton, local, model, bone);
    }

    /// <summary>
    /// The shaft's point as far from its top joint as <paramref name="spot"/> is, with the bone it lies on and how far along that bone (0
    /// at its joint, 1 at the next): walking down the shaft, the first crossing of the sphere of that radius about the top joint, each
    /// bone's stretch from its joint to the next one's, the last's from its joint on along <paramref name="along"/> (its own space) without
    /// end. Bones of no length are passed over; the last joint when no bone crosses it.
    /// </summary>
    private static Vector3 Crossing(MotionTransform[] model, ReadOnlySpan<int> shaft, Vector3 along, Vector3 spot, out int segment, out float at)
    {
        var top = model[shaft[0]].Position;
        var radius = Vector3.Distance(spot, top);
        for (var k = 0; k < shaft.Length; k++)
        {
            var from = model[shaft[k]].Position;
            var line = Bone(model, shaft, along, k);
            // |from + line t - top| = radius: the larger root of a t² + b t + c = 0.
            var offset = from - top;
            float a = line.LengthSquared(), b = 2 * Vector3.Dot(offset, line), c = offset.LengthSquared() - radius * radius;
            if (a < Tiny * Tiny)
                continue;
            var discriminant = b * b - 4 * a * c;
            if (discriminant < 0)
                continue;
            var t = (-b + MathF.Sqrt(discriminant)) / (2 * a);
            if (t >= 0 && (k + 1 == shaft.Length || t <= 1))
            {
                segment = k;
                at = t;
                return from + line * t;
            }
        }
        segment = shaft.Length - 1;
        at = 0;
        return model[shaft[^1]].Position;
    }

    /// <summary>Shaft bone <paramref name="k"/> in model space, from its joint to the next one's; the last's its own length <paramref name="along"/>.</summary>
    private static Vector3 Bone(MotionTransform[] model, ReadOnlySpan<int> shaft, Vector3 along, int k) =>
        k + 1 < shaft.Length
            ? model[shaft[k + 1]].Position - model[shaft[k]].Position
            : Vector3.Transform(along, Quaternion.Normalize(model[shaft[k]].Rotation));

    /// <summary>
    /// <paramref name="bone"/>'s length in its own space: toward its first child off its joint, else on from its parent's joint, taken
    /// into its own space by its rest turn so the tip turns with the bone; zero without either.
    /// </summary>
    private static Vector3 Along(SkeletonDescription skeleton, MotionTransform[] local, int bone)
    {
        for (var b = bone + 1; b < skeleton.Bones.Length; b++)
            if (skeleton.Bones[b].Parent == bone && local[b].Position.Length() >= Tiny)
                return local[b].Position;
        var on = Vector3.Transform(local[bone].Position, Quaternion.Inverse(Quaternion.Normalize(skeleton.Bones[bone].Reference.Rotation)));
        return on.Length() >= Tiny && Finite(on) ? on : Vector3.Zero;
    }

    /// <summary>Applies a model-space <paramref name="turn"/> to <paramref name="bone"/> about its joint.</summary>
    private static void Rotate(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Quaternion turn) =>
        PinSolver.HoldTurn(skeleton, local, model, bone, Quaternion.Normalize(turn * Quaternion.Normalize(model[bone].Rotation)));

    private static Vector3 Unit(Vector3 value) => value.Length() < Tiny ? Vector3.Zero : Vector3.Normalize(value);

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool Finite(Quaternion value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);
}
