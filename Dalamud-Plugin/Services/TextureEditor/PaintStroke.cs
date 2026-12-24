using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

[Flags]
internal enum ChannelMask
{
    None = 0,
    R = 1,
    G = 2,
    B = 4,
    A = 8,
    Rgb = R | G | B,
    All = Rgb | A,
}

internal enum PaintTool { Brush, Eraser }

/// <summary> A rectangle of texels; empty when a side is 0 or less. </summary>
internal readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public static readonly PixelRect Empty;

    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    /// <summary> Whether every texel of <paramref name="other"/> lies in this rect. </summary>
    public bool Covers(PixelRect other) => other.IsEmpty || other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;

    public static PixelRect FromBounds(int left, int top, int right, int bottom)
        => right <= left || bottom <= top ? Empty : new PixelRect(left, top, right - left, bottom - top);

    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty)
            return other;
        if (other.IsEmpty)
            return this;
        return FromBounds(Math.Min(X, other.X), Math.Min(Y, other.Y), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
    }

    public PixelRect Intersect(PixelRect other)
        => FromBounds(Math.Max(X, other.X), Math.Max(Y, other.Y), Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
}

/// <summary> The paint tools' shared settings. Size is in full-size texels; opacity and hardness run 0 to 1. </summary>
internal sealed class BrushSettings
{
    public const float MinSize = 1;
    public const float MaxSize = 512;

    public float Size { get; set; } = 32;
    public float Opacity { get; set; } = 1;
    public float Hardness { get; set; } = .7f;
    public (byte R, byte G, byte B, byte A) Colour { get; set; } = (255, 255, 255, 255);
    public ChannelMask Channels { get; set; } = ChannelMask.Rgb;

    public BrushSettings Clone() => (BrushSettings)MemberwiseClone();
}

/// <summary>
/// One brush or eraser stroke on the painted texture. Dabs land every quarter of the brush size along the mouse
/// path. Each texel keeps the most coverage any dab of the stroke gave it, so overlapping dabs don't build up past
/// the opacity: a texel is its value before the stroke moved toward the target by coverage x opacity x mask, in the
/// unlocked channels only. The brush's target is its colour, the eraser's the original texel. The texels as they
/// were before the stroke are kept per 64 x 64 tile, for undo and for that blend. On an overlay's layer
/// (<see cref="OnLayer"/>) the brush lays its colour over the texel instead and the eraser lowers its alpha, in every channel.
/// </summary>
internal sealed class PaintStroke
{
    public const int TileSize = 64;
    public const int MaxDabsPerMove = 256;
    // A dab this big paints its rows in parallel.
    private const int ParallelTexels = 16384;

    private readonly RgbaImage painted;
    private readonly RgbaImage original;
    private readonly BrushSettings settings;
    private readonly PaintTool tool;
    private readonly byte[]? mask;
    private readonly bool layer;
    private readonly Dictionary<int, byte[]> before = [];
    private readonly Dictionary<int, float[]> coverage = [];
    private (float X, float Y)? last;
    // How far the mouse went since the last dab.
    private float carry;
    private PixelRect dirty;

    /// <param name="painted">The texture the stroke paints into.</param>
    /// <param name="original">The texture as opened, which the eraser brings back.</param>
    /// <param name="mask">A weight per texel (0 to 255) where the stroke may paint; null paints everywhere.</param>
    public PaintStroke(RgbaImage painted, RgbaImage original, BrushSettings settings, PaintTool tool, byte[]? mask = null)
        : this(painted, original, settings, tool, mask, layer: false)
    {
    }

    /// <summary> A stroke on an overlay's layer, whose texels the brush covers and the eraser clears. </summary>
    public static PaintStroke OnLayer(RgbaImage layer, BrushSettings settings, PaintTool tool, byte[]? mask = null)
        => new(layer, layer, settings, tool, mask, layer: true);

    private PaintStroke(RgbaImage painted, RgbaImage original, BrushSettings settings, PaintTool tool, byte[]? mask, bool layer)
    {
        if (original.Width != painted.Width || original.Height != painted.Height)
            throw new ArgumentException("The original and the painted texture differ in size.", nameof(original));
        if (mask != null && mask.Length != painted.Width * painted.Height)
            throw new ArgumentException("The mask doesn't match the texture's size.", nameof(mask));
        this.painted = painted;
        this.original = original;
        this.settings = settings.Clone();
        this.tool = tool;
        this.mask = mask;
        this.layer = layer;
    }

    /// <summary> The texels each touched tile held before the stroke, by <see cref="TileKey"/>; edge tiles are cut to the texture. </summary>
    public IReadOnlyDictionary<int, byte[]> Before => before;

    /// <summary> The dabs the last <see cref="MoveTo"/> made. </summary>
    public int LastDabCount { get; private set; }

    public static int TileKey(int tileX, int tileY) => tileY << 16 | tileX;

    /// <summary> The texels changed since the last call. </summary>
    public PixelRect TakeDirty()
    {
        var taken = dirty;
        dirty = PixelRect.Empty;
        return taken;
    }

    /// <summary> Moves the stroke to a point in texels: the first point dabs, later ones dab along the way. </summary>
    public void MoveTo(float x, float y)
    {
        LastDabCount = 0;
        if (last is not { } from)
        {
            Dab(x, y);
            last = (x, y);
            carry = 0;
            return;
        }
        var dx = x - from.X;
        var dy = y - from.Y;
        var length = MathF.Sqrt(dx * dx + dy * dy);
        if (length <= 0)
            return;
        var spacing = MathF.Max(Size * .25f, .5f);
        if ((length + carry) / spacing > MaxDabsPerMove)
        {
            // Too far for the limit: even dabs that end on the point.
            for (var i = 1; i <= MaxDabsPerMove; i++)
                Dab(from.X + dx * i / MaxDabsPerMove, from.Y + dy * i / MaxDabsPerMove);
            carry = 0;
        }
        else
        {
            var along = spacing - carry;
            for (; along <= length; along += spacing)
                Dab(from.X + dx * along / length, from.Y + dy * along / length);
            carry = length - (along - spacing);
        }
        last = (x, y);
    }

    private float Size => Math.Clamp(settings.Size, BrushSettings.MinSize, BrushSettings.MaxSize);

    private void Dab(float cx, float cy)
    {
        LastDabCount++;
        // At least the texel the point is in, whose centre is at most 0.71 away.
        var radius = MathF.Max(Size / 2, .71f);
        var inner = radius * Math.Clamp(settings.Hardness, 0, 1);
        var (width, height) = (painted.Width, painted.Height);
        var rect = PixelRect.FromBounds((int)MathF.Floor(cx - radius - .5f), (int)MathF.Floor(cy - radius - .5f),
                (int)MathF.Ceiling(cx + radius - .5f), (int)MathF.Ceiling(cy + radius - .5f))
            .Intersect(new PixelRect(0, 0, width, height));
        if (rect.IsEmpty)
            return;
        // Tiles are kept and their coverage made before the rows run, so the rows only read the dictionaries.
        for (var ty = rect.Y / TileSize; ty <= (rect.Bottom - 1) / TileSize; ty++)
        for (var tx = rect.X / TileSize; tx <= (rect.Right - 1) / TileSize; tx++)
            Keep(tx, ty);
        dirty = dirty.Union(rect);

        var opacity = Math.Clamp(settings.Opacity, 0, 1);
        var channels = settings.Channels;
        var colour = settings.Colour;
        void Row(int y)
        {
            var ty = y / TileSize;
            var ly = y - ty * TileSize;
            var fy = y + .5f - cy;
            for (var x = rect.X; x < rect.Right; x++)
            {
                var fx = x + .5f - cx;
                var distance = MathF.Sqrt(fx * fx + fy * fy);
                if (distance >= radius)
                    continue;
                var weight = distance <= inner ? 1f : (radius - distance) / (radius - inner);
                var texel = y * width + x;
                if (mask != null)
                    weight *= mask[texel] / 255f;
                if (weight <= 0)
                    continue;
                var tx = x / TileSize;
                var key = TileKey(tx, ty);
                var cover = coverage[key];
                var tileWidth = Math.Min(TileSize, width - tx * TileSize);
                var local = ly * tileWidth + (x - tx * TileSize);
                if (weight <= cover[local])
                    continue;
                cover[local] = weight;
                var kept = before[key];
                var strength = weight * opacity;
                var p = texel * 4;
                var k = local * 4;
                if (layer)
                {
                    Over(painted.Pixels, p, (kept[k], kept[k + 1], kept[k + 2], kept[k + 3]), colour, strength, tool == PaintTool.Eraser);
                    continue;
                }
                if ((channels & ChannelMask.R) != 0)
                    painted.Pixels[p] = Blend(kept[k], tool == PaintTool.Eraser ? original.Pixels[p] : colour.R, strength);
                if ((channels & ChannelMask.G) != 0)
                    painted.Pixels[p + 1] = Blend(kept[k + 1], tool == PaintTool.Eraser ? original.Pixels[p + 1] : colour.G, strength);
                if ((channels & ChannelMask.B) != 0)
                    painted.Pixels[p + 2] = Blend(kept[k + 2], tool == PaintTool.Eraser ? original.Pixels[p + 2] : colour.B, strength);
                if ((channels & ChannelMask.A) != 0)
                    painted.Pixels[p + 3] = Blend(kept[k + 3], tool == PaintTool.Eraser ? original.Pixels[p + 3] : colour.A, strength);
            }
        }
        if (rect.Width * rect.Height >= ParallelTexels)
            Parallel.For(rect.Y, rect.Bottom, Row);
        else
            for (var y = rect.Y; y < rect.Bottom; y++)
                Row(y);
    }

    /// <summary> Keeps a tile's texels as they are now, the first time the stroke touches it. </summary>
    private void Keep(int tileX, int tileY)
    {
        var key = TileKey(tileX, tileY);
        if (before.ContainsKey(key))
            return;
        var bytes = CopyTile(painted, tileX, tileY);
        before[key] = bytes;
        coverage[key] = new float[bytes.Length / 4];
    }

    /// <summary> A tile's texels, row by row; an edge tile is cut to the image. </summary>
    internal static byte[] CopyTile(RgbaImage image, int tileX, int tileY)
    {
        var x0 = tileX * TileSize;
        var y0 = tileY * TileSize;
        var tileWidth = Math.Min(TileSize, image.Width - x0);
        var tileHeight = Math.Min(TileSize, image.Height - y0);
        var bytes = new byte[tileWidth * tileHeight * 4];
        for (var row = 0; row < tileHeight; row++)
            Buffer.BlockCopy(image.Pixels, ((y0 + row) * image.Width + x0) * 4, bytes, row * tileWidth * 4, tileWidth * 4);
        return bytes;
    }

    /// <summary> Puts a tile <see cref="CopyTile"/> took back, by its <see cref="TileKey"/>. </summary>
    internal static void WriteTile(RgbaImage image, int key, byte[] tile)
    {
        var rect = TileRect(key);
        var tileWidth = Math.Min(TileSize, image.Width - rect.X);
        var tileHeight = tile.Length / 4 / tileWidth;
        for (var row = 0; row < tileHeight; row++)
            Buffer.BlockCopy(tile, row * tileWidth * 4, image.Pixels, ((rect.Y + row) * image.Width + rect.X) * 4, tileWidth * 4);
    }

    /// <summary> The texels of a tile by its <see cref="TileKey"/>; an edge tile's isn't cut to the image. </summary>
    internal static PixelRect TileRect(int key) => new((key & 0xFFFF) * TileSize, (key >> 16) * TileSize, TileSize, TileSize);

    private static byte Blend(byte from, byte to, float strength) => (byte)MathF.Round(from + (to - from) * strength);

    /// <summary>
    /// Writes a layer texel at <paramref name="index"/>: <paramref name="from"/> with the colour laid over it at
    /// <paramref name="strength"/> (the colour's own alpha doesn't count: the brush's opacity is the strength), or with
    /// <paramref name="erase"/> its alpha lowered by <paramref name="strength"/>. Colour stays unpremultiplied; a texel left
    /// clear keeps its colour.
    /// </summary>
    internal static void Over(byte[] pixels, int index, (byte R, byte G, byte B, byte A) from, (byte R, byte G, byte B, byte A) colour, float strength,
        bool erase)
    {
        var alpha = from.A / 255f;
        if (erase)
        {
            (pixels[index], pixels[index + 1], pixels[index + 2]) = (from.R, from.G, from.B);
            pixels[index + 3] = (byte)MathF.Round(from.A * (1 - strength));
            return;
        }
        var cover = strength;
        var under = alpha * (1 - cover);
        var outAlpha = cover + under;
        if (outAlpha <= 0)
        {
            (pixels[index], pixels[index + 1], pixels[index + 2], pixels[index + 3]) = (from.R, from.G, from.B, 0);
            return;
        }
        pixels[index] = Mix(colour.R, from.R);
        pixels[index + 1] = Mix(colour.G, from.G);
        pixels[index + 2] = Mix(colour.B, from.B);
        pixels[index + 3] = (byte)MathF.Round(Math.Clamp(outAlpha, 0, 1) * 255);

        byte Mix(byte over, byte value) => (byte)MathF.Round(Math.Clamp((over * cover + value * under) / outAlpha, 0, 255));
    }
}
