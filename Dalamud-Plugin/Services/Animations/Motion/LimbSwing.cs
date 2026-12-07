using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>Which limb a pin's chain bends: an arm (a hand's) or a leg (a foot's).</summary>
internal enum LimbKind : byte { Arm, Leg }

/// <summary>What a limb solve needs besides its chain. Frame is the bone the limb is measured against (-1: none, no turn).</summary>
internal readonly record struct LimbRest(Vector3 Normal, LimbKind Kind, bool Right, int Frame, Quaternion FrameRest, Quaternion? FixedTurn = null)
{
    public static readonly LimbRest None = new(Vector3.Zero, LimbKind.Arm, false, -1, Quaternion.Identity);

    /// <summary>How the frame bone is turned from rest: FixedTurn when set, identity without a frame.</summary>
    public Quaternion FrameTurn(MotionTransform[] model) =>
        FixedTurn ?? (Frame < 0 ? Quaternion.Identity : Quaternion.Normalize(model[Frame].Rotation * Quaternion.Inverse(FrameRest)));
}

/// <summary>Where a limb's elbow or knee naturally points, measured against the limb's frame bone. Pure.</summary>
internal static class LimbSwing
{
    public const float ArmOutDegrees = 50, FadeShare = .5f, OwnShare = .02f, ArmCutDegrees = 220;
    public const float BackwardCos = -.5f, BackwardEndCos = -.8660254f;   // cos 120, cos 150

    /// <summary>The natural direction of the mid joint off the line along <paramref name="n"/> (model space, unit), square to <paramref name="n"/>.</summary>
    public static Vector3 Natural(Vector3 n, Quaternion frameTurn, LimbKind kind, bool right)
    {
        frameTurn = Quaternion.Normalize(frameTurn);
        // The character's axes as the frame bone carries them: x to the character's left, y up, z forward. A right limb is mirrored onto the left.
        var local = Vector3.Normalize(Vector3.Transform(n, Quaternion.Inverse(frameTurn)));
        if (right)
            local.X = -local.X;
        var (home, reference, outward) = kind == LimbKind.Arm
            ? (Vector3.Normalize(new Vector3(1, 0, 1)), -Vector3.UnitY, ArmOutDegrees)
            : (-Vector3.UnitY, Vector3.UnitZ, 0f);
        // Carried from the home direction by the shortest turn: one bad direction, opposite home.
        var carried = Vector3.Transform(reference, PinSolver.Between(home, local));
        var direction = Vector3.Transform(carried, Quaternion.CreateFromAxisAngle(local, outward * MathF.PI / 180));
        direction -= Vector3.Dot(direction, local) * local;
        if (direction.Length() < 1e-6f)
            direction = Vector3.Cross(local, Vector3.UnitX);
        if (right)
            direction.X = -direction.X;
        return Vector3.Normalize(Vector3.Transform(direction, frameTurn));
    }
}
