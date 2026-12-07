using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

internal enum ChannelTarget { R, G, B, A, Rgb }

internal enum Channel { R, G, B, A }

/// <summary> One pixel's channels as 0..1 floats. </summary>
internal struct TexturePixel
{
    public float R, G, B, A;

    public float this[Channel channel]
    {
        readonly get => channel switch { Channel.R => R, Channel.G => G, Channel.B => B, _ => A };
        set
        {
            switch (channel)
            {
                case Channel.R: R = value; break;
                case Channel.G: G = value; break;
                case Channel.B: B = value; break;
                default: A = value; break;
            }
        }
    }
}

/// <summary> One step of the editor's adjustment stack. </summary>
internal abstract class TextureAdjustment
{
    public bool Enabled { get; set; } = true;
    public abstract string Name { get; }

    public abstract TextureAdjustment Clone();

    internal abstract void Apply(ref TexturePixel pixel);
}

/// <summary> An adjustment that maps each targeted channel on its own. </summary>
internal abstract class ChannelAdjustment : TextureAdjustment
{
    public ChannelTarget Target { get; set; }

    protected abstract float Map(float value);

    internal sealed override void Apply(ref TexturePixel pixel)
    {
        if (Target == ChannelTarget.Rgb)
        {
            pixel.R = Math.Clamp(Map(pixel.R), 0, 1);
            pixel.G = Math.Clamp(Map(pixel.G), 0, 1);
            pixel.B = Math.Clamp(Map(pixel.B), 0, 1);
            return;
        }
        var channel = (Channel)Target;
        pixel[channel] = Math.Clamp(Map(pixel[channel]), 0, 1);
    }
}

internal sealed class LevelsAdjustment : ChannelAdjustment
{
    public float Black { get; set; }
    public float White { get; set; } = 1;
    public float Gamma { get; set; } = 1;
    public override string Name => "Levels";

    public override TextureAdjustment Clone() => (LevelsAdjustment)MemberwiseClone();

    // The snap drops float noise from the slider values, so 102 with black .2 and white .6 lands on .5, not just under it.
    protected override float Map(float value)
        => MathF.Pow(MathF.Round(Math.Clamp((value - Black) / MathF.Max(White - Black, 1 / 255f), 0, 1), 5), 1 / Gamma);
}

internal sealed class ThresholdAdjustment : ChannelAdjustment
{
    public float Cut { get; set; } = 0.5f;
    public override string Name => "Threshold";

    public override TextureAdjustment Clone() => (ThresholdAdjustment)MemberwiseClone();

    protected override float Map(float value) => value >= Cut ? 1 : 0;
}

internal sealed class InvertAdjustment : ChannelAdjustment
{
    public override string Name => "Invert";

    public override TextureAdjustment Clone() => (InvertAdjustment)MemberwiseClone();

    protected override float Map(float value) => 1 - value;
}

internal sealed class FillAdjustment : ChannelAdjustment
{
    public float Value { get; set; } = 1;
    public override string Name => "Fill";

    public override TextureAdjustment Clone() => (FillAdjustment)MemberwiseClone();

    protected override float Map(float value) => Value;
}

internal sealed class CopyChannelAdjustment : TextureAdjustment
{
    public Channel Target { get; set; }
    public Channel Source { get; set; }
    public override string Name => "Copy channel";

    public override TextureAdjustment Clone() => (CopyChannelAdjustment)MemberwiseClone();

    internal override void Apply(ref TexturePixel pixel) => pixel[Target] = pixel[Source];
}

/// <summary> Hue turn in degrees, saturation and brightness factors, on RGB only. </summary>
internal sealed class HueSaturationAdjustment : TextureAdjustment
{
    public float Hue { get; set; }
    public float Saturation { get; set; } = 1;
    public float Brightness { get; set; } = 1;
    public override string Name => "Hue/saturation";

    public override TextureAdjustment Clone() => (HueSaturationAdjustment)MemberwiseClone();

    internal override void Apply(ref TexturePixel pixel)
    {
        var max = MathF.Max(pixel.R, MathF.Max(pixel.G, pixel.B));
        var min = MathF.Min(pixel.R, MathF.Min(pixel.G, pixel.B));
        var delta = max - min;
        var h = 0f;
        if (delta > 0)
        {
            if (max == pixel.R)
                h = (pixel.G - pixel.B) / delta / 6;
            else if (max == pixel.G)
                h = ((pixel.B - pixel.R) / delta + 2) / 6;
            else
                h = ((pixel.R - pixel.G) / delta + 4) / 6;
        }
        var s = max > 0 ? delta / max : 0;
        h += Hue / 360;
        h -= MathF.Floor(h);
        s = Math.Clamp(s * Saturation, 0, 1);
        var v = Math.Clamp(max * Brightness, 0, 1);

        var sector = h * 6;
        var index = (int)MathF.Floor(sector) % 6;
        var f = sector - MathF.Floor(sector);
        var p = v * (1 - s);
        var q = v * (1 - s * f);
        var t = v * (1 - s * (1 - f));
        (pixel.R, pixel.G, pixel.B) = index switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
    }
}

/// <summary> Runs an adjustment stack over an image. </summary>
internal static class TextureCompose
{
    public static void ComposeInto(RgbaImage source, IReadOnlyList<TextureAdjustment> stack, RgbaImage output)
        => ComposeRectInto(source, stack, output, new PixelRect(0, 0, source.Width, source.Height));

    /// <summary> Runs the stack over <paramref name="rect"/> only; the output's other texels stay as they are. </summary>
    public static void ComposeRectInto(RgbaImage source, IReadOnlyList<TextureAdjustment> stack, RgbaImage output, PixelRect rect)
    {
        if (output.Width != source.Width || output.Height != source.Height)
            throw new ArgumentException($"The output is {output.Width} x {output.Height}, the source {source.Width} x {source.Height}.", nameof(output));
        rect = rect.Intersect(new PixelRect(0, 0, source.Width, source.Height));
        if (rect.IsEmpty)
            return;
        Parallel.For(rect.Y, rect.Bottom, y =>
        {
            var src = source.Pixels;
            var dst = output.Pixels;
            for (int i = (y * source.Width + rect.X) * 4, end = i + rect.Width * 4; i < end; i += 4)
                Write(Run(src, i, stack), dst, i);
        });
    }

    /// <summary>
    /// Runs the stack over the texels of <paramref name="rect"/> that lie in <paramref name="cropRect"/>, into a crop the size of
    /// <paramref name="cropRect"/>: the canvas's full-resolution view when zoomed in. The crop's other texels stay as they are.
    /// </summary>
    public static void ComposeCropInto(RgbaImage source, IReadOnlyList<TextureAdjustment> stack, RgbaImage crop, PixelRect cropRect, PixelRect rect)
    {
        if (crop.Width != cropRect.Width || crop.Height != cropRect.Height)
            throw new ArgumentException($"The crop is {crop.Width} x {crop.Height}, its rect {cropRect.Width} x {cropRect.Height}.", nameof(crop));
        rect = rect.Intersect(cropRect).Intersect(new PixelRect(0, 0, source.Width, source.Height));
        if (rect.IsEmpty)
            return;
        Parallel.For(rect.Y, rect.Bottom, y =>
        {
            var src = source.Pixels;
            var dst = crop.Pixels;
            var o = ((y - cropRect.Y) * crop.Width + rect.X - cropRect.X) * 4;
            for (int i = (y * source.Width + rect.X) * 4, end = i + rect.Width * 4; i < end; i += 4, o += 4)
                Write(Run(src, i, stack), dst, o);
        });
    }

    public static RgbaImage Compose(RgbaImage source, IReadOnlyList<TextureAdjustment> stack)
    {
        var output = new RgbaImage(source.Width, source.Height);
        ComposeInto(source, stack, output);
        return output;
    }

    public static (byte R, byte G, byte B, byte A) ComposePixel(RgbaImage source, IReadOnlyList<TextureAdjustment> stack, int x, int y)
    {
        var pixel = Run(source.Pixels, (y * source.Width + x) * 4, stack);
        return (ToByte(pixel.R), ToByte(pixel.G), ToByte(pixel.B), ToByte(pixel.A));
    }

    /// <summary> A box-filtered copy that fits <paramref name="maxEdge"/> on its long edge; the source itself when it already fits. </summary>
    public static RgbaImage Downscale(RgbaImage source, int maxEdge)
    {
        var longEdge = Math.Max(source.Width, source.Height);
        if (longEdge <= maxEdge)
            return source;
        var width = Math.Max(1, (int)Math.Round((double)source.Width * maxEdge / longEdge));
        var height = Math.Max(1, (int)Math.Round((double)source.Height * maxEdge / longEdge));
        var output = new RgbaImage(width, height);
        DownscaleBlocks(source, output, new PixelRect(0, 0, width, height));
        return output;
    }

    /// <summary>
    /// Refreshes the texels of a <see cref="Downscale"/> output whose blocks meet <paramref name="sourceRect"/>, the same
    /// as a full downscale would. The output rect it refreshed.
    /// </summary>
    public static PixelRect DownscaleRectInto(RgbaImage source, RgbaImage output, PixelRect sourceRect)
    {
        var rect = sourceRect.Intersect(new PixelRect(0, 0, source.Width, source.Height));
        if (rect.IsEmpty)
            return PixelRect.Empty;
        // A block starts at floor(d * source / output): every block that meets the rect lies in this range.
        var target = PixelRect.FromBounds(
                (int)((long)rect.X * output.Width / source.Width) - 1,
                (int)((long)rect.Y * output.Height / source.Height) - 1,
                (int)(((long)rect.Right * output.Width + source.Width - 1) / source.Width) + 1,
                (int)(((long)rect.Bottom * output.Height + source.Height - 1) / source.Height) + 1)
            .Intersect(new PixelRect(0, 0, output.Width, output.Height));
        DownscaleBlocks(source, output, target);
        return target;
    }

    /// <summary> Box-filters the source block of each output texel in <paramref name="rect"/>. </summary>
    private static void DownscaleBlocks(RgbaImage source, RgbaImage output, PixelRect rect)
    {
        var (width, height) = (output.Width, output.Height);
        Parallel.For(rect.Y, rect.Bottom, dy =>
        {
            var y0 = (int)((long)dy * source.Height / height);
            var y1 = Math.Max(y0 + 1, (int)((long)(dy + 1) * source.Height / height));
            for (var dx = rect.X; dx < rect.Right; dx++)
            {
                var x0 = (int)((long)dx * source.Width / width);
                var x1 = Math.Max(x0 + 1, (int)((long)(dx + 1) * source.Width / width));
                long r = 0, g = 0, b = 0, a = 0;
                for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                {
                    var i = (y * source.Width + x) * 4;
                    r += source.Pixels[i];
                    g += source.Pixels[i + 1];
                    b += source.Pixels[i + 2];
                    a += source.Pixels[i + 3];
                }
                long count = (y1 - y0) * (x1 - x0);
                var o = (dy * width + dx) * 4;
                output.Pixels[o] = (byte)((r + count / 2) / count);
                output.Pixels[o + 1] = (byte)((g + count / 2) / count);
                output.Pixels[o + 2] = (byte)((b + count / 2) / count);
                output.Pixels[o + 3] = (byte)((a + count / 2) / count);
            }
        });
    }

    private static TexturePixel Run(byte[] pixels, int index, IReadOnlyList<TextureAdjustment> stack)
    {
        var pixel = new TexturePixel
        {
            R = pixels[index] / 255f,
            G = pixels[index + 1] / 255f,
            B = pixels[index + 2] / 255f,
            A = pixels[index + 3] / 255f,
        };
        for (var i = 0; i < stack.Count; i++)
            if (stack[i].Enabled)
                stack[i].Apply(ref pixel);
        return pixel;
    }

    private static void Write(TexturePixel pixel, byte[] pixels, int index)
    {
        pixels[index] = ToByte(pixel.R);
        pixels[index + 1] = ToByte(pixel.G);
        pixels[index + 2] = ToByte(pixel.B);
        pixels[index + 3] = ToByte(pixel.A);
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);
}
