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
/// A hair mask for a ported hair, built the way hair mods build theirs: none of it follows the hair's own cards.
/// Red (specular) and green (roughness) are highlight bands across the sheet, green the reverse of red, blue is
/// flat, and the alpha is fine strands running down the sheet, bright and even. The levels and sizes are measured
/// on the user's hair kit (see the vault's Shaders and Material Parameters): six bands per 2048, red 180 ± 33,
/// green 127 ∓ 27, blue 51, alpha 191 ± 17 with strands 1 to 4 texels wide that hold for about 100. The hair's
/// diffuse only gives the size. A base mask (the slot's own file, kept aside while it is on Generated) gives
/// its red, green and blue instead of the bands, and its alpha too when that is not flat. Made once per size and
/// base, like <see cref="DiffuseNormal"/>.
/// </summary>
internal static class HairMask
{
    private const string Version = "4";   // 3 put the diffuse's brightness into the alpha, over flat colours without a base

    /// <summary>The levels the bands and the strands run around.</summary>
    public const byte Red = 180, Green = 127, Blue = 51, Alpha = 191;

    /// <summary>Bands down a 2048 sheet.</summary>
    private const float Bands = 6f;

    /// <summary>How wide the strands' noise is (texels at 2048) and how much each width counts.</summary>
    private static readonly (float Sigma, float Weight)[] Octaves = { (0.6f, 1f), (1.8f, 0.8f), (5.5f, 0.6f), (16f, 0.35f), (48f, 0.2f) };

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
            error = $"could not make a mask for the diffuse: {ex.Message}";
            return null;
        }
    }

    /// <summary>The mask at the diffuse's size; <paramref name="basePath"/>'s channels are brought to it.</summary>
    public static Image<Rgba32> Make(string diffusePath, string? basePath = null)
    {
        int w, h;
        using (var diffuse = AlphaNormal.Load(diffusePath))
        {
            w = diffuse.Width;
            h = diffuse.Height;
        }

        // Sizes are measured on 2048 sheets and scale with the image, so the pattern is the same on the hair.
        float k = Math.Min(w, h) / 2048f;
        var fine = Strands(w, h, k, seed: 1);
        var fray = basePath == null ? Strands(w, h, k, seed: 2) : null;

        var image = basePath == null ? new Image<Rgba32>(w, h) : AlphaNormal.Load(basePath);
        try
        {
            bool ownAlpha = basePath != null && AlphaVaries(image);
            if (image.Width != w || image.Height != h)
                image.Mutate(x => x.Resize(w, h, KnownResamplers.Bicubic));
            float period = Math.Min(w, h) / Bands;
            image.ProcessPixelRows(rows =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = rows.GetRowSpan(y);
                    for (int x = 0; x < w; x++)
                    {
                        float strand = fine[y * w + x];
                        if (fray != null)
                        {
                            // The bands' edges fray along the strands; two slower waves keep the bands from repeating exactly.
                            float v = MathF.Tau * (y + 22f * k * fray[y * w + x]) / period;
                            float band = MathF.Cos(v) + 0.25f * MathF.Cos(v / 3f + 1.3f) + 0.2f * MathF.Cos(2f * v / 3f + 0.4f);
                            row[x].R = Level(Red + 35f * band + 6f * strand);
                            row[x].G = Level(Green - 29f * band - 5f * strand);
                            row[x].B = Blue;
                        }
                        if (!ownAlpha)
                            row[x].A = Level(Alpha + 17f * strand);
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

    /// <summary>Whether a base mask carries an alpha of its own (strands), rather than a flat one.</summary>
    private static bool AlphaVaries(Image<Rgba32> image)
    {
        byte min = 255, max = 0;
        image.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < rows.Height; y++)
                foreach (var p in rows.GetRowSpan(y))
                {
                    if (p.A < min) min = p.A;
                    if (p.A > max) max = p.A;
                }
        });
        return max - min > 8;
    }

    /// <summary>
    /// Fine strands running down the sheet, as values around 0 with a spread near 1: noise of several widths
    /// across, made on rows about 115 texels apart (at 2048) and blended between them, over a part that runs the
    /// whole way down. Each column starts at its own height, so those rows don't show. The same for the same
    /// size and seed.
    /// </summary>
    private static float[] Strands(int w, int h, float k, int seed)
    {
        var random = new Random(seed);
        float step = 115f * k;
        int rows = (int)MathF.Ceiling(h / step) + 3;
        var ctrl = new float[rows * w];
        var noise = new float[rows * w];
        foreach (var (sigma, weight) in Octaves)
        {
            for (int i = 0; i < noise.Length; i++)
                noise[i] = Gaussian(random);
            var blurred = BlurAcross(noise, w, rows, sigma * k);
            Normalize(blurred);
            for (int i = 0; i < ctrl.Length; i++)
                ctrl[i] += weight * blurred[i];
        }
        Normalize(ctrl);

        var shift = new float[w];
        var whole = new float[w];
        for (int x = 0; x < w; x++)
        {
            shift[x] = Gaussian(random);
            whole[x] = Gaussian(random);
        }
        shift = BlurAcross(shift, w, 1, 3f * k);
        Normalize(shift);
        whole = BlurAcross(whole, w, 1, 1f * k);
        Normalize(whole);

        var strands = new float[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float at = y / step + 1f + 0.5f * shift[x];
                int row = Math.Clamp((int)MathF.Floor(at), 0, rows - 2);
                float t = Math.Clamp(at - row, 0f, 1f);
                t = t * t * (3f - 2f * t);
                strands[y * w + x] = ctrl[row * w + x] * (1f - t) + ctrl[(row + 1) * w + x] * t + 0.4f * whole[x];
            }
        });
        return strands;
    }

    private static float Gaussian(Random random)
        => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble()));

    /// <summary>A Gaussian blur along each row, wrapping around.</summary>
    private static float[] BlurAcross(float[] src, int w, int rows, float sigma)
    {
        int radius = Math.Max(1, (int)MathF.Ceiling(sigma * 3f));
        var kernel = new float[2 * radius + 1];
        float sum = 0;
        for (int i = -radius; i <= radius; i++)
            sum += kernel[i + radius] = MathF.Exp(-0.5f * i * i / (sigma * sigma));
        var dst = new float[src.Length];
        Parallel.For(0, rows, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float acc = 0;
                for (int i = -radius; i <= radius; i++)
                    acc += kernel[i + radius] * src[y * w + ((x + i) % w + w) % w];
                dst[y * w + x] = acc / sum;
            }
        });
        return dst;
    }

    /// <summary>Brings values to a mean of 0 and a spread of 1.</summary>
    private static void Normalize(float[] values)
    {
        double sum = 0, squares = 0;
        foreach (var v in values) { sum += v; squares += (double)v * v; }
        float mean = (float)(sum / values.Length);
        float spread = MathF.Max(1e-6f, (float)Math.Sqrt(Math.Max(0, squares / values.Length - (double)mean * mean)));
        for (int i = 0; i < values.Length; i++)
            values[i] = (values[i] - mean) / spread;
    }
}
