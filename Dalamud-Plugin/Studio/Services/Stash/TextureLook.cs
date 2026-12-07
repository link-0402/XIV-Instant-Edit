using System;
using System.Threading;
using SixLabors.ImageSharp.PixelFormats;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>
/// What a texture looks like, for telling which of a mod's textures a new one stands in for: each channel's
/// average and how far its pixels stray from it (a normal map is flat lilac, an index map has no blue), and
/// where it is painted (see <see cref="TextureItems.Layout"/>).
/// </summary>
internal sealed class TextureLook
{
    private readonly double[] _mean = new double[4];
    private readonly double[] _spread = new double[4];

    private TextureLook(TextureItems.Layout layout) => Layout = layout;

    public TextureItems.Layout Layout { get; }

    /// <summary>The look of an image <see cref="TextureItems.PixelsOf"/> read.</summary>
    public static TextureLook FromPixels(Rgba32[] pixels)
    {
        var look = new TextureLook(TextureItems.Layout.FromPixels(pixels));
        foreach (var p in pixels)
        {
            look._mean[0] += p.R;
            look._mean[1] += p.G;
            look._mean[2] += p.B;
            look._mean[3] += p.A;
        }
        for (int c = 0; c < 4; c++)
            look._mean[c] /= pixels.Length;
        foreach (var p in pixels)
        {
            look._spread[0] += Math.Abs(p.R - look._mean[0]);
            look._spread[1] += Math.Abs(p.G - look._mean[1]);
            look._spread[2] += Math.Abs(p.B - look._mean[2]);
            look._spread[3] += Math.Abs(p.A - look._mean[3]);
        }
        for (int c = 0; c < 4; c++)
        {
            look._mean[c] /= 255;
            look._spread[c] /= pixels.Length * 255.0;
        }
        return look;
    }

    /// <summary>The look of an image file; null for one that can't be read.</summary>
    public static TextureLook? Of(string path, CancellationToken cancel)
        => TextureItems.PixelsOf(path, cancel) is { } pixels ? FromPixels(pixels) : null;

    /// <summary>How unlike two textures look: 0 for the same averages and spreads, painted in the same places.</summary>
    public double Distance(TextureLook other)
    {
        double distance = 0;
        for (int c = 0; c < 4; c++)
            distance += Math.Abs(_mean[c] - other._mean[c]) + Math.Abs(_spread[c] - other._spread[c]);
        if (Layout.Telling && other.Layout.Telling)
            distance += 1 - Layout.Overlap(other.Layout);
        return distance;
    }
}
