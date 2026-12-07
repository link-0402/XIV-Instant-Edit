using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// Fix clipping's arm solve on the shaped skeleton: the wrist brought to an aim keeping the pose's own elbow plane and the hand's
/// turn (<see cref="NaturalJoints.HoldLimb"/>, not <see cref="PinSolver.Reach"/>), then an explicit elbow swing about the
/// shoulder-to-wrist line. Pure.
/// </summary>
internal static class ClipArm
{
    /// <summary>An arm's chain from its upper arm to its hand; null when the skeleton lacks a limb there.</summary>
    public static PinChain? Chain(SkeletonDescription skeleton, Dictionary<string, int> index, bool left)
    {
        var (hand, upper) = left ? ("j_te_l", "j_ude_a_l") : ("j_te_r", "j_ude_a_r");
        if (!index.TryGetValue(hand, out var end) || !index.TryGetValue(upper, out var top) || !PinChains.IsBelow(skeleton, end, top))
            return null;
        var chain = PinChains.Chain(skeleton, index, new MotionPin(hand, Top: upper));
        return chain.Shape == PinChainShape.Limb ? chain : null;
    }

    // The least bend the elbow is brought to at full reach, in degrees: a straight arm has no side left to keep.
    private const float Straight = 1;

    // How much further an elbow past straight bends back than the pose has it, in degrees: past that the wrist misses (user ruling 2026-11-18).
    private const float BackBend = 5;

    // An elbow counts as past straight by its own hinge against the anatomical one: not at all square to it, wholly from this dot
    // product against it (about 114° off), so a plane turning past square has no jump (review 2026-11-19). Measured past-straight
    // elbows sit about -0.5.
    private const float Against = .4f;

    // The cap is for a near-straight elbow: whole up to Near degrees of bend, gone from Near + NearFade, so a well bent elbow aside
    // of its hinge bends freely.
    private const float Near = 20, NearFade = 20;

    // An elbow bent just over Straight eases, over Flip degrees of bend, from bending forward on the anatomical hinge (as one within
    // Straight does) to keeping its side, whatever its plane, so the elbow doesn't jump at Straight (reviews 2026-11-19, 2026-11-22).
    private const float Flip = 2;

    /// <summary>
    /// Brings <paramref name="chain"/>'s wrist to <paramref name="wristAim"/> (model space) with the hand keeping its model turn,
    /// then swings the elbow <paramref name="swingDegrees"/> about the shoulder-to-wrist line (right-handed about the line from the
    /// shoulder to the wrist), the wrist and the hand's turn staying. Only the upper arm, the forearm and the hand turn, with no
    /// joint ranges. Whether the wrist ended within <see cref="NaturalJoints.HeldDistance"/> of its aim.
    /// </summary>
    public static bool Solve(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, Vector3 wristAim, float swingDegrees)
    {
        var turn = model[chain.End].Rotation;
        Bend(skeleton, local, model, chain, Vector3.Distance(wristAim, model[chain.Root].Position));
        // With the reach bent in, the hold only aims the upper arm and turns the hand back; None leaves every joint range alone.
        NaturalJoints.HoldLimb(skeleton, local, model, chain, new MotionTransform(wristAim, turn, model[chain.End].Scale), NaturalChecks.None);
        // The upper arm turns about its own joint and the forearm about the elbow it moved to, so the wrist on the line stays.
        if (swingDegrees != 0 && Swing(model[chain.Root].Position, model[chain.Mid].Position, model[chain.End].Position, swingDegrees) is { } swing)
        {
            var forearm = model[chain.Mid].Rotation;
            PinSolver.HoldTurn(skeleton, local, model, chain.Root, swing.Upper * model[chain.Root].Rotation);
            PinSolver.HoldTurn(skeleton, local, model, chain.Mid, swing.Forearm * forearm);
        }
        PinSolver.HoldTurn(skeleton, local, model, chain.End, turn);
        return Vector3.Distance(model[chain.End].Position, wristAim) <= NaturalJoints.HeldDistance;
    }

    /// <summary>
    /// The model turns a swing of <paramref name="degrees"/> about the shoulder-to-wrist line gives the upper arm and the forearm:
    /// each carried to where the swing takes it by the shortest turn, plus the swing's own spin about its length by the square of the
    /// elbow bend's sine (all of it from 90° of bend). A well bent arm turns whole about the line, its elbow staying a hinge; a slight
    /// bend, whose swing is nearly all spin, moves its elbow round without spinning the arm. Null on a line too short to turn about.
    /// </summary>
    public static (Quaternion Upper, Quaternion Forearm)? Swing(Vector3 shoulder, Vector3 elbow, Vector3 wrist, float degrees)
    {
        var line = wrist - shoulder;
        if (line.LengthSquared() < 1e-12f)
            return null;
        var whole = Quaternion.CreateFromAxisAngle(Vector3.Normalize(line), degrees * MathF.PI / 180);
        var (upper, lower) = (elbow - shoulder, wrist - elbow);
        var bend = upper.LengthSquared() > 1e-12f && lower.LengthSquared() > 1e-12f
            ? MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(upper), Vector3.Normalize(lower)), -1, 1))
            : 0;
        var spun = bend >= MathF.PI / 2 ? 1 : MathF.Sin(bend) * MathF.Sin(bend);
        Quaternion Part(Vector3 from)
        {
            var carried = PinSolver.Between(from, Vector3.Transform(from, whole));
            // What the whole turn adds to the shortest one is a spin about the bone's new length.
            return Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(whole * Quaternion.Inverse(carried)), spun) * carried);
        }
        return (Part(upper), Part(lower));
    }

    /// <summary>
    /// Bends the elbow so the wrist lies <paramref name="reach"/> from the shoulder: never past <see cref="PinSolver.MaxBend"/>
    /// (unless the pose already is) nor straighter than <see cref="Straight"/> (unless the pose already is), so at full reach the arm
    /// stops short of straight. The hinge is the pose's own elbow plane (the normal of shoulder, elbow and wrist), the bend kept on its
    /// side, past straight or aside of the anatomical hinge too: a small correction moves the elbow a little, never across the
    /// shoulder-to-wrist line. A near-straight elbow past straight (its own hinge against the anatomical one) bends back at most
    /// <see cref="BackBend"/> further than the pose has it, eased out as its plane turns square to the anatomical hinge and as its
    /// bend grows (<see cref="Against"/>, <see cref="Near"/>). Any elbow within <see cref="Flip"/> of <see cref="Straight"/> eases
    /// toward bending forward as one within Straight does instead. An elbow within <see cref="Straight"/> of straight has no side to keep and bends
    /// forward on the anatomical hinge: the forearm's rest bend axis (-Z, as the game's elbow bends) as the upper arm carries it,
    /// without the forearm's own twist.
    /// </summary>
    private static void Bend(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, float reach)
    {
        var (shoulder, elbow, wrist) = (model[chain.Root].Position, model[chain.Mid].Position, model[chain.End].Position);
        var (upper, lower) = (elbow - shoulder, wrist - elbow);
        var (l1, l2) = (upper.Length(), lower.Length());
        if (l1 < 1e-6f || l2 < 1e-6f || !float.IsFinite(reach))
            return;
        var along = upper / l1;
        var own = Vector3.Cross(upper, lower);
        var parent = skeleton.Bones[chain.Mid].Parent;
        var carried = Quaternion.Normalize((parent >= 0 ? model[parent].Rotation : Quaternion.Identity) * skeleton.Bones[chain.Mid].Reference.Rotation);
        var anatomical = Across(Vector3.Transform(-Vector3.UnitZ, carried), along);
        var opened = MathF.Acos(Math.Clamp(Vector3.Dot(along, lower / l2), -1, 1)) * 180 / MathF.PI;

        // The turn about hinge, in degrees, that brings the wrist to the reach, the bend kept within Straight and the most it may take
        // from the bend now: in the plane square to the hinge, |wrist - shoulder|² = l1² + l2² + 2 l1 |in plane| cos(bend), the bend 0
        // straight. A positive turn bends it further. Null for a forearm along the hinge.
        float? Turn(Vector3 hinge, float back)
        {
            var inPlane = lower - Vector3.Dot(lower, hinge) * hinge;
            var span = inPlane.Length();
            if (span < 1e-6f)
                return null;
            var now = Angle(along, inPlane, hinge);
            var want = MathF.Acos(Math.Clamp((reach * reach - l1 * l1 - l2 * l2) / (2 * l1 * span), -1, 1)) * 180 / MathF.PI;
            var most = Math.Max(PinSolver.MaxBend, now);
            return Math.Clamp(want, now is >= 0 and < Straight ? now : Straight, most + (now + BackBend - most) * back) - now;
        }

        var forearm = model[chain.Mid].Rotation;
        Quaternion About(Vector3 hinge, float degrees) => Quaternion.CreateFromAxisAngle(hinge, degrees * MathF.PI / 180) * forearm;
        Quaternion turned;
        if (opened >= Straight && own.LengthSquared() > 1e-12f)
        {
            var hinge = Vector3.Normalize(own);
            // How much the elbow counts as past straight, and how much of it bends forward on the anatomical hinge instead.
            var (back, ahead) = (0f, 0f);
            if (anatomical is { } forward)
            {
                back = Ease(-Vector3.Dot(hinge, forward) / Against) * (1 - Ease((opened - Near) / NearFade));
                ahead = 1 - Ease((opened - Straight) / Flip);
            }
            if (Turn(hinge, back) is not { } kept)
                return;
            if (ahead > 0 && Turn(anatomical!.Value, 0) is { } bent)
                turned = Quaternion.Slerp(About(hinge, kept), About(anatomical.Value, bent), ahead);
            else if (MathF.Abs(kept) < 1e-4f)
                return;
            else
                turned = About(hinge, kept);
        }
        else if (anatomical is { } bendAxis && Turn(bendAxis, 0) is { } bent && MathF.Abs(bent) >= 1e-4f)
            turned = About(bendAxis, bent);
        else
            return;
        PinSolver.HoldTurn(skeleton, local, model, chain.Mid, Quaternion.Normalize(turned));
    }

    /// <summary>A smoothstep of <paramref name="t"/> clamped to 0..1.</summary>
    private static float Ease(float t) => AnimationPoseRules.SmoothStep(Math.Clamp(t, 0, 1));

    /// <summary><paramref name="axis"/> made square to <paramref name="along"/> (a unit vector) and unit length; null when it lies along it.</summary>
    private static Vector3? Across(Vector3 axis, Vector3 along)
    {
        var square = axis - Vector3.Dot(axis, along) * along;
        return square.LengthSquared() > 1e-12f ? Vector3.Normalize(square) : null;
    }

    /// <summary>The angle in degrees from <paramref name="from"/> to <paramref name="to"/> about <paramref name="axis"/>, right-handed.</summary>
    private static float Angle(Vector3 from, Vector3 to, Vector3 axis) =>
        MathF.Atan2(Vector3.Dot(Vector3.Cross(from, to), axis), Vector3.Dot(from, to)) * 180 / MathF.PI;
}
