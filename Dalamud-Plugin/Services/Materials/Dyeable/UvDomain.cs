using System.Numerics;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary> The texels a material's meshes draw, grouped into UV islands. </summary>
internal static class UvDomain
{
    /// <summary> Every LOD-0 mesh that uses the material file, with all its submeshes' indices joined. </summary>
    public static IReadOnlyList<(Vector2[] Uvs, int[] Indices)> MeshesFor(ModelMesh model, string materialFileName)
    {
        var result = new List<(Vector2[] Uvs, int[] Indices)>();
        foreach (var part in model.Meshes)
        {
            if (part.MaterialIndex < 0 || part.MaterialIndex >= model.Materials.Count)
                continue;
            var name = Path.GetFileName(model.Materials[part.MaterialIndex].Replace('\\', '/'));
            if (!string.Equals(name, materialFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            var indices = part.Submeshes.SelectMany(s => s.Indices).ToArray();
            result.Add((part.Uvs, indices));
        }
        return result;
    }

    /// <summary> The island id of each texel (row by row), or -1 where no triangle covers it. UVs wrap. </summary>
    public static int[] Build(IReadOnlyList<(Vector2[] Uvs, int[] Indices)> meshes, int width, int height)
    {
        var covered = Covered(meshes, width, height);
        var ids = new int[width * height];
        Array.Fill(ids, -1);
        var next = 0;
        var stack = new Stack<int>();
        for (var start = 0; start < ids.Length; start++)
        {
            if (!covered[start] || ids[start] >= 0)
                continue;
            ids[start] = next;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                int x = p % width, y = p / width;
                Visit(y * width + (x + width - 1) % width);
                Visit(y * width + (x + 1) % width);
                Visit(((y + height - 1) % height) * width + x);
                Visit(((y + 1) % height) * width + x);
            }
            next++;

            void Visit(int q)
            {
                if (!covered[q] || ids[q] >= 0)
                    return;
                ids[q] = ids[start];
                stack.Push(q);
            }
        }
        return ids;
    }

    /// <summary> Whether a triangle covers each texel's centre (row by row). UVs wrap. </summary>
    public static bool[] Covered(IReadOnlyList<(Vector2[] Uvs, int[] Indices)> meshes, int width, int height)
    {
        var covered = new bool[width * height];
        foreach (var (uvs, indices) in meshes)
            for (var t = 0; t + 2 < indices.Length; t += 3)
            {
                int i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
                if (i0 < 0 || i1 < 0 || i2 < 0 || i0 >= uvs.Length || i1 >= uvs.Length || i2 >= uvs.Length)
                    continue;
                Cover(covered, uvs[i0], uvs[i1], uvs[i2], width, height);
            }
        return covered;
    }

    /// <summary> One island (0) where alpha is 128 or more, -1 elsewhere. </summary>
    public static int[] FromAlpha(byte[] bgra, int width, int height)
    {
        var ids = new int[width * height];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = bgra[i * 4 + 3] >= 128 ? 0 : -1;
        return ids;
    }

    // Marks the texels whose centres lie inside the triangle; UVs wrap (the first vertex is shifted into 0 to 1).
    private static void Cover(bool[] covered, Vector2 a, Vector2 b, Vector2 c, int width, int height)
    {
        var shift = new Vector2(MathF.Floor(a.X), MathF.Floor(a.Y));
        double ax = (a.X - shift.X) * width, ay = (a.Y - shift.Y) * height;
        double bx = (b.X - shift.X) * width, by = (b.Y - shift.Y) * height;
        double cx = (c.X - shift.X) * width, cy = (c.Y - shift.Y) * height;
        if (!double.IsFinite(ax + ay + bx + by + cx + cy))
            return;
        var x0 = (int)Math.Ceiling(Math.Min(ax, Math.Min(bx, cx)) - 0.5);
        var x1 = (int)Math.Floor(Math.Max(ax, Math.Max(bx, cx)) - 0.5);
        var y0 = (int)Math.Ceiling(Math.Min(ay, Math.Min(by, cy)) - 0.5);
        var y1 = (int)Math.Floor(Math.Max(ay, Math.Max(by, cy)) - 0.5);
        int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
        var d = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
        if (bw <= 0 || bh <= 0 || Math.Abs(d) <= 1e-12 || bw > 4 * width || bh > 4 * height)
            return;
        const double eps = -1e-6;
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                var l0 = ((by - cy) * (px - cx) + (cx - bx) * (py - cy)) / d;
                var l1 = ((cy - ay) * (px - cx) + (ax - cx) * (py - cy)) / d;
                if (l0 < eps || l1 < eps || 1.0 - l0 - l1 < eps)
                    continue;
                covered[(((y % height) + height) % height) * width + ((x % width) + width) % width] = true;
            }
    }
}
