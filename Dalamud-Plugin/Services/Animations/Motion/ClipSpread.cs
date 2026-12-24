using System.Numerics;
using InstantEdit.Services.Physics;
using Ape.Posing;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// Points spread evenly over a measured body's drawn triangles, for a Fix clipping layer's surface (<see cref="ClipCapture"/>): a large
/// triangle gets as many as small ones over the same area, and only what can be seen counts, not the skin under clothing or the inner
/// side of cloth and plate, whose normals would disagree with the outer layer's.
/// </summary>
internal static class ClipSpread
{
    /// <summary>One point per cell this wide on the body, and on a palm or an arm, in metres.</summary>
    public const float BodyCell = .025f, ArmCell = .015f;

    /// <summary>
    /// The least share of the directions a point faces that must be free of its own limb's other triangles for <see cref="Free"/>
    /// metres. Measured on dressed and bare bodies: with .25, a third of the palms resting in plate armour stay in it; with .7, one in a hundred.
    /// </summary>
    public const float Open = .7f;

    /// <summary>How far a free direction has to be free, in metres.</summary>
    public const float Free = .4f;

    // Directions tried round a point, and the least one may lean along the triangle's normal to count as ahead.
    private const int Rays = 48;
    private const float Ahead = .1f;

    // Samples along a triangle's edge lie this share of an arm's cell apart, at most Steps of them.
    private const float Spacing = .6f;
    private const int Steps = 80;

    /// <summary>A point of the spread: up to four bones (indices into <see cref="PhysicsBody.Bones"/>, -1 for none), heaviest first, and their weights.</summary>
    internal readonly record struct Point(Vector3 Position, Vector3 Normal, ClipPart Part, int[] Bones, float[] Weights);

    /// <summary>
    /// Whether <see cref="Over"/> gives a part's points: the body's and the palms', and with <paramref name="arms"/> all. A forearm that is
    /// asked against the body keeps the mesh's own, which measured fewer needless swings.
    /// </summary>
    public static bool Covers(ClipPart part, bool arms) => arms || part is ClipPart.Body or ClipPart.PalmL or ClipPart.PalmR;

    /// <summary>
    /// The spread over <paramref name="body"/>'s triangles, one point per cell and part: each on the part of its heaviest bone
    /// (<paramref name="parts"/>, by bone), none on a bone <paramref name="left"/> out, the arms' too with <paramref name="arms"/>
    /// (<see cref="Covers"/>). Influences on a bone the pose lacks are dropped.
    /// </summary>
    public static List<Point> Over(PhysicsBody body, ClipPart?[] parts, bool[] left, bool arms)
    {
        var (at, normals, triangles) = (body.Points, body.Normals, body.Triangles);
        var posed = body.Bones.Select(body.Pose.ContainsKey).ToArray();
        // What hides a point: the trunk's its own triangles, an arm's its own with its fingers, as an arm hangs elsewhere in a clip.
        // What is left out hides nothing.
        var limbs = body.Bones.Select((name, bone) => left[bone] ? -1 : parts[bone] switch
        {
            ClipPart.Body => 0,
            ClipPart.PalmL or ClipPart.ForearmL or ClipPart.UpperL => 1,
            null when name.EndsWith("_l", StringComparison.Ordinal) => 1,
            _ => 2,
        }).ToArray();
        var hides = Enumerable.Range(0, 3).Select(limb => Surface(body, limbs, limb)).ToArray();
        var rays = Directions();
        var taken = new HashSet<(ClipPart, int, int, int)>();
        // Cells a triangle facing about the same way was hidden in: asked once.
        var hidden = new HashSet<(ClipPart, int, int, int, int)>();
        var points = new List<Point>();
        var blend = new List<(int Bone, float Weight)>();
        for (var t = 0; t + 2 < triangles.Length; t += 3)
        {
            var (a, b, c) = (triangles[t], triangles[t + 1], triangles[t + 2]);
            var face = Vector3.Cross(at[b] - at[a], at[c] - at[a]);
            if (!(face.LengthSquared() > 1e-20f))
                continue;
            face = Vector3.Normalize(face);
            var facing = (face.X > 0 ? 1 : 0) + (face.Y > 0 ? 2 : 0) + (face.Z > 0 ? 4 : 0);
            var edge = MathF.Max(Vector3.Distance(at[a], at[b]), MathF.Max(Vector3.Distance(at[a], at[c]), Vector3.Distance(at[b], at[c])));
            var steps = Math.Clamp((int)MathF.Ceiling(edge / (ArmCell * Spacing)), 1, Steps);
            for (var i = 0; i <= steps; i++)
                for (var j = 0; j <= steps - i; j++)
                {
                    var (x, y) = ((float)i / steps, (float)j / steps);
                    var z = 1 - x - y;
                    Blend(body, blend, (a, x), (b, y), (c, z));
                    if (blend.Count == 0 || left[blend[0].Bone] || parts[blend[0].Bone] is not { } part || !Covers(part, arms))
                        continue;
                    var point = at[a] * x + at[b] * y + at[c] * z;
                    var size = part == ClipPart.Body ? BodyCell : ArmCell;
                    var (cx, cy, cz) = ((int)MathF.Floor(point.X / size), (int)MathF.Floor(point.Y / size), (int)MathF.Floor(point.Z / size));
                    var (cell, asked) = ((part, cx, cy, cz), (part, cx, cy, cz, facing));
                    if (taken.Contains(cell) || hidden.Contains(asked))
                        continue;
                    if (!Seen(hides[limbs[blend[0].Bone]], rays, point + face * .001f, face))
                    {
                        hidden.Add(asked);
                        continue;
                    }
                    var on = blend.Where(slot => posed[slot.Bone]).Take(PhysicsBody.Influences).ToArray();
                    if (on.Length == 0)
                        continue;
                    taken.Add(cell);
                    var normal = normals[a] * x + normals[b] * y + normals[c] * z;
                    var bones = new int[PhysicsBody.Influences];
                    var weights = new float[PhysicsBody.Influences];
                    Array.Fill(bones, -1);
                    for (var k = 0; k < on.Length; k++)
                        (bones[k], weights[k]) = on[k];
                    points.Add(new Point(point, normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : face, part, bones, weights));
                }
        }
        return points;
    }

    /// <summary>The corners' bones by their shares of the point, heaviest first.</summary>
    private static void Blend(PhysicsBody body, List<(int Bone, float Weight)> into, params ReadOnlySpan<(int Point, float Share)> corners)
    {
        into.Clear();
        foreach (var (point, share) in corners)
        {
            if (share <= 0)
                continue;
            for (var k = point * PhysicsBody.Influences; k < (point + 1) * PhysicsBody.Influences; k++)
            {
                var (bone, weight) = (body.PointBones[k], body.PointWeights[k] * share);
                if (bone < 0 || weight <= 0)
                    continue;
                var known = into.FindIndex(slot => slot.Bone == bone);
                if (known < 0)
                    into.Add((bone, weight));
                else
                    into[known] = (bone, into[known].Weight + weight);
            }
        }
        into.Sort((one, two) => one.Weight != two.Weight ? two.Weight.CompareTo(one.Weight) : one.Bone.CompareTo(two.Bone));
    }

    /// <summary>
    /// Whether enough of the directions a point faces get away from <paramref name="over"/>: one where they don't lies under another
    /// layer or faces in.
    /// </summary>
    private static bool Seen(BodySurface over, Vector3[] rays, Vector3 from, Vector3 face)
    {
        var (free, all) = (0, 0);
        foreach (var ray in rays)
        {
            if (Vector3.Dot(ray, face) < Ahead)
                continue;
            all++;
            if (over.Raycast(from, ray, Free) == null)
                free++;
        }
        return free >= Open * all;
    }

    /// <summary>The triangles whose corners all lie on <paramref name="limb"/>, to cast rays at.</summary>
    private static BodySurface Surface(PhysicsBody body, int[] limbs, int limb)
    {
        bool On(int point) => body.Owner(point) is var bone && bone >= 0 && limbs[bone] == limb;
        var triangles = new List<int>();
        for (var t = 0; t + 2 < body.Triangles.Length; t += 3)
            if (On(body.Triangles[t]) && On(body.Triangles[t + 1]) && On(body.Triangles[t + 2]))
                triangles.AddRange(body.Triangles.AsSpan(t, 3));
        var count = triangles.Count / 3;
        return new BodySurface(body.Points, body.Normals, [.. triangles], new int[count], new bool[count], new int[body.Points.Length], [""], [0]);
    }

    /// <summary>Directions spread evenly over a ball, the same every time.</summary>
    private static Vector3[] Directions()
    {
        var golden = MathF.PI * (3 - MathF.Sqrt(5));
        var rays = new Vector3[Rays];
        for (var i = 0; i < Rays; i++)
        {
            var y = 1 - (2 * i + 1f) / Rays;
            var ring = MathF.Sqrt(1 - y * y);
            rays[i] = new Vector3(ring * MathF.Cos(golden * i), y, ring * MathF.Sin(golden * i));
        }
        return rays;
    }
}
