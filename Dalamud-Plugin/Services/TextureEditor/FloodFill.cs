using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

/// <summary> What a fill changed: the touched tiles as they were and as it left them (by <see cref="PaintStroke.TileKey"/>), and the texels it wrote. </summary>
internal sealed record PaintEdit(IReadOnlyDictionary<int, byte[]> Before, IReadOnlyDictionary<int, byte[]> After, PixelRect Dirty);

/// <summary>
/// The Fill tool: paints the colour over the texels that match the clicked one. A texel matches when none of the
/// unlocked channels differs from the clicked texel's by more than the tolerance (0 to 255); locked channels are
/// neither compared nor written. Contiguous fills spread to the four neighbours, the other kind takes every match.
/// The match is decided on the texture as it was before the fill; a mask weight then scales the paint per texel.
/// With <c>over</c> (an overlay's layer) every channel is compared, any two clear texels match, and the colour is laid over
/// the texels instead.
/// Runs on a worker: a full 8K fill reads 64 million texels. One that fails partway puts the texels back.
/// </summary>
internal static class FloodFill
{
    public static PaintEdit Run(RgbaImage painted, int x, int y, BrushSettings settings, int tolerance, bool contiguous, byte[]? mask = null,
        bool over = false)
    {
        var (width, height) = (painted.Width, painted.Height);
        if (mask != null && mask.Length != width * height)
            throw new ArgumentException("The mask doesn't match the texture's size.", nameof(mask));
        var channels = over ? ChannelMask.All : settings.Channels;
        if (x < 0 || y < 0 || x >= width || y >= height || (channels & ChannelMask.All) == 0)
            return new PaintEdit(new Dictionary<int, byte[]>(), new Dictionary<int, byte[]>(), PixelRect.Empty);
        var pixels = painted.Pixels;
        var seed = (y * width + x) * 4;
        var reference = (pixels[seed], pixels[seed + 1], pixels[seed + 2], pixels[seed + 3]);
        tolerance = Math.Clamp(tolerance, 0, 255);

        bool Matches(int texel)
        {
            var p = texel * 4;
            // On a layer, clear texels are alike whatever colour they kept, so an erased patch fills with what's around it.
            if (over && reference.Item4 == 0 && pixels[p + 3] == 0)
                return true;
            return ((channels & ChannelMask.R) == 0 || Math.Abs(pixels[p] - reference.Item1) <= tolerance)
                   && ((channels & ChannelMask.G) == 0 || Math.Abs(pixels[p + 1] - reference.Item2) <= tolerance)
                   && ((channels & ChannelMask.B) == 0 || Math.Abs(pixels[p + 2] - reference.Item3) <= tolerance)
                   && ((channels & ChannelMask.A) == 0 || Math.Abs(pixels[p + 3] - reference.Item4) <= tolerance);
        }

        var region = new bool[width * height];
        if (contiguous)
            Spread(region, width, height, x, y, Matches);
        else
            Parallel.For(0, height, row =>
            {
                for (var column = 0; column < width; column++)
                    region[row * width + column] = Matches(row * width + column);
            });
        return Paint(painted, region, settings, mask, over);
    }

    /// <summary> Marks the matching texels four-connected to the seed, a row run at a time. </summary>
    private static void Spread(bool[] region, int width, int height, int x, int y, Func<int, bool> matches)
    {
        var pending = new Stack<(int X, int Y)>();
        pending.Push((x, y));
        while (pending.Count > 0)
        {
            var (sx, sy) = pending.Pop();
            var row = sy * width;
            if (region[row + sx] || !matches(row + sx))
                continue;
            var left = sx;
            while (left > 0 && !region[row + left - 1] && matches(row + left - 1))
                left--;
            var right = sx;
            while (right < width - 1 && !region[row + right + 1] && matches(row + right + 1))
                right++;
            for (var i = left; i <= right; i++)
                region[row + i] = true;
            foreach (var next in (ReadOnlySpan<int>)[sy - 1, sy + 1])
            {
                if (next < 0 || next >= height)
                    continue;
                // One seed per run of matching texels above and below.
                var inRun = false;
                for (var i = left; i <= right; i++)
                {
                    var open = !region[next * width + i] && matches(next * width + i);
                    if (open && !inRun)
                        pending.Push((i, next));
                    inRun = open;
                }
            }
        }
    }

    /// <summary> Keeps the tiles the region touches, then paints the region. </summary>
    private static PaintEdit Paint(RgbaImage painted, bool[] region, BrushSettings settings, byte[]? mask, bool over)
    {
        var (width, height) = (painted.Width, painted.Height);
        var tilesX = (width + PaintStroke.TileSize - 1) / PaintStroke.TileSize;
        var tilesY = (height + PaintStroke.TileSize - 1) / PaintStroke.TileSize;
        var touched = new bool[tilesX * tilesY];
        var dirty = PixelRect.Empty;
        for (var y = 0; y < height; y++)
        {
            int first = -1, last = -1;
            for (var x = 0; x < width; x++)
            {
                var texel = y * width + x;
                if (!region[texel] || mask != null && mask[texel] == 0)
                    continue;
                touched[y / PaintStroke.TileSize * tilesX + x / PaintStroke.TileSize] = true;
                if (first < 0)
                    first = x;
                last = x;
            }
            if (first >= 0)
                dirty = dirty.Union(new PixelRect(first, y, last - first + 1, 1));
        }
        var before = new Dictionary<int, byte[]>();
        for (var i = 0; i < touched.Length; i++)
            if (touched[i])
                before[PaintStroke.TileKey(i % tilesX, i / tilesX)] = PaintStroke.CopyTile(painted, i % tilesX, i / tilesX);

        var channels = settings.Channels;
        var colour = settings.Colour;
        var pixels = painted.Pixels;
        void Row(int y)
        {
            for (var x = dirty.X; x < dirty.Right; x++)
            {
                var texel = y * width + x;
                if (!region[texel])
                    continue;
                var weight = mask == null ? 1f : mask[texel] / 255f;
                if (weight <= 0)
                    continue;
                var p = texel * 4;
                if (over)
                {
                    PaintStroke.Over(pixels, p, (pixels[p], pixels[p + 1], pixels[p + 2], pixels[p + 3]), colour, weight, erase: false);
                    continue;
                }
                if ((channels & ChannelMask.R) != 0)
                    pixels[p] = Blend(pixels[p], colour.R, weight);
                if ((channels & ChannelMask.G) != 0)
                    pixels[p + 1] = Blend(pixels[p + 1], colour.G, weight);
                if ((channels & ChannelMask.B) != 0)
                    pixels[p + 2] = Blend(pixels[p + 2], colour.B, weight);
                if ((channels & ChannelMask.A) != 0)
                    pixels[p + 3] = Blend(pixels[p + 3], colour.A, weight);
            }
        }
        try
        {
            Parallel.For(dirty.Y, dirty.Bottom, Row);
            return new PaintEdit(before, EditHistory.AfterTiles(painted, before), dirty);
        }
        catch (Exception)
        {
            // The document isn't told of a failed fill, so none of it may stay.
            foreach (var (key, tile) in before)
                PaintStroke.WriteTile(painted, key, tile);
            throw;
        }
    }

    private static byte Blend(byte from, byte to, float weight) => (byte)MathF.Round(from + (to - from) * weight);
}
