using System;
using System.IO;
using System.Threading.Tasks;
using InstantEdit.Studio.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace InstantEdit.Studio.Services;

/// <summary>
/// A hair mask for a ported hair. hair.shpk multiplies the dye colour by the alpha squared, so the alpha is the hair's
/// diffuse in black and white, brought to the level good hair mods use whatever swatch it comes from (see
/// <see cref="Levelled"/>). Every strand keeps its own shading, however thin; only what can't be seen is filled in from
/// around it. Red (specular), green (roughness) and blue are the base mask's as they are: the slot's own file, kept aside
/// while it is on Generated. Without one, red is the broad part of the shading, green its reverse, and blue is flat, at
/// hair mods' levels (measured, see the vault's Shaders and Material Parameters). Made once per diffuse and base, like
/// <see cref="DiffuseNormal"/>.
/// </summary>
internal static class HairMask
{
    private const string Version = "6";   // 5 filled every soft texel from blurs around it, which left hard-edged blobs

    /// <summary>The levels the channels run around.</summary>
    public const byte Red = 142, Green = 122, Blue = 51, Alpha = 185;

    /// <summary>The most the alpha's shading spreads (one standard deviation), and the most a dark swatch's is raised.</summary>
    private const float Spread = 26f, MaxGain = 4f;

    /// <summary>The made mask for a slot (made if needed), or null with why.</summary>
    public static string? SourceOf(TextureSlot tex, string? cacheDirectory, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(tex.SourcePath) || !File.Exists(tex.SourcePath))
        {
            error = string.IsNullOrWhiteSpace(tex.SourcePath) ? "no diffuse set" : $"diffuse not found ({tex.SourcePath})";
            return null;
        }
        var basePath = string.IsNullOrWhiteSpace(tex.NormalSourcePath) ? null : tex.NormalSourcePath;
        if (basePath != null && !File.Exists(basePath))
        {
            error = $"base mask not found ({basePath})";
            return null;
        }

        var folder = Path.Combine(string.IsNullOrWhiteSpace(cacheDirectory) ? Path.GetTempPath() : cacheDirectory, "hair-masks");
        var key = TextureCache.KeyForGenerated(TextureCache.KeyFor(tex.SourcePath), basePath == null ? string.Empty : TextureCache.KeyFor(basePath), Version);
        var path = Path.Combine(folder, $"{key}.png");
        if (File.Exists(path))
            return AlphaNormal.Reused(path);

        try
        {
            Directory.CreateDirectory(folder);
            using var image = Make(tex.SourcePath, basePath);
            AlphaNormal.Save(image, path);
            AlphaNormal.Prune(folder);
            return path;
        }
        catch (Exception ex)
        {
            error = $"could not make a mask from the diffuse: {ex.Message}";
            return null;
        }
    }

    /// <summary>The mask at the diffuse's size; <paramref name="basePath"/>'s red, green and blue are brought to it.</summary>
    public static Image<Rgba32> Make(string diffusePath, string? basePath = null)
    {
        int w, h;
        float[] shade;
        using (var diffuse = AlphaNormal.Load(diffusePath))
        {
            w = diffuse.Width;
            h = diffuse.Height;
            shade = Levelled(diffuse);
        }

        // Sizes are tuned on 2048 textures and scale with the image.
        float k = Math.Max(w, h) / 2048f;
        var broad = basePath == null ? DiffuseNormal.Blur(shade, w, h, 12f * k) : null;
        var finer = basePath == null ? DiffuseNormal.Blur(shade, w, h, 3f * k) : null;

        var image = basePath == null ? new Image<Rgba32>(w, h) : AlphaNormal.Load(basePath);
        try
        {
            if (image.Width != w || image.Height != h)
                image.Mutate(x => x.Resize(w, h, KnownResamplers.Bicubic));
            image.ProcessPixelRows(rows =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = rows.GetRowSpan(y);
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        if (broad != null && finer != null)
                        {
                            float shine = 0.75f * broad[i] + 0.25f * finer[i];
                            row[x].R = Level(Red + shine);
                            row[x].G = Level(Green - 0.75f * shine);
                            row[x].B = Blue;
                        }
                        row[x].A = Level(Alpha + shade[i]);
                    }
                }
            });
            image.Metadata.GetPngMetadata().ColorType = PngColorType.RgbWithAlpha;
            image.Metadata.GetPngMetadata().BitDepth  = PngBitDepth.Bit8;
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static byte Level(float value) => (byte)Math.Clamp((int)MathF.Round(value), 0, 255);

    /// <summary>
    /// The diffuse's shading around <see cref="Alpha"/>. Scaled so its median sits there, a darker swatch of the same hair
    /// gives the same mask. The scale is held back where it would spread the shading further than hair mods do, or
    /// raise the noise of a near-black swatch: contrast is never added, which made dark streaks.
    /// </summary>
    private static float[] Levelled(Image<Rgba32> diffuse)
    {
        int w = diffuse.Width, h = diffuse.Height, n = w * h;
        var (shade, visible) = Shade(diffuse);

        // The brightness of what shows: all of it when nothing does.
        var bins = new long[256];
        long count = 0;
        for (int i = 0; i < n; i++)
            if (visible[i]) { bins[Level(shade[i])]++; count++; }
        if (count == 0)
            for (int i = 0; i < n; i++) { bins[Level(shade[i])]++; count++; }
        int At(double share)
        {
            long sum = 0;
            for (int v = 0; v < 256; v++)
                if ((sum += bins[v]) > share * (count - 1)) return v;
            return 255;
        }
        float median = Math.Max(At(0.5), 1);
        float spread = Math.Max((At(0.95) - At(0.05)) / 3.29f, 1e-3f);
        float gain = Math.Min(MaxGain, Math.Min(Alpha / median, Spread / spread));

        const float shoulder = 2.5f * Spread;   // the brightest and darkest texels bend over rather than clip
        for (int i = 0; i < n; i++)
            shade[i] = shoulder * MathF.Tanh(gain * (shade[i] - median) / shoulder);
        return shade;
    }

    /// <summary>
    /// The diffuse's brightness, see-through texels filled from the strands around them, and which texels show. A texel
    /// counts for itself from a faint alpha on. On a sheet whose soft edges are blended into black, only near-solid ones do.
    /// </summary>
    private static (float[] Shade, bool[] Visible) Shade(Image<Rgba32> diffuse)
    {
        int w = diffuse.Width, h = diffuse.Height, n = w * h;
        var own = new float[n];
        var alpha = new byte[n];
        var black = new bool[n];
        diffuse.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = rows.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    var p = row[x];
                    int i = y * w + x;
                    own[i]   = 0.299f * p.R + 0.587f * p.G + 0.114f * p.B;
                    alpha[i] = p.A;
                    black[i] = Math.Max(p.R, Math.Max(p.G, p.B)) <= 4;
                }
            }
        });
        // A sheet with no alpha (a 24-bit TGA) leaves the space between its cards black.
        if (Array.TrueForAll(alpha, a => a == 255) && !Array.TrueForAll(black, b => b))
            for (int i = 0; i < n; i++)
                if (black[i]) alpha[i] = 0;

        float[] Filled(float from, float to)
        {
            var weight = new float[n];
            for (int i = 0; i < n; i++)
                weight[i] = Math.Clamp((alpha[i] - from) / (to - from), 0f, 1f);
            return Fill(own, weight, w, h);
        }

        var solid = Filled(160, 224);
        double soft = 0, around = 0;
        for (int i = 0; i < n; i++)
            if (alpha[i] is > 32 and < 128) { soft += own[i]; around += solid[i]; }
        bool matted = soft < 0.6 * around;   // blended into black, a texel at half alpha has half the brightness
        return (matted ? solid : Filled(8, 56), Array.ConvertAll(alpha, a => a >= 100));
    }

    /// <summary>
    /// <paramref name="values"/> where <paramref name="weight"/> is 1, blending into the weighted average of a wider and
    /// wider area where it is less: averaged down to one texel, then filled back up, so the fill has no steps in it.
    /// </summary>
    private static float[] Fill(float[] values, float[] weight, int w, int h)
    {
        if (w == 1 && h == 1)
            return [values[0]];
        int hw = (w + 1) / 2, hh = (h + 1) / 2;
        var halfValues = new float[hw * hh];
        var halfWeight = new float[hw * hh];
        Parallel.For(0, hh, y =>
        {
            for (int x = 0; x < hw; x++)
            {
                float sum = 0, total = 0;
                for (int sy = 2 * y; sy < Math.Min(2 * y + 2, h); sy++)
                    for (int sx = 2 * x; sx < Math.Min(2 * x + 2, w); sx++)
                    {
                        sum   += values[sy * w + sx] * weight[sy * w + sx];
                        total += weight[sy * w + sx];
                    }
                halfValues[y * hw + x] = total > 0 ? sum / total : 0f;
                halfWeight[y * hw + x] = Math.Min(total, 1f);
            }
        });
        var wide = Fill(halfValues, halfWeight, hw, hh);

        var filled = new float[values.Length];
        Parallel.For(0, h, y =>
        {
            float fy = Math.Clamp((y - 0.5f) / 2f, 0f, hh - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, hh - 1);
            float ty = fy - y0;
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (weight[i] >= 1f) { filled[i] = values[i]; continue; }
                float fx = Math.Clamp((x - 0.5f) / 2f, 0f, hw - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, hw - 1);
                float tx = fx - x0;
                float up = (wide[y0 * hw + x0] * (1f - tx) + wide[y0 * hw + x1] * tx) * (1f - ty)
                         + (wide[y1 * hw + x0] * (1f - tx) + wide[y1 * hw + x1] * tx) * ty;
                filled[i] = values[i] * weight[i] + up * (1f - weight[i]);
            }
        });
        return filled;
    }
}
