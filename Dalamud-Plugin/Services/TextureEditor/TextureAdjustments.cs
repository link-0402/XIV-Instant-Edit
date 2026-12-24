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

    /// <summary> The texel at (<paramref name="x"/>, <paramref name="y"/>) of a composed image <paramref name="width"/> × <paramref name="height"/>. </summary>
    internal virtual void Apply(ref TexturePixel pixel, int x, int y, int width, int height) => Apply(ref pixel);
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
        var prepared = new Prepared(stack);
        Parallel.For(rect.Y, rect.Bottom, y =>
        {
            var i = (y * source.Width + rect.X) * 4;
            prepared.Row(source.Pixels.AsSpan(i, rect.Width * 4), output.Pixels.AsSpan(i, rect.Width * 4), rect.X, y, source.Width, source.Height);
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
        var prepared = new Prepared(stack);
        Parallel.For(rect.Y, rect.Bottom, y =>
        {
            var o = ((y - cropRect.Y) * crop.Width + rect.X - cropRect.X) * 4;
            var i = (y * source.Width + rect.X) * 4;
            prepared.Row(source.Pixels.AsSpan(i, rect.Width * 4), crop.Pixels.AsSpan(o, rect.Width * 4), rect.X, y, source.Width, source.Height);
        });
    }

    public static RgbaImage Compose(RgbaImage source, IReadOnlyList<TextureAdjustment> stack)
    {
        var output = new RgbaImage(source.Width, source.Height);
        ComposeInto(source, stack, output);
        return output;
    }

    /// <summary> One texel, every card run on it: what composing an image must give there too. </summary>
    public static (byte R, byte G, byte B, byte A) ComposePixel(RgbaImage source, IReadOnlyList<TextureAdjustment> stack, int x, int y)
    {
        var pixel = Run(source.Pixels, (y * source.Width + x) * 4, stack, x, y, source.Width, source.Height);
        return (ToByte(pixel.R), ToByte(pixel.G), ToByte(pixel.B), ToByte(pixel.A));
    }

    /// <summary>
    /// A box-filtered copy that fits <paramref name="maxEdge"/> on its long edge; the source itself when it already fits.
    /// <paramref name="premultiplied"/> weighs each texel's colour by its alpha, so clear texels don't darken their neighbours.
    /// </summary>
    public static RgbaImage Downscale(RgbaImage source, int maxEdge, bool premultiplied = false)
    {
        var longEdge = Math.Max(source.Width, source.Height);
        if (longEdge <= maxEdge)
            return source;
        var width = Math.Max(1, (int)Math.Round((double)source.Width * maxEdge / longEdge));
        var height = Math.Max(1, (int)Math.Round((double)source.Height * maxEdge / longEdge));
        var output = new RgbaImage(width, height);
        DownscaleBlocks(source, output, new PixelRect(0, 0, width, height), premultiplied);
        return output;
    }

    /// <summary>
    /// Refreshes the texels of a <see cref="Downscale"/> output whose blocks meet <paramref name="sourceRect"/>, the same
    /// as a full downscale would (with the same <paramref name="premultiplied"/>). The output rect it refreshed.
    /// </summary>
    public static PixelRect DownscaleRectInto(RgbaImage source, RgbaImage output, PixelRect sourceRect, bool premultiplied = false)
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
        DownscaleBlocks(source, output, target, premultiplied);
        return target;
    }

    /// <summary> Box-filters the source block of each output texel in <paramref name="rect"/>. </summary>
    private static void DownscaleBlocks(RgbaImage source, RgbaImage output, PixelRect rect, bool premultiplied)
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
                    // Premultiplied, colour counts as much as its alpha.
                    var weight = premultiplied ? source.Pixels[i + 3] : 1;
                    r += source.Pixels[i] * weight;
                    g += source.Pixels[i + 1] * weight;
                    b += source.Pixels[i + 2] * weight;
                    a += source.Pixels[i + 3];
                }
                long count = (y1 - y0) * (x1 - x0);
                // A block that is clear throughout keeps no colour.
                var colourCount = premultiplied ? Math.Max(a, 1) : count;
                var o = (dy * width + dx) * 4;
                output.Pixels[o] = (byte)((r + colourCount / 2) / colourCount);
                output.Pixels[o + 1] = (byte)((g + colourCount / 2) / colourCount);
                output.Pixels[o + 2] = (byte)((b + colourCount / 2) / colourCount);
                output.Pixels[o + 3] = (byte)((a + count / 2) / count);
            }
        });
    }

    /// <summary> The stack over the texel at <paramref name="index"/>, which is (<paramref name="x"/>, <paramref name="y"/>) of an image <paramref name="width"/> × <paramref name="height"/>. </summary>
    private static TexturePixel Run(byte[] pixels, int index, IReadOnlyList<TextureAdjustment> stack, int x, int y, int width, int height)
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
                stack[i].Apply(ref pixel, x, y, width, height);
        return pixel;
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);

    /// <summary>
    /// A stack ready to run over an image. The cards before the first one that mixes channels or looks at where a texel is give each output
    /// channel from one source byte, so they become a table of 256 values per channel, filled by the cards themselves.
    /// </summary>
    private sealed class Prepared
    {
        private readonly float[][] _tables = new float[4][];
        /// <summary> The source channel each output channel's table is looked up with: copy cards change it. </summary>
        private readonly int[] _from = [0, 1, 2, 3];
        /// <summary> The cards that run on each texel after the tables. </summary>
        private readonly TextureAdjustment[] _rest;
        /// <summary> The tables as bytes, when they are the whole stack. </summary>
        private readonly byte[][]? _bytes;
        private readonly bool _unchanged;

        public Prepared(IReadOnlyList<TextureAdjustment> stack)
        {
            var active = stack.Where(card => card.Enabled).ToArray();
            _unchanged = active.Length == 0;
            for (var c = 0; c < 4; c++)
            {
                _tables[c] = new float[256];
                for (var i = 0; i < 256; i++)
                    _tables[c][i] = i / 255f;
            }
            var first = 0;
            for (; first < active.Length; first++)
            {
                if (active[first] is CopyChannelAdjustment copy)
                {
                    // A copy of the table: a later card may change one of the two channels only.
                    _tables[IndexOf(copy.Target)] = (float[])_tables[IndexOf(copy.Source)].Clone();
                    _from[IndexOf(copy.Target)] = _from[IndexOf(copy.Source)];
                }
                else if (active[first] is ChannelAdjustment card)
                {
                    for (var i = 0; i < 256; i++)
                    {
                        var pixel = new TexturePixel { R = _tables[0][i], G = _tables[1][i], B = _tables[2][i], A = _tables[3][i] };
                        card.Apply(ref pixel);
                        (_tables[0][i], _tables[1][i], _tables[2][i], _tables[3][i]) = (pixel.R, pixel.G, pixel.B, pixel.A);
                    }
                }
                else
                    break;
            }
            _rest = active[first..];
            if (_rest.Length == 0)
                _bytes = Array.ConvertAll(_tables, table => Array.ConvertAll(table, ToByte));
        }

        /// <summary> Runs the stack over texels in a row, the first at (<paramref name="x"/>, <paramref name="y"/>) of an image <paramref name="width"/> × <paramref name="height"/>. </summary>
        public void Row(ReadOnlySpan<byte> source, Span<byte> output, int x, int y, int width, int height)
        {
            if (_unchanged)
            {
                source.CopyTo(output);
                return;
            }
            int fromR = _from[0], fromG = _from[1], fromB = _from[2], fromA = _from[3];
            if (_bytes is not null)
            {
                byte[] red = _bytes[0], green = _bytes[1], blue = _bytes[2], alpha = _bytes[3];
                for (var i = 0; i < source.Length; i += 4)
                    // All four are read before the first is written: the output can be the source.
                    (output[i], output[i + 1], output[i + 2], output[i + 3]) =
                        (red[source[i + fromR]], green[source[i + fromG]], blue[source[i + fromB]], alpha[source[i + fromA]]);
                return;
            }
            for (var i = 0; i < source.Length; i += 4, x++)
            {
                var pixel = new TexturePixel
                {
                    R = _tables[0][source[i + fromR]],
                    G = _tables[1][source[i + fromG]],
                    B = _tables[2][source[i + fromB]],
                    A = _tables[3][source[i + fromA]],
                };
                foreach (var card in _rest)
                    card.Apply(ref pixel, x, y, width, height);
                output[i] = ToByte(pixel.R);
                output[i + 1] = ToByte(pixel.G);
                output[i + 2] = ToByte(pixel.B);
                output[i + 3] = ToByte(pixel.A);
            }
        }

        /// <summary> The channel's place in a texel; anything unknown is alpha, as <see cref="TexturePixel"/> reads it. </summary>
        private static int IndexOf(Channel channel) => channel switch { Channel.R => 0, Channel.G => 1, Channel.B => 2, _ => 3 };
    }
}
