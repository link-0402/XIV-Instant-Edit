using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// Bends a pin's chain on one pose so its end reaches an aim, and holds the end's turn. Works on a
/// sample's local transforms and their model space side by side: it rewrites chain bones' local
/// rotations and refreshes model space below them, parents before children, as
/// <see cref="MotionEvaluator.ModelSpace"/> composes it. A limb's turns are the smallest rotations between
/// a segment's old and new direction, the upper bone also rolled so the mid joint only bends about its own
/// hinge, so the lower bone keeps its twist; a chain's even curl turns every bone
/// about one axis, which twists a bent chain's bones a little. Bone lengths come from the pose and never
/// change. A limb's knee or elbow points where the limb naturally bends it for the line to the aim (<see cref="LimbSwing.Natural"/>),
/// near the pose's own spot as the motion has it, bends only forward, as far as <see cref="MaxBend"/>, and turns about the line to
/// the aim by a bend angle; other chains have no limits and spread the bend over their bones. Pure.
/// </summary>
internal static class PinSolver
{
    /// <summary>The share of a limb's length over which it eases straight, so it never snaps.</summary>
    public const float SoftZone = 0.02f;
    public const int CcdPasses = 16;
    /// <summary>How close a chain's end has to come to its aim, in metres (0.1 mm).</summary>
    public const float CcdTolerance = 0.0001f;
    /// <summary>Under this bend, in degrees, a limb's own hinge is noise: away from its own spot the solve goes by the rest pose's.</summary>
    public const float SettleDegrees = 5;
    /// <summary>The most a knee or an elbow bends, in degrees from straight.</summary>
    public const float MaxBend = 150;
    // sin(1°): a chain bent about this much curls its own way rather than the top bone's steadying way.
    private const float SteadyBend = 0.0175f;
    private const float Tiny = 1e-6f;
    private const float Rad = MathF.PI / 180;

    /// <summary>
    /// How far from its root a limb <paramref name="reach"/> long puts its end when aimed
    /// <paramref name="d"/> away: unchanged up to the soft zone, then easing toward full reach, never past it.
    /// </summary>
    public static float SoftDistance(float d, float reach) => SoftDistance(d, reach, SoftZone * reach);

    /// <summary><see cref="SoftDistance(float, float)"/> with a soft zone <paramref name="zone"/> long; none never goes past reach.</summary>
    public static float SoftDistance(float d, float reach, float zone)
    {
        if (d <= reach - zone)
            return d;
        if (zone <= Tiny)
            return Math.Min(d, reach);
        return reach - zone + zone * (1 - MathF.Exp(-(d - reach + zone) / zone));
    }

    /// <summary>
    /// What a limb solve needs besides <paramref name="chain"/>: the rest pose's bend normal (in the upper bone's own space; zero when
    /// the rest limb is straight), arm or leg and which side, and the bone the limb is measured against (the chest for an arm, the hips
    /// for a leg, else the bone above the limb) with its rest turn. <see cref="LimbRest.None"/> for a chain that is not a limb.
    /// </summary>
    public static LimbRest Rest(SkeletonDescription skeleton, PinChain chain) => Rest(skeleton, MotionEvaluator.Index(skeleton), chain);

    /// <summary><see cref="Rest(SkeletonDescription, PinChain)"/> with the skeleton's bone index (<see cref="MotionEvaluator.Index"/>) the caller holds.</summary>
    public static LimbRest Rest(SkeletonDescription skeleton, Dictionary<string, int> index, PinChain chain)
    {
        if (chain.Shape != PinChainShape.Limb)
            return LimbRest.None;
        var rest = MotionEvaluator.ModelSpace(skeleton, skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray());
        var a = rest[chain.Root].Position;
        var cross = Vector3.Cross(rest[chain.Mid].Position - a, rest[chain.End].Position - a);
        var scale = Vector3.Distance(rest[chain.Mid].Position, a) * Vector3.Distance(rest[chain.End].Position, rest[chain.Mid].Position);
        var normal = !(cross.Length() > 1e-4f * scale) || scale < Tiny
            ? Vector3.Zero
            : Vector3.Normalize(Vector3.Transform(cross, Quaternion.Inverse(Quaternion.Normalize(rest[chain.Root].Rotation))));
        var name = skeleton.Bones[chain.End].Name;
        var kind = name.StartsWith("j_te_", StringComparison.Ordinal) ? LimbKind.Arm : LimbKind.Leg;
        var frame = index.TryGetValue(kind == LimbKind.Arm ? "j_sebo_c" : PinChains.Hips, out var found)
            ? found
            : skeleton.Bones[chain.Root].Parent;
        return new LimbRest(normal, kind, name.EndsWith("_r", StringComparison.Ordinal), frame,
            frame < 0 ? Quaternion.Identity : Quaternion.Normalize(rest[frame].Rotation));
    }

    /// <summary>
    /// Bends <paramref name="chain"/> so its end comes to <paramref name="aim"/> (model space). A limb first
    /// turns the bones above it, evenly from the top and only as far as it takes to bring the aim within
    /// the limb's reach, then puts its knee or elbow where the limb naturally bends it for the line to the aim, measured against
    /// <paramref name="rest"/>'s frame bone. Near the pose's own spot the motion's own swing off that stays, fading out as the aim
    /// moves half the limb's length away, so an aim at the own spot leaves the limb as it is. The mid joint bends forward of the rest
    /// pose's hinge; a bend more than 120° round from it is turned forward. The limb eases short of an aim beyond its reach or so near
    /// that it would bend past <see cref="MaxBend"/>, then turns whole about the line from its upper bone to the aim by
    /// <paramref name="bend"/> degrees, times <paramref name="weight"/>. The answer depends only on the pose and the aim, so a drag's
    /// frames solved from the pose it began on carry nothing from one to the next. Other chains use damped CCD.
    /// </summary>
    public static void Reach(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, Vector3 aim, LimbRest rest,
        float weight = 1, float bend = 0)
    {
        if (!Finite(aim))
            return;
        switch (chain.Shape)
        {
            case PinChainShape.Limb:
                ReachLimb(skeleton, local, model, chain, aim, rest, weight, float.IsFinite(bend) ? bend : 0);
                break;
            case PinChainShape.Chain:
                ReachChain(skeleton, local, model, chain.Bones.AsSpan(), chain.End, aim);
                break;
        }
    }

    /// <summary><paramref name="bone"/>'s transform in its pin's space: model space, or relative to <paramref name="relativeTo"/>'s model transform when that is a bone.</summary>
    public static MotionTransform PinSpace(MotionTransform[] model, int bone, int relativeTo) =>
        PinSpace(model, bone, relativeTo < 0 ? null : model[relativeTo]);

    /// <summary><paramref name="bone"/>'s transform in its pin's space: model space, or relative to <paramref name="riding"/>, the model transform it rides.</summary>
    public static MotionTransform PinSpace(MotionTransform[] model, int bone, MotionTransform? riding) =>
        riding is { } on ? MotionEvaluator.Relative(on, model[bone]) : model[bone];

    /// <summary><see cref="Pin(SkeletonDescription, MotionTransform[], MotionTransform[], PinChain, MotionPin, MotionTransform?, MotionTransform, float, LimbRest)"/> riding bone <paramref name="relativeTo"/> of the pose, -1 for the character.</summary>
    public static void Pin(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, MotionPin pin, int relativeTo,
        MotionTransform target, float weight, LimbRest rest) =>
        Pin(skeleton, local, model, chain, pin, relativeTo < 0 ? null : model[relativeTo], target, weight, rest);

    /// <summary>
    /// One pin on one pose: aims its bone from where the pose has it toward <paramref name="target"/> (in the
    /// pin's space: relative to <paramref name="riding"/>, a model transform, or the character's when null) by <paramref name="weight"/>,
    /// on the straight path, bends the chain to reach the aim and, when the pin holds its turn, turns the bone to the aim's turn.
    /// Nothing at no weight or with nothing to bend.
    /// </summary>
    public static void Pin(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, MotionPin pin, MotionTransform? riding,
        MotionTransform target, float weight, LimbRest rest)
    {
        if (!(weight > 0) || chain.Shape == PinChainShape.None)
            return;
        weight = Math.Min(weight, 1);
        var spot = riding is { } on ? MotionEvaluator.Compose(on, target) : target;
        var aim = MotionEvaluator.Lerp(model[chain.End], spot, weight);
        Reach(skeleton, local, model, chain, aim.Position, rest, weight, pin.Bend);
        if (pin.HoldTurn)
            HoldTurn(skeleton, local, model, chain.End, aim.Rotation);
    }

    /// <summary>Turns <paramref name="bone"/> so its model rotation is <paramref name="rotation"/> under its parent as it stands, and refreshes what hangs below.</summary>
    public static void HoldTurn(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Quaternion rotation)
    {
        var parent = skeleton.Bones[bone].Parent;
        var parentRotation = parent >= 0 ? Quaternion.Normalize(model[parent].Rotation) : Quaternion.Identity;
        local[bone] = local[bone] with { Rotation = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * Quaternion.Normalize(rotation)) };
        Refresh(skeleton, local, model, bone);
    }

    /// <summary>
    /// <see cref="Reach"/> for a chain whose top bone may slide, as a tongue does: when <paramref name="aim"/> lies farther from the top
    /// bone than the chain reaches (its bones' lengths in the pose), the top bone first moves straight toward it by the difference, then
    /// the chain bends to it. Returns the top bone's move in model space: zero for an aim in reach and for a chain that isn't one.
    /// </summary>
    public static Vector3 ReachSliding(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, Vector3 aim)
    {
        if (chain.Shape != PinChainShape.Chain || !Finite(aim))
            return Vector3.Zero;
        var bones = chain.Bones;
        var top = bones[0];
        var reach = 0f;
        for (var i = 0; i < bones.Length; i++)
            reach += Vector3.Distance(model[bones[i]].Position, model[i + 1 < bones.Length ? bones[i + 1] : chain.End].Position);
        var toAim = aim - model[top].Position;
        var distance = toAim.Length();
        var slide = distance > reach && distance > Tiny ? toAim * (1 - reach / distance) : Vector3.Zero;
        if (slide != Vector3.Zero)
        {
            var parent = skeleton.Bones[top].Parent;
            var moved = model[top] with { Position = model[top].Position + slide };
            local[top] = local[top] with { Position = parent < 0 ? moved.Position : MotionEvaluator.Relative(model[parent], moved).Position };
            Refresh(skeleton, local, model, top);
        }
        ReachChain(skeleton, local, model, bones.AsSpan(), chain.End, aim);
        return slide;
    }

    /// <summary>Recomputes <paramref name="model"/> for <paramref name="from"/> and every bone below it; parents come before children.</summary>
    public static void Refresh(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int from)
    {
        var bones = skeleton.Bones;
        Span<bool> below = bones.Length <= 1024 ? stackalloc bool[bones.Length] : new bool[bones.Length];
        below[from] = true;
        var parent = bones[from].Parent;
        model[from] = parent < 0 ? local[from] : MotionEvaluator.Compose(model[parent], local[from]);
        for (var b = from + 1; b < bones.Length; b++)
        {
            parent = bones[b].Parent;
            if (parent < 0 || !below[parent])
                continue;
            below[b] = true;
            model[b] = MotionEvaluator.Compose(model[parent], local[b]);
        }
    }

    /// <summary>
    /// How far from its upper bone a limb chain reaches its end exactly, before the soft zone eases it
    /// short of full reach: the whole limb's length less the zone. The zone never starts below where the
    /// motion has the limb, so an aim at the motion's own spot leaves it there: a nearly straight standing
    /// leg isn't pulled short, and a fade doesn't pop.
    /// </summary>
    public static float SoftReach(MotionTransform[] model, PinChain chain)
    {
        var reach = Vector3.Distance(model[chain.Mid].Position, model[chain.Root].Position) +
                    Vector3.Distance(model[chain.End].Position, model[chain.Mid].Position);
        var zone = Math.Min(SoftZone * reach, Math.Max(0, reach - Vector3.Distance(model[chain.End].Position, model[chain.Root].Position)));
        return reach - zone;
    }

    /// <summary>
    /// How far from its root a limb puts its end when aimed <paramref name="d"/> away, at the near end: unchanged down to
    /// the soft zone (<paramref name="zone"/> long) above <paramref name="fold"/>, then easing toward it, never nearer.
    /// </summary>
    public static float FoldDistance(float d, float fold, float zone)
    {
        if (d >= fold + zone)
            return d;
        if (zone <= Tiny)
            return Math.Max(d, fold);
        return fold + zone - zone * (1 - MathF.Exp(-(fold + zone - d) / zone));
    }

    /// <summary>How far apart a limb's root and end are when its mid joint bends <see cref="MaxBend"/> degrees.</summary>
    public static float Folded(float l1, float l2)
    {
        var inside = (180 - MaxBend) * MathF.PI / 180;
        return MathF.Sqrt(Math.Max(0, l1 * l1 + l2 * l2 - 2 * l1 * l2 * MathF.Cos(inside)));
    }

    private static void ReachLimb(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, Vector3 aim, LimbRest rest,
        float weight, float bend)
    {
        var l1 = Vector3.Distance(model[chain.Mid].Position, model[chain.Root].Position);
        var l2 = Vector3.Distance(model[chain.End].Position, model[chain.Mid].Position);
        var reach = l1 + l2;
        var soft = SoftReach(model, chain);
        var zone = reach - soft;
        // The pose's limb, read before anything turns: its hinge in the upper bone's own space, how far it bends, and how far the aim is
        // from its own spot.
        var end0 = model[chain.End].Position;
        var upper0 = model[chain.Mid].Position - model[chain.Root].Position;
        var lower0 = end0 - model[chain.Mid].Position;
        var whole0 = end0 - model[chain.Root].Position;
        var root0 = Quaternion.Normalize(model[chain.Root].Rotation);
        var moved = Vector3.Distance(aim, end0);
        var hinge = Vector3.Transform(Vector3.Cross(upper0, lower0), Quaternion.Inverse(root0));
        var ownHinge = hinge.Length() > Tiny ? Vector3.Normalize(hinge) : Vector3.Zero;
        var upperLocal = Vector3.Normalize(Vector3.Transform(upper0, Quaternion.Inverse(root0)));
        var bent = l1 < Tiny || l2 < Tiny ? 0 : MathF.Acos(Math.Clamp(Vector3.Dot(upper0, lower0) / (l1 * l2), -1, 1)) / Rad;
        // The hinge's turn off the rest pose's, about the upper bone; about the root-end line it is the mid joint's turn off where the roll would bend it.
        var hingeTurn = rest.Normal != Vector3.Zero && ownHinge != Vector3.Zero
            ? MathF.Atan2(Vector3.Dot(Vector3.Cross(rest.Normal, ownHinge), upperLocal), Vector3.Dot(rest.Normal, ownHinge)) : 0;
        var n0 = whole0.Length() > Tiny ? Vector3.Normalize(whole0) : Vector3.Zero;
        var own = upper0 - Vector3.Dot(upper0, n0) * n0;
        var rolled = Vector3.Cross(n0, Vector3.Transform(rest.Normal, root0));
        var theta = own.Length() <= Tiny || rolled.Length() <= Tiny ? 0 : MathF.Atan2(Vector3.Dot(Vector3.Cross(rolled, own), n0), Vector3.Dot(rolled, own));
        // How far the pose's own bend is trusted: a forward bend of SettleDegrees or more everywhere, a smaller one at its own spot, a backward one nowhere.
        var forward = rest.Normal == Vector3.Zero || ownHinge == Vector3.Zero ? 1
            : AnimationPoseRules.SmoothStep(Math.Clamp((MathF.Cos(hingeTurn) - LimbSwing.BackwardEndCos) / (LimbSwing.BackwardCos - LimbSwing.BackwardEndCos), 0, 1));
        var bending = AnimationPoseRules.SmoothStep(Math.Clamp(bent / SettleDegrees, 0, 1));
        var ownZone = LimbSwing.OwnShare * reach * bending;
        var atOwn = ownZone > Tiny ? 1 - AnimationPoseRules.SmoothStep(Math.Clamp(moved / ownZone, 0, 1)) : moved <= Tiny ? 1 : 0;
        var trust = forward * Math.Max(bending, atOwn);
        // The motion's own offset from the natural direction for its own line.
        var offset = 0f;
        if (n0 != Vector3.Zero)
        {
            var effective = own.Length() <= Tiny ? rolled : rolled.Length() <= Tiny ? own
                : Vector3.Transform(rolled, Quaternion.CreateFromAxisAngle(n0, trust * theta));
            if (effective.Length() > Tiny)
            {
                var natural0 = LimbSwing.Natural(n0, rest.FrameTurn(model), rest.Kind, rest.Right);
                offset = MathF.Atan2(Vector3.Dot(Vector3.Cross(natural0, effective), n0), Vector3.Dot(natural0, effective));
                // An elbow about opposite natural comes home over the outside, never through the body; a knee the short way.
                var outward = rest.Right ? -1 : 1;
                var cut = (rest.Kind == LimbKind.Arm ? LimbSwing.ArmCutDegrees : 180) * Rad;
                if (outward * offset < cut - 2 * MathF.PI)
                    offset += outward * 2 * MathF.PI;
                else if (outward * offset > cut)
                    offset -= outward * 2 * MathF.PI;
            }
        }
        // Bones above the limb turn only to bring the aim within the limb's reach.
        var above = chain.Bones.AsSpan(0, chain.Bones.Length - 2);
        if (!above.IsEmpty && Vector3.Distance(aim, model[chain.Root].Position) > soft)
        {
            var root = model[chain.Root].Position;
            var spot = aim + Vector3.Normalize(root - aim) * soft;
            Ccd(skeleton, local, model, above, chain.Root, spot, CcdTolerance);
        }

        var a = model[chain.Root].Position;
        var toAim = aim - a;
        var d = toAim.Length();
        if (d < Tiny || reach < Tiny)
            return;
        var direction = toAim / d;
        if (l1 < Tiny || l2 < Tiny)
        {
            // A limb with a segment of no length can't bend; it only points at the aim.
            PointAt(skeleton, local, model, chain.Root, l1 < Tiny ? chain.End : chain.Mid, a, aim);
            return;
        }
        // The knee or elbow never folds past MaxBend, nor further than the motion folds it already, easing into that as into full reach.
        var now = Vector3.Distance(model[chain.End].Position, a);
        var fold = Math.Min(Folded(l1, l2), now);
        var near = FoldDistance(SoftDistance(d, reach, zone), fold, Math.Min(SoftZone * reach, Math.Max(0, now - fold)));
        var target = a + direction * Math.Max(near, Math.Abs(l1 - l2) + Tiny);

        // The mid joint goes the natural way for the line to the aim, turned by as much of the motion's own offset as the aim keeps:
        // all of it at the motion's own spot, none from a share of the limb's length away.
        var reached = Vector3.Distance(target, a);
        var keep = 1 - AnimationPoseRules.SmoothStep(Math.Clamp(moved / (LimbSwing.FadeShare * reach), 0, 1));
        var natural = LimbSwing.Natural(direction, rest.FrameTurn(model), rest.Kind, rest.Right);
        var side = Vector3.Transform(natural, Quaternion.CreateFromAxisAngle(direction, keep * offset));
        var cos = Math.Clamp((l1 * l1 + reached * reached - l2 * l2) / (2 * l1 * reached), -1, 1);
        var knee = a + l1 * (cos * direction + MathF.Sqrt(1 - cos * cos) * side);
        Turn(skeleton, local, model, chain.Root, model[chain.Mid].Position - a, knee - a);
        // The upper bone rolls about itself, the whole way, until its hinge lies along the bend the limb now has. The hinge is the rest
        // pose's, turned about the upper bone toward the pose's own by keep * trust (a turn: a blend of two vectors passes through nothing).
        // The bend is the plane the knee was put in, read from its side and the line rather than from the bones, so a limb out of reach,
        // straight or a hair off it, rolls the same way.
        var plane = Vector3.Cross(side, direction);
        var used = rest.Normal == Vector3.Zero ? ownHinge
            : Vector3.Transform(rest.Normal, Quaternion.CreateFromAxisAngle(upperLocal, hingeTurn * keep * trust));
        if (plane.Length() > Tiny && used.Length() > Tiny)
        {
            var along = Vector3.Normalize(knee - a);
            var from = Vector3.Transform(used, Quaternion.Normalize(model[chain.Root].Rotation));
            from -= Vector3.Dot(from, along) * along;
            if (from.Length() > Tiny)
                Rotate(skeleton, local, model, chain.Root,
                    Quaternion.CreateFromAxisAngle(along, MathF.Atan2(Vector3.Dot(Vector3.Cross(from, plane), along), Vector3.Dot(from, plane))));
        }
        var mid = model[chain.Mid].Position;
        Turn(skeleton, local, model, chain.Mid, model[chain.End].Position - mid, target - mid);
        // The bend angle turns the whole limb about the line to the aim, the end staying on it; the mid joint bends as before.
        var turn = bend * Math.Clamp(weight, 0, 1);
        if (MathF.Abs(turn) > 1e-4f)
            Rotate(skeleton, local, model, chain.Root, Quaternion.CreateFromAxisAngle(direction, turn * Rad));
    }

    /// <summary>
    /// Damped CCD: each pass turns each bone, top first, by a share 1 / (bones left) of the smallest turn
    /// that points <paramref name="end"/> at <paramref name="aim"/> from that bone's joint, so the bend
    /// spreads over the chain. Stops once the end is within <paramref name="tolerance"/>.
    /// </summary>
    private static void Ccd(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> bones, int end, Vector3 aim,
        float tolerance)
    {
        for (var pass = 0; pass < CcdPasses; pass++)
        {
            if (Vector3.Distance(model[end].Position, aim) <= tolerance)
                return;
            for (var i = 0; i < bones.Length; i++)
            {
                var joint = model[bones[i]].Position;
                var from = model[end].Position - joint;
                var to = aim - joint;
                if (from.Length() < Tiny || to.Length() < Tiny)
                    continue;
                var turn = MotionEvaluator.Pow(Between(from, to), 1f / (bones.Length - i));
                Rotate(skeleton, local, model, bones[i], turn);
            }
        }
    }

    /// <summary>
    /// A chain other than a limb: damped CCD spreads the turn toward the aim over the chain. CCD can't pull
    /// a nearly straight chain in, or straighten one out, to an aim nearer or farther than its end: from
    /// each joint the end and the aim then lie on almost one line. What is left is mostly that distance,
    /// so the chain then curls (or uncurls) evenly until its top joint is as far from its end as from the
    /// aim, and its top bone points it at the aim, which with the right distance lands the end on it.
    /// </summary>
    private static void ReachChain(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> bones, int end, Vector3 aim)
    {
        var count = bones.Length;
        // The axis the chain curls about, read from the motion before CCD turns anything, in the top bone's own space.
        var curl = count < 2 ? Vector3.Zero : Vector3.Transform(CurlAxis(skeleton, model, bones, end), Quaternion.Inverse(Quaternion.Normalize(model[bones[0]].Rotation)));
        Ccd(skeleton, local, model, bones, end, aim, CcdTolerance);
        if (Vector3.Distance(model[end].Position, aim) <= CcdTolerance)
            return;
        if (curl != Vector3.Zero)
            Curl(skeleton, local, model, bones, end, aim, Vector3.Transform(curl, Quaternion.Normalize(model[bones[0]].Rotation)));
        var top = model[bones[0]].Position;
        Turn(skeleton, local, model, bones[0], model[end].Position - top, aim - top);
    }

    /// <summary>
    /// The axis a chain curls about (model space): the way the motion bends it, summed over its joints,
    /// steadied by a fixed axis of the top bone (its own axis most across the chain) that decides when the
    /// chain is about straight, so the curl keeps one side from sample to sample.
    /// </summary>
    private static Vector3 CurlAxis(SkeletonDescription skeleton, MotionTransform[] model, ReadOnlySpan<int> bones, int end)
    {
        var count = bones.Length;
        var bend = Vector3.Zero;
        var scale = 0f;
        for (var i = 0; i + 1 < count; i++)
        {
            var next = i + 2 < count ? bones[i + 2] : end;
            var segment = model[bones[i + 1]].Position - model[bones[i]].Position;
            var following = model[next].Position - model[bones[i + 1]].Position;
            bend += Vector3.Cross(segment, following);
            scale += segment.Length() * following.Length();
        }
        // The top bone's own axis most across its first segment: fixed for the chain, carried by the bone.
        var along = skeleton.Bones[bones[1]].Reference.Position;
        var steady = Vector3.UnitX;
        foreach (var candidate in (ReadOnlySpan<Vector3>)[Vector3.UnitY, Vector3.UnitZ])
            if (MathF.Abs(Vector3.Dot(candidate, along)) < MathF.Abs(Vector3.Dot(steady, along)))
                steady = candidate;
        steady = Vector3.Transform(steady, Quaternion.Normalize(model[bones[0]].Rotation));
        // A bend of about a degree outweighs the steadying axis.
        return bend + steady * (scale * SteadyBend);
    }

    /// <summary>
    /// Curls the chain evenly, the same turn at every joint about <paramref name="axis"/> (or back, to
    /// straighten it), by the smallest angle that puts the end as far from the top joint as
    /// <paramref name="aim"/> is. Leaves it when no curl gets there.
    /// </summary>
    private static void Curl(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ReadOnlySpan<int> bones, int end, Vector3 aim,
        Vector3 axis)
    {
        var count = bones.Length;
        var top = model[bones[0]].Position;
        var chord = model[end].Position - top;
        var want = Vector3.Distance(aim, top);
        if (MathF.Abs(want - chord.Length()) <= CcdTolerance / 2 || chord.Length() < Tiny)
            return;
        // Only the part of the axis across the chain curls it.
        var along = Vector3.Normalize(chord);
        axis -= Vector3.Dot(axis, along) * along;
        if (axis.Length() < Tiny)
            return;
        axis = Vector3.Normalize(axis);
        Span<Vector3> segments = count < 64 ? stackalloc Vector3[count] : new Vector3[count];
        for (var i = 0; i < count; i++)
            segments[i] = model[i + 1 < count ? bones[i + 1] : end].Position - model[bones[i]].Position;

        // Step out from no curl both ways to the first angle past the wanted distance, then halve between.
        const int steps = 64;
        var most = MathF.PI / count;
        var shorter = want < chord.Length();
        float low = 0, high = float.NaN;
        for (var step = 1; step <= steps && float.IsNaN(high); step++)
            foreach (var sign in (ReadOnlySpan<float>)[1, -1])
            {
                var angle = sign * most * step / steps;
                if (Chord(segments, axis, angle) <= want == shorter)
                {
                    high = angle;
                    low = sign * most * (step - 1) / steps;
                    break;
                }
            }
        if (float.IsNaN(high))
            return;
        for (var i = 0; i < 24; i++)
        {
            var middle = (low + high) / 2;
            if (Chord(segments, axis, middle) <= want == shorter) high = middle;
            else low = middle;
        }
        var turn = Quaternion.CreateFromAxisAngle(axis, (low + high) / 2);
        foreach (var bone in bones)
            Rotate(skeleton, local, model, bone, turn);
    }

    /// <summary>The distance from the top joint to the end once every joint turns <paramref name="angle"/> more about <paramref name="axis"/>.</summary>
    private static float Chord(ReadOnlySpan<Vector3> segments, Vector3 axis, float angle)
    {
        var sum = Vector3.Zero;
        for (var i = 0; i < segments.Length; i++)
            sum += Vector3.Transform(segments[i], Quaternion.CreateFromAxisAngle(axis, angle * (i + 1)));
        return sum.Length();
    }

    /// <summary>Turns <paramref name="bone"/> so the bone <paramref name="toward"/> below it points from <paramref name="joint"/> at <paramref name="aim"/>.</summary>
    private static void PointAt(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, int toward, Vector3 joint, Vector3 aim)
    {
        var from = model[toward].Position - joint;
        if (from.Length() >= Tiny)
            Turn(skeleton, local, model, bone, from, aim - joint);
    }

    /// <summary>Turns <paramref name="bone"/> by the smallest rotation taking <paramref name="from"/> to <paramref name="to"/> (model space).</summary>
    private static void Turn(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Vector3 from, Vector3 to)
    {
        if (from.Length() < Tiny || to.Length() < Tiny)
            return;
        Rotate(skeleton, local, model, bone, Between(from, to));
    }

    /// <summary>Applies a model-space <paramref name="turn"/> to <paramref name="bone"/> about its joint.</summary>
    private static void Rotate(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Quaternion turn)
    {
        HoldTurn(skeleton, local, model, bone, Quaternion.Normalize(turn * Quaternion.Normalize(model[bone].Rotation)));
    }

    /// <summary>The smallest rotation taking direction <paramref name="from"/> to direction <paramref name="to"/>.</summary>
    public static Quaternion Between(Vector3 from, Vector3 to)
    {
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        var dot = Vector3.Dot(from, to);
        if (dot < -1 + 1e-6f)
        {
            // Opposite: any axis at right angles will do.
            var axis = Vector3.Cross(Vector3.UnitX, from);
            if (axis.Length() < 1e-3f)
                axis = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross.X, cross.Y, cross.Z, 1 + dot));
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
