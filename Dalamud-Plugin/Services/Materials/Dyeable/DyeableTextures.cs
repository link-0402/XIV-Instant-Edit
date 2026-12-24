using InstantEdit.Services.Previews;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Ui;

namespace InstantEdit.Services.Materials;

/// <summary> The textures of a dyeable conversion: the index texture (one row pair per colour part) and the mask that carries the diffuse's shading. </summary>
internal static class DyeableTextures
{
    /// <summary> The index texture at the diffuse's size: red is 17 per pair, green 255 (the second row of the pair fully), blue 0. </summary>
    public static byte[] IndexTexture(DyeableAnalysis analysis)
    {
        var bgra = new byte[analysis.Width * analysis.Height * 4];
        for (var i = 0; i < analysis.PairOfTexel.Length; i++)
        {
            bgra[i * 4 + 1] = 255;
            bgra[i * 4 + 2] = (byte)(17 * analysis.PairOfTexel[i]);
            bgra[i * 4 + 3] = 255;
        }
        // read as an index: averaged mips would land on other pairs
        return TextureFiles.BgraTexWithMips(bgra, analysis.Width, analysis.Height, [new TextureUse { Role = TextureRole.Index }]);
    }

    /// <summary>
    /// Per diffuse texel, the mask value (0 to 1, 1 for a black part) that lights it like its part's bright colour does the texel:
    /// the square root of the luminance ratio, because the game squares the mask's blue, which scales the base colour (Ruling 42).
    /// A flat part stays at 1, so its row colour and dye show at full strength.
    /// </summary>
    public static float[] ShadingFactor(DecodedTexture diffuse, DyeableAnalysis analysis)
    {
        var bright = new float[DyeableParts.MaxParts];
        Array.Fill(bright, 1f);
        foreach (var part in analysis.Parts)
            bright[part.Pair] = part.Flat ? 0f : DyeableColour.LinearLuminance(part.BrightSrgb);
        var factor = new float[analysis.Width * analysis.Height];
        for (var i = 0; i < factor.Length; i++)
        {
            var reference = bright[analysis.PairOfTexel[i]];
            if (reference <= 0f)
            {
                factor[i] = 1f;
                continue;
            }
            var luminance = DyeableColour.LinearLuminance(new(diffuse.Bgra[i * 4 + 2] / 255f, diffuse.Bgra[i * 4 + 1] / 255f, diffuse.Bgra[i * 4] / 255f));
            factor[i] = MathF.Sqrt(Math.Clamp(luminance / reference, 0f, 1f));
        }
        return factor;
    }

    /// <summary> The mask at its own size with blue (the base colour's occlusion) multiplied by the factor, sampled bilinearly. Red (the
    /// shine) stays. </summary>
    public static byte[] ShadedMask(DecodedTexture mask, float[] factor, int factorWidth, int factorHeight)
    {
        var bgra = (byte[])mask.Bgra.Clone();
        for (var y = 0; y < mask.Height; y++)
        {
            var fy = Math.Clamp((y + 0.5f) * factorHeight / mask.Height - 0.5f, 0f, factorHeight - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, factorHeight - 1);
            var ty = fy - y0;
            for (var x = 0; x < mask.Width; x++)
            {
                var fx = Math.Clamp((x + 0.5f) * factorWidth / mask.Width - 0.5f, 0f, factorWidth - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, factorWidth - 1);
                var tx = fx - x0;
                var top = factor[y0 * factorWidth + x0] * (1 - tx) + factor[y0 * factorWidth + x1] * tx;
                var bottom = factor[y1 * factorWidth + x0] * (1 - tx) + factor[y1 * factorWidth + x1] * tx;
                var f = top * (1 - ty) + bottom * ty;
                var i = (y * mask.Width + x) * 4;
                bgra[i] = (byte)Math.Round(bgra[i] * f);
            }
        }
        return TextureFiles.BgraTexWithMips(bgra, mask.Width, mask.Height);
    }

    /// <summary> The texture at a larger size, sampled bilinearly. </summary>
    public static DecodedTexture Enlarged(DecodedTexture texture, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var fy = Math.Clamp((y + 0.5f) * texture.Height / height - 0.5f, 0f, texture.Height - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, texture.Height - 1);
            var ty = fy - y0;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Clamp((x + 0.5f) * texture.Width / width - 0.5f, 0f, texture.Width - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, texture.Width - 1);
                var tx = fx - x0;
                for (var c = 0; c < 4; c++)
                {
                    float At(int px, int py) => texture.Bgra[(py * texture.Width + px) * 4 + c];
                    var v = (At(x0, y0) * (1 - tx) + At(x1, y0) * tx) * (1 - ty) + (At(x0, y1) * (1 - tx) + At(x1, y1) * tx) * ty;
                    bgra[(y * width + x) * 4 + c] = (byte)Math.Round(v);
                }
            }
        }
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }
}
