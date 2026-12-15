using InstantEdit.Services.NeckSeam;

namespace InstantEdit.Services.FaceAsymmetry;

/// <summary> Doubles a mirrored face texture so each side of the split face has its own half. </summary>
internal static class FaceTextureMirror
{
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
        for (var x = 0; x < width; x++)
        {
            var u = (x + 0.5) / width;
            var mirrored = u < 0.5;
            var s = (mirrored ? 0.5 - u : u - 0.5) * 2 * extent;
            var from = Math.Clamp((int)Math.Floor(s * source.Width), Math.Min(1, source.Width - 1), source.Width - 1);
            for (var y = 0; y < height; y++)
            {
                var at = (y * width + x) * 4;
                source.Rgba.AsSpan((y * source.Width + from) * 4, 4).CopyTo(rgba.AsSpan(at, 4));
                if (normal && mirrored)
                    rgba[at] = (byte)(255 - rgba[at]);
            }
        }
        return new SeamImage(width, height, rgba);
    }
}
