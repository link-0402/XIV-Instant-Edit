using System.Numerics;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary>Which colour row a spot of the index texture shows: the pair under it and the row of that pair it shows most.</summary>
public static class LookMath
{
    /// <summary>
    /// The pair under <paramref name="uv"/> and its mean top-row weight over the index texels within
    /// <paramref name="radius"/> that pick the same pair (texels past the texture's edge don't count).
    /// </summary>
    public static (int Pair, float TopWeight) SampleAt(DecodedTexture index, Vector2 uv, int radius = 4)
    {
        if (index.Width <= 0 || index.Height <= 0)
            return (0, 1f);
        var (cx, cy) = TexelAt(index, uv);
        var pair = Pick(index, cx, cy).Pair;
        double greens = 0;
        var count = 0;
        for (var y = Math.Max(0, cy - radius); y <= Math.Min(index.Height - 1, cy + radius); y++)
            for (var x = Math.Max(0, cx - radius); x <= Math.Min(index.Width - 1, cx + radius); x++)
            {
                var (pick, green) = Pick(index, x, y);
                if (pick != pair)
                    continue;
                greens += green;
                count++;
            }
        return (pair, (float)(greens / count));
    }

    /// <summary>The row of <paramref name="pair"/> that shows most: the top row 2p from a weight of 0.5, else the bottom row 2p + 1.</summary>
    public static int DominantRow(int pair, float topWeight) => topWeight >= 0.5f ? 2 * pair : 2 * pair + 1;

    // Red picks pair round(r / 17); green 255 is all top row. As IndexUsageCalc.Compute reads it.
    private static (int Pair, float Green) Pick(DecodedTexture index, int x, int y)
    {
        var i = (y * index.Width + x) * 4;
        return (Math.Clamp((int)MathF.Round(index.Bgra[i + 2] / 17f), 0, 15), index.Bgra[i + 1] / 255f);
    }

    // The nearest texel to a UV, wrapping UVs outside 0 to 1.
    private static (int X, int Y) TexelAt(DecodedTexture texture, Vector2 uv)
    {
        var u = uv.X - MathF.Floor(uv.X);
        var v = uv.Y - MathF.Floor(uv.Y);
        return (Math.Clamp((int)MathF.Floor(u * texture.Width), 0, texture.Width - 1),
            Math.Clamp((int)MathF.Floor(v * texture.Height), 0, texture.Height - 1));
    }
}
