using InstantEdit.Services.NeckSeam;

namespace InstantEdit.Services.FaceAsymmetry;

/// <summary>
/// Tells a face texture in the one-side layout (the face's centre line at its left edge, as the game's mirrored faces
/// use) from one in the split layout (each half the other's mirror image, as Make face asymmetric makes). Dalamud-free.
/// </summary>
internal static class FaceTextureLayout
{
    /// <summary>
    /// A <see cref="Score"/> at or above this is the one-side layout. Measured 2026-11-23: one-side face textures
    /// 0.78-1.21, split copies 0, split copies with a third of one half repainted 0.11-0.35.
    /// </summary>
    public const double OneSideScore = 0.55;

    // Below this mean distance per channel (of 255) from the channel's average, the image is too even to tell.
    private const double EvenSpread = 3;

    /// <summary>
    /// How unlike its mirror image the texture is (a normal map's red inverted, as the mirrored half's handedness
    /// flips), relative to how unlike it is to itself shifted by half its width: near 0 for the split layout, near 1
    /// or above for the one-side layout. Null for a texture too even to tell, such as a plain colour or a flat normal map.
    /// </summary>
    public static double? Score(SeamImage image, bool normal)
    {
        int width = image.Width, height = image.Height;
        if (width < 2 || height < 1)
            return null;
        var step = Math.Max(1, width / 256);
        var mean = new double[3];
        long texels = 0;
        for (var y = 0; y < height; y += step)
            for (var x = 0; x < width; x += step, texels++)
                for (var c = 0; c < 3; c++)
                    mean[c] += image.Rgba[(y * width + x) * 4 + c];
        for (var c = 0; c < 3; c++)
            mean[c] /= texels;
        double spread = 0, mirror = 0, shifted = 0;
        for (var y = 0; y < height; y += step)
            for (var x = 0; x < width; x += step)
                for (var c = 0; c < 3; c++)
                {
                    var at = (y * width + x) * 4 + c;
                    spread += Math.Abs(image.Rgba[at] - mean[c]);
                    if (x >= width / 2)
                        continue;
                    int other = image.Rgba[(y * width + width - 1 - x) * 4 + c];
                    if (c == 0 && normal)
                        other = 255 - other;
                    mirror += Math.Abs(image.Rgba[at] - other);
                    shifted += Math.Abs(image.Rgba[at] - image.Rgba[(y * width + x + width / 2) * 4 + c]);
                }
        if (spread / (texels * 3) < EvenSpread)
            return null;
        // An image that repeats every half width yet doesn't mirror counts as one-side.
        return shifted <= 0 ? (mirror <= 0 ? 0 : double.MaxValue) : mirror / shifted;
    }
}
