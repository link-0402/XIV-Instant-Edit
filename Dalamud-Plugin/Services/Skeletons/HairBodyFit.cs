using System.Numerics;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Skeletons;

/// <summary>
/// The body a hair's physics is fitted to: the body bones' rest frames in model space (the hair's
/// <c>j_kao</c> is the body's, so the hair's bones are in the same space), and the chest and butt
/// shapes measured from your character, empty for a race that isn't yours.
/// </summary>
internal sealed record HairBody(IReadOnlyDictionary<string, PhysicsFrame> Rest, IReadOnlyList<PhybEllipsoid> Chest, IReadOnlyList<PhybEllipsoid> Butt,
    PhybCapsule? Yoke = null);

/// <summary>
/// Chest and butt ellipsoids for hair physics, fitted to a measured body's skin: a least-squares sphere in
/// the shape bone's measuring-pose frame without its scale, then stretched by that scale, since physics
/// places shapes before the bust slider and Customize+ scale the bone (tested in game, 2026-11-07). A part that fits none,
/// such as a breast under a shirt of few points or the butt of a body without butt bones, gets the ball
/// <see cref="PhysicsBodyShape"/> finds there.
/// </summary>
internal static class HairBodyFit
{
    /// <summary>A point counts as a part's skin when its bones carry this much of it.</summary>
    public const float SkinWeight = 0.25f;

    /// <summary>
    /// How far the chest shapes reach past the breast's skin on each half-axis: a side lock's mesh is wider than its nodes, so a
    /// shape on the skin lets it in (tested in game, 2026-11-12: 0.5 cm looked best; 1.5 cm pushed the lock too far out).
    /// </summary>
    public const float ChestMargin = 0.005f;

    /// <summary>Fewer skin points fit no shape.</summary>
    public const int MinimumPoints = 50;

    /// <summary>
    /// Whether a race is Lalafell or a child's (the <c>xx04</c> bodies): their chest and butt are never measured.
    /// </summary>
    public static bool NeverMeasured(int race) => race / 100 is 11 or 12 || race % 100 == 4;

    /// <summary>
    /// <paramref name="body"/>'s chest shapes <c>hair_mune_l/r</c> on <c>j_mune_l/r</c> (breast skin on <c>j_mune_X</c>
    /// and <c>iv_c_mune_X</c>, grown by <see cref="ChestMargin"/>) and butt shapes <c>hair_shiri_l/r</c> on <c>j_kosi</c> (skin on its bones named
    /// <c>shiri</c> ending in <c>_X</c>), with <paramref name="skeleton"/>'s rest frames. A part that skin gives no shape takes
    /// <paramref name="shape"/>'s ball. A part without either is noted. None at all for a <paramref name="race"/> that is
    /// <see cref="NeverMeasured"/>.
    /// </summary>
    public static HairBody Measured(int race, PhysicsBody body, PhysicsSkeleton skeleton, PhysicsBodyShape? shape, ICollection<string> notes)
    {
        if (NeverMeasured(race))
        {
            notes.Add("Chest and butt are never measured on Lalafell or children, so hair won't collide with them.");
            return new HairBody(PhysicsBody.RestPose(skeleton), [], []);
        }
        var chest = new List<PhybEllipsoid>();
        var butt = new List<PhybEllipsoid>();
        foreach (var side in new[] { "l", "r" })
        {
            if ((Fit(body, $"hair_mune_{side}", $"j_mune_{side}", [$"j_mune_{side}", $"iv_c_mune_{side}"], ChestMargin) ??
                 Ball(body, $"hair_mune_{side}", $"j_mune_{side}", shape?.Breast(side == "l"), ChestMargin)) is { } breast)
                chest.Add(breast);
            var shiri = body.Bones.Where(bone => bone.Contains("shiri", StringComparison.Ordinal) && bone.EndsWith($"_{side}", StringComparison.Ordinal));
            if ((Fit(body, $"hair_shiri_{side}", "j_kosi", shiri) ?? Ball(body, $"hair_shiri_{side}", "j_kosi", shape?.Cheek(side == "l"))) is { } cheek)
                butt.Add(cheek);
        }
        if (chest.Count == 0)
            notes.Add("No chest found on your character, so side hair won't collide with it.");
        if (butt.Count == 0)
            notes.Add("No butt found on your character, so back hair won't collide with it.");
        return new HairBody(PhysicsBody.RestPose(skeleton), chest, butt);
    }

    /// <summary>The back yoke's radius: Y2's size, which the user chose in game with the mirrored shoulders (2026-11-13, "YM").</summary>
    public const float YokeRadius = 0.048f;

    /// <summary>How far each end of the yoke reaches out from the body's middle, past the shoulder blades.</summary>
    public const float YokeHalfWidth = 0.14f;

    /// <summary>How far the yoke's back reaches behind the back-most skin across the shoulders, as tested.</summary>
    public const float YokeBehind = 0.015f;

    /// <summary>Skin within this height of the shoulders counts as the upper back the yoke is placed behind.</summary>
    public const float YokeBand = 0.02f;

    /// <summary>
    /// The back yoke <c>hair_yoke</c>: a capsule with both ends on <c>j_sebo_c</c> (so it doesn't ride the arms), level across the
    /// shoulders at <c>j_sako_l/r</c>'s rest height and <see cref="YokeHalfWidth"/> to each side, its back <see cref="YokeBehind"/>
    /// behind the back-most skin of <paramref name="body"/> there. It fills the gap behind the spine that back strands slide into
    /// between two shoulder shapes. Null when <paramref name="rest"/> lacks those bones; null with a note when no skin is there.
    /// </summary>
    public static PhybCapsule? Yoke(PhysicsBody body, IReadOnlyDictionary<string, PhysicsFrame> rest, ICollection<string> notes)
    {
        if (!rest.TryGetValue("j_sebo_c", out var back) || !rest.TryGetValue("j_sako_l", out var left) || !rest.TryGetValue("j_sako_r", out var right))
            return null;
        var height = (left.Position.Y + right.Position.Y) / 2;
        var backmost = float.PositiveInfinity;
        foreach (var point in body.Points)
            if (MathF.Abs(point.X) <= YokeHalfWidth && MathF.Abs(point.Y - height) <= YokeBand)
                backmost = MathF.Min(backmost, point.Z);
        if (float.IsPositiveInfinity(backmost))
        {
            notes.Add("No upper back found on your character, so back hair won't collide with it.");
            return null;
        }
        // Game +Z is the front, so the back is the smallest Z.
        var z = backmost + YokeRadius - YokeBehind;
        return new PhybCapsule
        {
            Name = PhybName.From("hair_yoke"),
            StartBone = PhybName.From("j_sebo_c"),
            EndBone = PhybName.From("j_sebo_c"),
            StartOffset = back.ToLocal(new(-YokeHalfWidth, height, z)),
            EndOffset = back.ToLocal(new(YokeHalfWidth, height, z)),
            Radius = YokeRadius,
        };
    }

    /// <summary>
    /// An ellipsoid named <paramref name="name"/> on <paramref name="bone"/> around the skin <paramref name="skin"/> carries:
    /// <c>Radius</c> is the largest half-axis, <c>Offset1..3</c> the half-axes over it, <c>Offset4</c> the centre. Each half-axis
    /// reaches <paramref name="margin"/> past the skin. Null when the body lacks the bone, there are fewer than
    /// <see cref="MinimumPoints"/> skin points, or they fit no sphere.
    /// </summary>
    public static PhybEllipsoid? Fit(PhysicsBody body, string name, string bone, IEnumerable<string> skin, float margin = 0)
    {
        if (!body.Pose.TryGetValue(bone, out var frame))
            return null;
        var bones = skin.Select(body.BoneIndex).Where(index => index >= 0).ToHashSet();
        if (bones.Count == 0)
            return null;
        var points = new List<Vector3>();
        for (var p = 0; p < body.Points.Length; p++)
            if (body.WeightOn(p, bones) >= SkinWeight)
                points.Add(frame.ToLocal(body.Points[p]));
        if (points.Count < MinimumPoints || Sphere(points) is not var (centre, radius))
            return null;
        var half = (float)radius * frame.Scale + new Vector3(margin);
        var largest = MathF.Max(half.X, MathF.Max(half.Y, half.Z));
        if (!(largest > 0) || !float.IsFinite(largest))
            return null;
        return new PhybEllipsoid
        {
            Name = PhybName.From(name),
            Bone = PhybName.From(bone),
            Radius = largest,
            Offset1 = new(half.X / largest, 0, 0),
            Offset2 = new(0, half.Y / largest, 0),
            Offset3 = new(0, 0, half.Z / largest),
            Offset4 = centre * frame.Scale,
        };
    }

    /// <summary>
    /// A ball measured in model space as an ellipsoid on <paramref name="bone"/>, reaching <paramref name="margin"/> further. Null
    /// without the ball or the bone.
    /// </summary>
    private static PhybEllipsoid? Ball(PhysicsBody body, string name, string bone, (Vector3 Centre, float Radius)? ball, float margin = 0)
    {
        if (ball is not var (centre, radius) || !body.Pose.TryGetValue(bone, out var frame))
            return null;
        return new PhybEllipsoid
        {
            Name = PhybName.From(name),
            Bone = PhybName.From(bone),
            Radius = radius + margin,
            Offset1 = Vector3.UnitX,
            Offset2 = Vector3.UnitY,
            Offset3 = Vector3.UnitZ,
            Offset4 = frame.OffsetTo(centre),
        };
    }

    /// <summary>
    /// The least-squares sphere through the points, from x² + y² + z² + Dx + Ey + Fz + G = 0; null when the points
    /// fit none (all in one place or on one plane).
    /// </summary>
    private static (Vector3 Centre, double Radius)? Sphere(List<Vector3> points)
    {
        // The normal equations of [x y z 1] · [D E F G] = -(x² + y² + z²), solved with partial pivoting.
        var a = new double[4, 5];
        foreach (var point in points)
        {
            double[] row = [point.X, point.Y, point.Z, 1];
            var b = -((double)point.X * point.X + (double)point.Y * point.Y + (double)point.Z * point.Z);
            for (var i = 0; i < 4; i++)
            {
                for (var j = 0; j < 4; j++)
                    a[i, j] += row[i] * row[j];
                a[i, 4] += row[i] * b;
            }
        }
        for (var i = 0; i < 4; i++)
        {
            var pivot = i;
            for (var k = i + 1; k < 4; k++)
                if (Math.Abs(a[k, i]) > Math.Abs(a[pivot, i]))
                    pivot = k;
            if (Math.Abs(a[pivot, i]) < 1e-12 * points.Count)
                return null;
            for (var j = 0; j < 5; j++)
                (a[i, j], a[pivot, j]) = (a[pivot, j], a[i, j]);
            for (var k = 0; k < 4; k++)
            {
                if (k == i)
                    continue;
                var factor = a[k, i] / a[i, i];
                for (var j = i; j < 5; j++)
                    a[k, j] -= factor * a[i, j];
            }
        }
        double cx = -a[0, 4] / a[0, 0] / 2, cy = -a[1, 4] / a[1, 1] / 2, cz = -a[2, 4] / a[2, 2] / 2, g = a[3, 4] / a[3, 3];
        var squared = cx * cx + cy * cy + cz * cz - g;
        if (!(squared > 0) || !double.IsFinite(squared))
            return null;
        return (new Vector3((float)cx, (float)cy, (float)cz), Math.Sqrt(squared));
    }
}
