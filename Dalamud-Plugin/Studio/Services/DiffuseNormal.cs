using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using InstantEdit.Studio.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace InstantEdit.Studio.Services;

/// <summary>
/// A gear normal made from a diffuse texture, for ports (Sims 4 above all) that ship a diffuse with
/// its shading baked in but no usable normal. Lighter is higher: the diffuse's brightness, with its
/// broad shading and colour taken out, becomes a height whose slopes are the normal (OpenGL, green
/// up, as the Painter round trip writes them). Blue is the diffuse's alpha, the opacity
/// character.shpk reads from the normal, or the slot's alpha map when it has one. At strength 0 there are no bumps: a flat
/// normal that only holds the opacity. A hair's normal (hair.shpk) has blue 0 and its opacity in
/// alpha instead: the slot's alpha map when it has one, else the diffuse's alpha. A hair with a base
/// normal (the slot's own file, kept aside while it is on Generated) takes that normal's red, green
/// and blue as they are, at the diffuse's size, with the same opacity in alpha: no bumps are made.
/// Made once per diffuse and strength, like <see cref="AlphaNormal"/>.
/// </summary>
internal static class DiffuseNormal
{
    private const string Version = "3";

    /// <summary>
    /// The made normal for a slot (made if needed), in a hair's layout for <paramref name="hair"/>, or null with why. A gear
    /// normal's alpha map is written times <paramref name="opacityScale"/> (see <see cref="GameNormal.WithOpacity"/>).
    /// </summary>
    public static string? SourceOf(TextureSlot tex, string? cacheDirectory, out string error, bool hair = false, float opacityScale = 1f)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(tex.SourcePath) || !File.Exists(tex.SourcePath))
        {
            error = string.IsNullOrWhiteSpace(tex.SourcePath) ? "no diffuse set" : $"diffuse not found ({tex.SourcePath})";
            return null;
        }
        var alpha = !string.IsNullOrWhiteSpace(tex.AlphaSourcePath) ? tex.AlphaSourcePath : null;
        if (alpha != null && !File.Exists(alpha))
        {
            error = $"alpha map not found ({alpha})";
            return null;
        }
        var basePath = hair && !string.IsNullOrWhiteSpace(tex.NormalSourcePath) ? tex.NormalSourcePath : null;
        if (basePath != null && !File.Exists(basePath))
        {
            error = $"base normal not found ({basePath})";
            return null;
        }

        var folder = Path.Combine(string.IsNullOrWhiteSpace(cacheDirectory) ? Path.GetTempPath() : cacheDirectory, "diffuse-normals");
        var strength = tex.DiffuseNormalStrength.ToString("0.00", CultureInfo.InvariantCulture);
        var alphaKey = alpha == null ? string.Empty : TextureCache.KeyFor(alpha);
        var key = basePath != null ? TextureCache.KeyForGenerated(TextureCache.KeyFor(tex.SourcePath), Version, "hairbase", alphaKey, TextureCache.KeyFor(basePath))
                : hair ? TextureCache.KeyForGenerated(TextureCache.KeyFor(tex.SourcePath), strength, Version, "hair", alphaKey)
                : alpha != null ? TextureCache.KeyForGenerated(TextureCache.KeyFor(tex.SourcePath), strength, Version, "opacity", alphaKey, $"{opacityScale:R}")
                : TextureCache.KeyForGenerated(TextureCache.KeyFor(tex.SourcePath), strength, Version);
        var path = Path.Combine(folder, $"{key}.png");
        if (File.Exists(path))
            return AlphaNormal.Reused(path);

        try
        {
            Directory.CreateDirectory(folder);
            using var image = Make(tex.SourcePath, tex.DiffuseNormalStrength, hair, alpha, basePath, opacityScale);
            AlphaNormal.Save(image, path);
            AlphaNormal.Prune(folder);
            return path;
        }
        catch (Exception ex)
        {
            error = $"could not make a normal from the diffuse: {ex.Message}";
            return null;
        }
    }

    /// <param name="hair">The hair layout: blue 0, the opacity in alpha.</param>
    /// <param name="alphaPath">The opacity is its brightness; without one, the diffuse's alpha.</param>
    /// <param name="basePath">For a hair, a base normal whose red, green and blue are taken instead of making bumps.</param>
    public static Image<Rgba32> Make(string diffusePath, float strength, bool hair = false, string? alphaPath = null, string? basePath = null,
        float opacityScale = 1f)
    {
        if (hair && basePath != null)
            return OverBase(diffusePath, basePath, alphaPath);
        if (!hair && alphaPath != null && strength == 0)
            return Flat(alphaPath, opacityScale);

        using var diffuse = AlphaNormal.Load(diffusePath);
        int w = diffuse.Width, h = diffuse.Height, n = w * h;
        var height = new float[n];
        var opaque = new float[n];
        var alpha  = new byte[n];
        var black  = new bool[n];
        diffuse.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = rows.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    var p = row[x];
                    int i = y * w + x;
                    height[i] = (0.299f * p.R + 0.587f * p.G + 0.114f * p.B) / 255f;
                    opaque[i] = p.A >= 128 ? 1f : 0f;
                    alpha[i]  = p.A;
                    black[i]  = Math.Max(p.R, Math.Max(p.G, p.B)) <= 4;
                }
            }
        });

        // A sheet with no alpha (a 24-bit TGA) leaves the space between its UV islands black. As surface, its step up to
        // a bright island makes a bevel along every island edge and swamps the spread that scales every other bump, so it
        // counts as transparent. Not on a dark sheet: a dark garment on black has no step and keeps its darkest pixels.
        if (Array.TrueForAll(opaque, o => o != 0))
        {
            int blackCount = 0;
            double rest = 0;
            for (int i = 0; i < n; i++)
                if (black[i]) blackCount++;
                else rest += height[i];
            if (blackCount > 0 && blackCount < n && rest / (n - blackCount) >= 0.25)
                for (int i = 0; i < n; i++)
                    if (black[i]) opaque[i] = 0f;
        }

        // Sizes are tuned on 2048 textures and scale with the image.
        float k = Math.Max(w, h) / 2048f;

        // Transparent pixels take the opaque ones' average around them, so UV island edges stay flat:
        // the nearest first, wider for those further out, the overall average for any left.
        var filled = (float[])opaque.Clone();
        foreach (var sigma in new[] { 2f * k, 8f * k, 32f * k, 128f * k })
        {
            var (fill, cover) = MaskedBlur(height, opaque, w, h, sigma);
            for (int i = 0; i < n; i++)
                if (filled[i] == 0 && cover[i] > 0.05f)
                {
                    height[i] = fill[i];
                    filled[i] = 1;
                }
        }
        double opaqueSum = 0, opaqueCount = 0;
        for (int i = 0; i < n; i++)
            if (opaque[i] != 0) { opaqueSum += height[i]; opaqueCount++; }
        for (int i = 0; i < n; i++)
            if (filled[i] == 0) height[i] = opaqueCount > 0 ? (float)(opaqueSum / opaqueCount) : 0f;

        // Broad shading and colour differences are not bumps.
        var (broad, _) = MaskedBlur(height, opaque, w, h, 48 * k);
        double sum = 0, sumSq = 0, count = 0;
        for (int i = 0; i < n; i++)
        {
            height[i] -= broad[i];
            if (opaque[i] == 0) continue;
            sum += height[i]; sumSq += height[i] * height[i]; count++;
        }
        // The same relief whatever the colour or contrast of the swatch.
        double mean = count > 0 ? sum / count : 0;
        float spread = (float)Math.Sqrt(Math.Max(count > 0 ? sumSq / count - mean * mean : 0, 1e-8));

        // Fine detail and folds, half each. Fine detail is unblurred: a rib knit repeats every 3 or 4 pixels, which any blur erases.
        var gx = new float[n];
        var gy = new float[n];
        foreach (var sigma in new[] { 0f, 4f * k })
        {
            var smooth = sigma > 0 ? Blur(height, w, h, sigma) : height;
            for (int y = 0; y < h; y++)
            {
                int up = Math.Max(y - 1, 0) * w, down = Math.Min(y + 1, h - 1) * w;
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    gx[i] += 0.25f * (smooth[y * w + Math.Min(x + 1, w - 1)] - smooth[y * w + Math.Max(x - 1, 0)]);
                    gy[i] += 0.25f * (smooth[down + x] - smooth[up + x]);
                }
            }
        }

        // A bump spans k times the pixels of a 2048's, so its slope per pixel is 1/k as steep: times k, the same relief at any size.
        float scale = strength * 0.75f * k / spread;
        if (alphaPath != null)
        {
            OpacityOf(alphaPath, w, h, alpha);
            if (!hair && opacityScale != 1f)
                for (int i = 0; i < n; i++)
                    alpha[i] = (byte)Math.Clamp((int)MathF.Round(alpha[i] * opacityScale), 0, 255);
        }
        var image = new Image<Rgba32>(w, h);
        image.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = rows.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    float nx = -gx[i] * scale, ny = gy[i] * scale;   // image rows run down, green points up
                    float len = MathF.Sqrt(nx * nx + ny * ny + 1);
                    byte r = opaque[i] == 0 ? (byte)128 : ToByte(nx / len), g = opaque[i] == 0 ? (byte)128 : ToByte(ny / len);
                    row[x] = hair ? new Rgba32(r, g, 0, alpha[i]) : new Rgba32(r, g, alpha[i], 255);
                }
            }
        });
        image.Metadata.GetPngMetadata().ColorType = PngColorType.RgbWithAlpha;
        image.Metadata.GetPngMetadata().BitDepth  = PngBitDepth.Bit8;
        return image;
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 127.5f + 127.5f), 0, 255);

    /// <summary>A flat gear normal at the opacity map's size, with the map in its blue. The diffuse isn't needed.</summary>
    private static Image<Rgba32> Flat(string alphaPath, float opacityScale)
    {
        var image = AlphaNormal.Load(alphaPath);
        image.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < rows.Height; y++)
                foreach (ref var p in rows.GetRowSpan(y))
                    p = new Rgba32(128, 128, (byte)Math.Clamp((int)MathF.Round((0.299f * p.R + 0.587f * p.G + 0.114f * p.B) * p.A / 255f * opacityScale), 0, 255), 255);
        });
        image.Metadata.GetPngMetadata().ColorType = PngColorType.RgbWithAlpha;
        image.Metadata.GetPngMetadata().BitDepth  = PngBitDepth.Bit8;
        return image;
    }

    /// <summary>The base normal at the diffuse's size, its red, green and blue as they are, the hair's opacity in alpha.</summary>
    private static Image<Rgba32> OverBase(string diffusePath, string basePath, string? alphaPath)
    {
        int w, h;
        byte[] alpha;
        using (var diffuse = AlphaNormal.Load(diffusePath))
        {
            w = diffuse.Width;
            h = diffuse.Height;
            alpha = new byte[w * h];
            diffuse.ProcessPixelRows(rows =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = rows.GetRowSpan(y);
                    for (int x = 0; x < w; x++)
                        alpha[y * w + x] = row[x].A;
                }
            });
        }
        if (alphaPath != null)
            OpacityOf(alphaPath, w, h, alpha);

        var image = AlphaNormal.Load(basePath);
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
                        row[x].A = alpha[y * w + x];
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

    /// <summary>An alpha map's opacity at the diffuse's size: its brightness, darkened by any transparency of its own (as <see cref="AlphaNormal.Combine"/> reads it).</summary>
    private static void OpacityOf(string alphaPath, int w, int h, byte[] opacity)
    {
        using var map = AlphaNormal.Load(alphaPath);
        if (map.Width != w || map.Height != h)
            map.Mutate(x => x.Resize(w, h, KnownResamplers.Bicubic));
        map.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = rows.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    var p = row[x];
                    opacity[y * w + x] = (byte)Math.Clamp((int)MathF.Round((0.299f * p.R + 0.587f * p.G + 0.114f * p.B) * p.A / 255f), 0, 255);
                }
            }
        });
    }

    /// <summary>Blur over the opaque pixels only, and how much of each pixel's neighbourhood is opaque.</summary>
    internal static (float[] Values, float[] Cover) MaskedBlur(float[] values, float[] mask, int w, int h, float sigma)
    {
        var weighted = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
            weighted[i] = values[i] * mask[i];
        var num = Blur(weighted, w, h, sigma);
        var den = Blur(mask, w, h, sigma);
        for (int i = 0; i < num.Length; i++)
            num[i] = den[i] > 1e-4f ? num[i] / den[i] : 0f;
        return (num, den);
    }

    /// <summary>A Gaussian blur, as three box blurs each way.</summary>
    internal static float[] Blur(float[] src, int w, int h, float sigma)
    {
        int radius = Math.Max(1, (int)MathF.Round((MathF.Sqrt(4 * sigma * sigma + 1) - 1) / 2));
        var a = (float[])src.Clone();
        var b = new float[src.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxRows(a, b, w, h, radius);
            BoxColumns(b, a, w, h, radius);
        }
        return a;
    }

    private static void BoxRows(float[] src, float[] dst, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, h, y =>
        {
            int o = y * w;
            float acc = 0;
            for (int x = -r - 1; x < r; x++)
                acc += src[o + Math.Clamp(x, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                acc += src[o + Math.Min(x + r, w - 1)] - src[o + Math.Max(x - r - 1, 0)];
                dst[o + x] = acc * inv;
            }
        });
    }

    private static void BoxColumns(float[] src, float[] dst, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, w, x =>
        {
            float acc = 0;
            for (int y = -r - 1; y < r; y++)
                acc += src[Math.Clamp(y, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                acc += src[Math.Min(y + r, h - 1) * w + x] - src[Math.Max(y - r - 1, 0) * w + x];
                dst[y * w + x] = acc * inv;
            }
        });
    }
}
