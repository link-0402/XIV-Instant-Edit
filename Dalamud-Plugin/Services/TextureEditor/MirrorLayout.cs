using System.Numerics;

namespace InstantEdit.Services.TextureEditor;

/// <summary> How a model's two sides use its texture: the same texels, texels flipped across U 0.5, or not known. </summary>
internal enum MirrorLayoutKind { Unknown, Shared, Flip }

/// <summary>
/// Finds how the meshes that draw a texture lay out their left and right sides. Each vertex at least 5 mm off the centre
/// line is paired with a vertex at its mirror position (-X, Y, Z) within 0.2 mm; a pair is Shared when both have the same
/// UV and Flip when their U adds up to 1, each within 2 texels of 1024, with UVs wrapped into 0 to 1. Bibo-style bodies and
/// split faces flip; vanilla bodies and normal faces share.
/// </summary>
internal static class MirrorLayout
{
    private const float MinSide = 0.005f;
    private const float Reach = 0.0002f;
    private const float UvTolerance = 2f / 1024;
    // Fewer pairs than this says nothing about the layout.
    public const int MinPairs = 16;
    private const double Agreeing = 0.8;

    public static MirrorLayoutKind Detect(IReadOnlyList<(Vector3[] Positions, Vector2[] Uvs, int[] Indices)> meshes)
    {
        var points = new List<(Vector3 Position, Vector2 Uv)>();
        foreach (var (positions, uvs, indices) in meshes)
        {
            var used = new bool[Math.Min(positions.Length, uvs.Length)];
            foreach (var index in indices)
                if (index >= 0 && index < used.Length && !used[index])
                {
                    used[index] = true;
                    if (float.IsFinite(positions[index].X + positions[index].Y + positions[index].Z + uvs[index].X + uvs[index].Y))
                        points.Add((positions[index], uvs[index]));
                }
        }
        var cells = new Dictionary<(int, int, int), List<int>>();
        for (var i = 0; i < points.Count; i++)
        {
            var key = Cell(points[i].Position);
            if (!cells.TryGetValue(key, out var list))
                cells[key] = list = [];
            list.Add(i);
        }
        int pairs = 0, shared = 0, flipped = 0;
        foreach (var (position, uv) in points)
        {
            // Each pair once, from its +X vertex.
            if (position.X < MinSide)
                continue;
            var mirror = position with { X = -position.X };
            var (cx, cy, cz) = Cell(mirror);
            bool found = false, same = false, flip = false;
            for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            for (var dz = -1; dz <= 1; dz++)
            {
                if (!cells.TryGetValue((cx + dx, cy + dy, cz + dz), out var list))
                    continue;
                foreach (var other in list)
                {
                    if (Vector3.DistanceSquared(points[other].Position, mirror) > Reach * Reach)
                        continue;
                    // A UV seam doubles a vertex with other UVs: any of them may match.
                    found = true;
                    var otherUv = points[other].Uv;
                    var vMatches = Near(uv.Y, otherUv.Y);
                    same |= vMatches && Near(uv.X, otherUv.X);
                    flip |= vMatches && Near(uv.X + otherUv.X, 1);
                }
            }
            if (!found)
                continue;
            pairs++;
            if (same) shared++;
            if (flip) flipped++;
        }
        if (pairs < MinPairs)
            return MirrorLayoutKind.Unknown;
        var isShared = shared >= Agreeing * pairs;
        var isFlip = flipped >= Agreeing * pairs;
        return isShared == isFlip ? MirrorLayoutKind.Unknown : isShared ? MirrorLayoutKind.Shared : MirrorLayoutKind.Flip;
    }

    private static (int, int, int) Cell(Vector3 position)
        => ((int)MathF.Floor(position.X / Reach), (int)MathF.Floor(position.Y / Reach), (int)MathF.Floor(position.Z / Reach));

    /// <summary> Whether two UV coordinates are the same once wrapped into 0 to 1. </summary>
    private static bool Near(float a, float b)
    {
        var difference = a - b;
        difference -= MathF.Floor(difference);
        return MathF.Min(difference, 1 - difference) <= UvTolerance;
    }
}
