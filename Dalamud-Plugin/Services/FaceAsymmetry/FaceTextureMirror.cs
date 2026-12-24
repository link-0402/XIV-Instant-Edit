using System.Runtime.InteropServices;
using InstantEdit.Services.NeckSeam;

namespace InstantEdit.Services.FaceAsymmetry;

/// <summary> Doubles a mirrored face texture so each side of the split face has its own half. </summary>
internal static class FaceTextureMirror
{
    /// <summary> Half the cores at most: textures are built while the game draws. </summary>
    private static readonly ParallelOptions Parallelism = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    /// <summary>
    /// A texture <c>2·w·extent</c> wide: its right half (U ≥ 0.5) is the used part of
    /// <paramref name="source"/> (U 0 to <paramref name="extent"/>), its left half the same flipped, the
    /// nearest texel at each pixel centre. For a normal map the flipped half's red is inverted, as
    /// the -X vertices' handedness flips. Source column 0 is skipped (the centre texels repeat column 1): the face's
    /// centre line sits a few texels in from it, so mods often leave junk there that would show as a line in the middle.
    /// </summary>
    public static SeamImage Build(SeamImage source, float extent, bool normal)
    {
        var width = extent switch
        {
            1f => 2 * source.Width,
            0.5f => source.Width,
            _ => throw new ArgumentOutOfRangeException(nameof(extent), extent, "The extent must be 0.5 or 1."),
        };
        var height = source.Height;
        var rgba = new byte[checked(width * height * 4)];
        // The source column of each column, and how many at the left are flipped.
        var from = new int[width];
        var mirrored = 0;
        for (var x = 0; x < width; x++)
        {
            var u = (x + 0.5) / width;
            if (u < 0.5)
                mirrored = x + 1;
            var s = (u < 0.5 ? 0.5 - u : u - 0.5) * 2 * extent;
            from[x] = Math.Clamp((int)Math.Floor(s * source.Width), Math.Min(1, source.Width - 1), source.Width - 1);
        }
        Parallel.For(0, height, Parallelism, y =>
        {
            var texels = MemoryMarshal.Cast<byte, uint>(source.Rgba.AsSpan(y * source.Width * 4, source.Width * 4));
            var row = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan(y * width * 4, width * 4));
            for (var x = 0; x < row.Length; x++)
                row[x] = texels[from[x]];
            if (normal)
                foreach (ref var texel in row[..mirrored])
                    texel ^= 0xFF;   // 255 - red, the texel's lowest byte
        });
        return new SeamImage(width, height, rgba);
    }
}
