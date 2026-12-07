using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>How far a joint turns about one axis, in degrees from its rest turn.</summary>
internal readonly record struct JointRange(float Lo, float Hi)
{
    /// <summary>The range taking in <paramref name="start"/> too, so a joint the motion already has past it is never pushed back.</summary>
    public JointRange Taking(float start) => new(Math.Min(Lo, start), Math.Max(Hi, start));

    public float Clamp(float value) => Math.Clamp(value, Lo, Hi);

    /// <summary>How many degrees <paramref name="value"/> lies outside the range; 0 inside.</summary>
    public float Outside(float value) => value < Lo ? Lo - value : value > Hi ? value - Hi : 0;
}

/// <summary>A joint's ranges: its twist about its own X (along the bone) and its swing on Y and Z, from its rest turn.</summary>
internal readonly record struct JointLimit(JointRange Twist, JointRange SwingY, JointRange SwingZ);

/// <summary>
/// The ranges human joints turn in, measured on vanilla emotes (Knowledge Vault, Arm and Leg Joint Ranges) and widened, per bone
/// by its name without the side. Angles count from the bone's rest local turn (delta = inverse(rest) * local), split into a twist
/// about the bone's X and a swing whose rotation vector's Y and Z parts are the two swing angles. Pure.
/// </summary>
internal static class JointLimits
{
    // The elbow straightens only as far as straight: its rest bend, read off the skeleton.
    private const float RestBend = float.NaN;

    private static JointLimit L(float twistLo, float twistHi, float yLo, float yHi, float zLo, float zHi) =>
        new(new(twistLo, twistHi), new(yLo, yHi), new(zLo, zHi));

    private static readonly Dictionary<string, JointLimit> Table = new(StringComparer.Ordinal)
    {
        ["j_sebo_a"] = L(-100, 125, -35, 90, -30, 90),
        ["j_sebo_b"] = L(-25, 20, -25, 25, -25, 50),
        ["j_sebo_c"] = L(-25, 25, -40, 30, -35, 35),
        ["j_kubi"] = L(-55, 60, -50, 55, -65, 50),
        ["j_kao"] = L(-30, 30, -50, 45, -65, 40),
        ["j_sako"] = L(-20, 30, -45, 45, -30, 60),
        ["j_ude_a"] = L(-95, 145, -80, 85, -115, 80),
        ["j_ude_b"] = L(-45, 70, -55, 40, -155, RestBend),
        ["j_te"] = L(-95, 95, -90, 90, -85, 80),
        ["j_hito_a"] = L(-40, 45, -40, 35, -95, 45),
        ["j_hito_b"] = L(-15, 20, -15, 25, -145, 40),
        ["j_oya_a"] = L(-55, 55, -55, 50, -55, 55),
        ["j_oya_b"] = L(-20, 20, -25, 20, -105, 60),
        ["j_asi_a"] = L(-50, 70, -45, 60, -135, 40),
        ["j_asi_b"] = L(-5, 5, -5, 5, -5, 90),
        ["j_asi_c"] = L(-5, 5, -5, 5, -5, 105),
        ["j_asi_d"] = L(-55, 45, -70, 50, -60, 80),
        ["j_asi_e"] = L(-20, 20, -40, 35, -80, 25),
    };

    /// <summary><paramref name="bone"/>'s limits, or null for a bone that turns freely (the root, the body, the hips, helpers, anything unlisted).</summary>
    public static JointLimit? For(SkeletonDescription skeleton, int bone)
    {
        var name = skeleton.Bones[bone].Name;
        var side = name.EndsWith("_l", StringComparison.Ordinal) || name.EndsWith("_r", StringComparison.Ordinal) ? name[^2..] : "";
        if (!Table.TryGetValue(Base(name[..^side.Length]), out var limit))
            return null;
        if (float.IsNaN(limit.SwingZ.Hi))
            limit = limit with { SwingZ = limit.SwingZ with { Hi = ElbowBend(skeleton, side) } };
        return limit;
    }

    /// <summary>The table's name for a bone without its side: the other fingers take the index finger's ranges.</summary>
    private static string Base(string name) => name switch
    {
        "j_naka_a" or "j_kusu_a" or "j_ko_a" => "j_hito_a",
        "j_naka_b" or "j_kusu_b" or "j_ko_b" => "j_hito_b",
        _ when name.StartsWith("iv_", StringComparison.Ordinal) && name.EndsWith("_c", StringComparison.Ordinal) => "j_hito_b",
        _ => name,
    };

    /// <summary>The rest pose's elbow bend on one side, in degrees: the angle between the upper arm and the forearm; 0 without them.</summary>
    private static float ElbowBend(SkeletonDescription skeleton, string side)
    {
        var index = MotionEvaluator.Index(skeleton);
        if (!index.TryGetValue("j_ude_a" + side, out var upper) || !index.TryGetValue("j_ude_b" + side, out var forearm) ||
            !index.TryGetValue("j_te" + side, out var hand))
            return 0;
        var a = RestPosition(skeleton, upper);
        var b = RestPosition(skeleton, forearm);
        var c = RestPosition(skeleton, hand);
        var (u, l) = (b - a, c - b);
        if (u.Length() < 1e-6f || l.Length() < 1e-6f)
            return 0;
        return MathF.Acos(Math.Clamp(Vector3.Dot(u, l) / (u.Length() * l.Length()), -1, 1)) * 180 / MathF.PI;
    }

    private static Vector3 RestPosition(SkeletonDescription skeleton, int bone)
    {
        var chain = new List<int>();
        for (var b = bone; b >= 0; b = skeleton.Bones[b].Parent)
            chain.Add(b);
        var model = MotionTransform.Identity;
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var local = MotionTransform.From(skeleton.Bones[chain[i]].Reference);
            model = i == chain.Count - 1 ? local : MotionEvaluator.Compose(model, local);
        }
        return model.Position;
    }

    /// <summary>The (twist, swing Y, swing Z) angles in degrees of <paramref name="local"/> from <paramref name="rest"/>, the short way round.</summary>
    public static Vector3 Angles(Quaternion rest, Quaternion local)
    {
        var d = Quaternion.Normalize(Quaternion.Inverse(Quaternion.Normalize(rest)) * Quaternion.Normalize(local));
        if (d.W < 0)
            d = -d;
        var length = MathF.Sqrt(d.X * d.X + d.W * d.W);
        var twist = length < 1e-6f ? Quaternion.Identity : new Quaternion(d.X / length, 0, 0, d.W / length);
        var swing = RotationVector(d * Quaternion.Inverse(twist));
        return new Vector3(2 * MathF.Atan2(twist.X, twist.W), swing.Y, swing.Z) * (180 / MathF.PI);
    }

    /// <summary>The local turn with <paramref name="angles"/> (twist, swing Y, swing Z, degrees) from <paramref name="rest"/>: the inverse of <see cref="Angles"/>.</summary>
    public static Quaternion FromAngles(Quaternion rest, Vector3 angles)
    {
        var radians = angles * (MathF.PI / 180);
        var twist = Quaternion.CreateFromAxisAngle(Vector3.UnitX, radians.X);
        var swingVector = new Vector3(0, radians.Y, radians.Z);
        var angle = swingVector.Length();
        var swing = angle < 1e-9f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(swingVector / angle, angle);
        return Quaternion.Normalize(Quaternion.Normalize(rest) * swing * twist);
    }

    /// <summary><paramref name="angles"/> brought inside <paramref name="limit"/>, each axis's range taking in its <paramref name="start"/> angle.</summary>
    public static Vector3 Clamp(JointLimit limit, Vector3 angles, Vector3 start) => new(
        limit.Twist.Taking(start.X).Clamp(angles.X),
        limit.SwingY.Taking(start.Y).Clamp(angles.Y),
        limit.SwingZ.Taking(start.Z).Clamp(angles.Z));

    /// <summary>How many degrees in all <paramref name="angles"/> lie outside <paramref name="limit"/>, as <see cref="Clamp"/> reads it; 0 inside.</summary>
    public static float Excess(JointLimit limit, Vector3 angles, Vector3 start) =>
        limit.Twist.Taking(start.X).Outside(angles.X) + limit.SwingY.Taking(start.Y).Outside(angles.Y) + limit.SwingZ.Taking(start.Z).Outside(angles.Z);

    /// <summary>A rotation's axis times its angle in radians, the short way round.</summary>
    private static Vector3 RotationVector(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        if (q.W < 0)
            q = -q;
        var axis = new Vector3(q.X, q.Y, q.Z);
        var sin = axis.Length();
        if (sin < 1e-7f)
            return axis * 2;
        return axis / sin * (2 * MathF.Atan2(sin, q.W));
    }
}
