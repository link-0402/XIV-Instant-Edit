using System.Numerics;
using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// The canvas's UV lines: the edges of the triangles the masks use, drawn once into a see-through overlay that fits
/// 2048 on its long edge, so the canvas draws one image instead of every edge each frame. Edges two triangles share,
/// also across a UV seam, are drawn once; UVs wrap like the UV mask's (each triangle moved by its first vertex).
/// </summary>
internal static class UvLines
{
    public const int MaxEdge = 2048;

    private static readonly (byte R, byte G, byte B, byte A) LineColour = (120, 220, 255, 230);

    /// <summary> The distinct edges, in UV space. </summary>
    public static IReadOnlyList<(Vector2 A, Vector2 B)> Edges(IReadOnlyList<(Vector2[] Uvs, int[] Indices)> meshes)
    {
        var seen = new HashSet<(long, long, long, long)>();
        var edges = new List<(Vector2 A, Vector2 B)>();
        foreach (var (uvs, indices) in meshes)
            for (var t = 0; t + 2 < indices.Length; t += 3)
            {
                int i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
                if (i0 < 0 || i1 < 0 || i2 < 0 || i0 >= uvs.Length || i1 >= uvs.Length || i2 >= uvs.Length)
                    continue;
                var shift = new Vector2(MathF.Floor(uvs[i0].X), MathF.Floor(uvs[i0].Y));
                Vector2 a = uvs[i0] - shift, b = uvs[i1] - shift, c = uvs[i2] - shift;
                if (!float.IsFinite(a.X + a.Y + b.X + b.Y + c.X + c.Y))
                    continue;
                Add(a, b);
                Add(b, c);
                Add(c, a);
            }
        return edges;

        void Add(Vector2 a, Vector2 b)
        {
            var (qa, qb) = (Quantise(a), Quantise(b));
            var key = qa.CompareTo(qb) <= 0 ? (qa.X, qa.Y, qb.X, qb.Y) : (qb.X, qb.Y, qa.X, qa.Y);
            if (seen.Add(key))
                edges.Add((a, b));
        }
    }

    /// <summary> The overlay for a texture of the given size; null without triangles. </summary>
    public static RgbaImage? Rasterize(IReadOnlyList<(Vector2[] Uvs, int[] Indices)> meshes, int textureWidth, int textureHeight)
    {
        var edges = Edges(meshes);
        if (edges.Count == 0)
            return null;
        var scale = Math.Min(1.0, (double)MaxEdge / Math.Max(textureWidth, textureHeight));
        var width = Math.Max(1, (int)Math.Round(textureWidth * scale));
        var height = Math.Max(1, (int)Math.Round(textureHeight * scale));
        var overlay = new RgbaImage(width, height);
        foreach (var (a, b) in edges)
            Line(overlay, a.X * width, a.Y * height, b.X * width, b.Y * height);
        return overlay;
    }

    /// <summary> A one-texel line; texels past an edge wrap onto the other side. </summary>
    private static void Line(RgbaImage image, float ax, float ay, float bx, float by)
    {
        var steps = (int)MathF.Ceiling(MathF.Max(MathF.Abs(bx - ax), MathF.Abs(by - ay)));
        // A UV line longer than four textures across is a broken mesh, not something to draw.
        if (steps > 4 * Math.Max(image.Width, image.Height))
            return;
        for (var i = 0; i <= steps; i++)
        {
            var t = steps == 0 ? 0 : (float)i / steps;
            var x = (((int)MathF.Floor(ax + (bx - ax) * t) % image.Width) + image.Width) % image.Width;
            var y = (((int)MathF.Floor(ay + (by - ay) * t) % image.Height) + image.Height) % image.Height;
            var p = (y * image.Width + x) * 4;
            (image.Pixels[p], image.Pixels[p + 1], image.Pixels[p + 2], image.Pixels[p + 3]) = LineColour;
        }
    }

    private static (long X, long Y) Quantise(Vector2 uv) => ((long)MathF.Round(uv.X * 65536), (long)MathF.Round(uv.Y * 65536));
}
