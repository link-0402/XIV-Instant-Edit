using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

internal enum OverlayBlend { Normal, Multiply, Screen }

/// <summary> Where an overlay shows: as placed, on both sides of a mirrored texture, or flipped onto the other side only. </summary>
internal enum OverlayMirror { Off, Both, Other }

/// <summary>
/// How an overlay goes on the right half of a face texture (U 0.5 to 1), the left half left clear: the whole overlay, or only
/// its left half (a vanilla Au Ra female face overlay, whose face uses the left half of its texture). None covers the texture.
/// </summary>
internal enum FaceSideFit { None, Whole, LeftHalf }

/// <summary>
/// An overlay's pixels, placed on the texture: <see cref="Full"/> at the texture's size and <see cref="Preview"/> at the
/// document preview's (the same image when the texture fits the preview), downscaled with alpha premultiplied. Colour is
/// unpremultiplied. Overlay cards share one layer when they're copied for a compose or the history, so painting on it
/// reaches every copy.
/// </summary>
internal sealed class OverlayLayer
{
    // The overlay's aspect may be off a face side's by this share and still fit it.
    private const double FaceSideTolerance = 0.02;

    public OverlayLayer(string fileName, RgbaImage full, bool faceSide = false)
    {
        FileName = fileName;
        Full = full;
        Preview = TextureCompose.Downscale(full, TextureEditorDocument.PreviewEdge, premultiplied: true);
        FaceSide = faceSide;
    }

    public string FileName { get; }
    public RgbaImage Full { get; }
    public RgbaImage Preview { get; }
    /// <summary> Placed on the right half of a face texture, the left half left clear. </summary>
    public bool FaceSide { get; }
    /// <summary> What the layer's images hold, for the history's cap. </summary>
    public long Bytes => Full.Pixels.Length + (ReferenceEquals(Preview, Full) ? 0L : Preview.Pixels.Length);

    /// <summary> <see cref="Preview"/> follows <paramref name="rect"/> of <see cref="Full"/>. The preview rect it updated. </summary>
    public PixelRect RefreshPreview(PixelRect rect)
    {
        if (rect.IsEmpty)
            return PixelRect.Empty;
        if (ReferenceEquals(Preview, Full))
            return rect.Intersect(new PixelRect(0, 0, Full.Width, Full.Height));
        return TextureCompose.DownscaleRectInto(Full, Preview, rect, premultiplied: true);
    }

    /// <summary>
    /// The paint target after a stack undo or redo: <paramref name="target"/> while a card holds it; otherwise, when the card
    /// now at its place (<paramref name="index"/>) holds a layer the stack didn't have before the step (<paramref name="before"/>),
    /// the layer that step swapped in (Load another file undone or redone); otherwise null, the texture.
    /// </summary>
    public static OverlayLayer? FollowSwap(IReadOnlyList<TextureAdjustment> stack, OverlayLayer? target, int index, IReadOnlyCollection<OverlayLayer> before)
    {
        if (target is null || stack.Any(card => card is OverlayAdjustment overlay && overlay.Layer == target))
            return target;
        return index >= 0 && index < stack.Count && stack[index] is OverlayAdjustment swapped && !before.Contains(swapped.Layer) ? swapped.Layer : null;
    }

    /// <summary> What the colour picker takes from the layer: its texel as opaque, or null where the layer is clear. </summary>
    public (byte R, byte G, byte B, byte A)? Pick(int x, int y)
    {
        var i = (y * Full.Width + x) * 4;
        return Full.Pixels[i + 3] > 0 ? (Full.Pixels[i], Full.Pixels[i + 1], Full.Pixels[i + 2], 255) : null;
    }

    /// <summary>
    /// The overlay image placed on a texture <paramref name="width"/> × <paramref name="height"/>: stretched over all of it, or
    /// by <paramref name="fit"/> over its right half (U 0.5 to 1) with the left half clear.
    /// </summary>
    public static OverlayLayer Place(string fileName, RgbaImage image, int width, int height, FaceSideFit fit)
    {
        if (fit == FaceSideFit.None)
            return new OverlayLayer(fileName, Stretch(image, width, height));
        var source = fit == FaceSideFit.LeftHalf ? LeftHalf(image) : image;
        var half = width / 2;
        var right = Stretch(source, width - half, height);
        var full = new RgbaImage(width, height);
        for (var y = 0; y < height; y++)
            Buffer.BlockCopy(right.Pixels, y * right.Width * 4, full.Pixels, (y * width + half) * 4, right.Width * 4);
        return new OverlayLayer(fileName, full, faceSide: true);
    }

    /// <summary>
    /// How an overlay fits one side of a face; None when it covers the texture. The texture must be a face's.
    /// Whole: its sides don't share texels and the overlay is half as wide for its height as the texture (a normal face
    /// overlay on a face made asymmetric, which is twice as wide). LeftHalf: an Au Ra female face, whose face uses only the
    /// left half of the texture and whose split copy keeps its size, known to be split (Flip), and an overlay of the
    /// texture's shape (a vanilla-layout overlay, its face in its left half).
    /// </summary>
    public static FaceSideFit FaceFit(string texturePath, MirrorLayoutKind layout, int overlayWidth, int overlayHeight, int width, int height)
    {
        if (!IsFaceTexture(texturePath) || overlayWidth <= 0 || overlayHeight <= 0 || width <= 0 || height <= 0)
            return FaceSideFit.None;
        var share = (double)overlayWidth / overlayHeight / ((double)width / height);
        if (layout != MirrorLayoutKind.Shared && Math.Abs(share / 0.5 - 1) <= FaceSideTolerance)
            return FaceSideFit.Whole;
        if (layout == MirrorLayoutKind.Flip && IsAuRaFemaleFace(texturePath) && Math.Abs(share - 1) <= FaceSideTolerance)
            return FaceSideFit.LeftHalf;
        return FaceSideFit.None;
    }

    public static bool IsFaceTexture(string gamePath) => gamePath.Replace('\\', '/').Contains("/obj/face/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuRaFemaleFace(string gamePath)
        => IsFaceTexture(gamePath) && gamePath.Replace('\\', '/').Contains("/c1401/", StringComparison.OrdinalIgnoreCase);

    /// <summary> The left half of an image (at least one column). </summary>
    private static RgbaImage LeftHalf(RgbaImage image)
    {
        var width = Math.Max(1, image.Width / 2);
        var half = new RgbaImage(width, image.Height);
        for (var y = 0; y < image.Height; y++)
            Buffer.BlockCopy(image.Pixels, y * image.Width * 4, half.Pixels, y * width * 4, width * 4);
        return half;
    }

    /// <summary> A normal map by its file name, until its material says. </summary>
    public static bool IsNormalPath(string gamePath)
        => gamePath.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase) || gamePath.EndsWith("_norm.tex", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The image at the new size, resized with its alpha premultiplied, so clear texels don't bleed their colour into the edges
    /// of what they surround. Shrinking averages each block, growing is bicubic.
    /// </summary>
    public static RgbaImage Stretch(RgbaImage image, int width, int height)
    {
        if (image.Width == width && image.Height == height)
            return new RgbaImage(width, height, (byte[])image.Pixels.Clone());
        using var pixels = SixLabors.ImageSharp.Image.LoadPixelData<SixLabors.ImageSharp.PixelFormats.Rgba32>(image.Pixels, image.Width, image.Height);
        var sampler = width <= image.Width && height <= image.Height ? SixLabors.ImageSharp.Processing.KnownResamplers.Box
            : SixLabors.ImageSharp.Processing.KnownResamplers.Bicubic;
        SixLabors.ImageSharp.Processing.ProcessingExtensions.Mutate(pixels, x => SixLabors.ImageSharp.Processing.ResizeExtensions.Resize(x,
            new SixLabors.ImageSharp.Processing.ResizeOptions
            {
                Size = new SixLabors.ImageSharp.Size(width, height),
                Mode = SixLabors.ImageSharp.Processing.ResizeMode.Stretch,
                Sampler = sampler,
                PremultiplyAlpha = true,
            }));
        var result = new RgbaImage(width, height);
        pixels.CopyPixelDataTo(result.Pixels);
        return result;
    }
}

/// <summary>
/// An image laid over the texture as a step of the stack. Each texel takes the layer's texel (or its mirror across U 0.5)
/// in the channels <see cref="Paints"/> names, by the layer's alpha times <see cref="Opacity"/>, through the blend mode.
/// </summary>
internal sealed class OverlayAdjustment : TextureAdjustment
{
    public OverlayAdjustment(OverlayLayer layer) => Layer = layer;

    /// <summary> Shared with the card's copies; Load another file puts a new one in. </summary>
    public OverlayLayer Layer { get; set; }
    public float Opacity { get; set; } = 1;
    public OverlayBlend Blend { get; set; }
    public OverlayMirror Mirror { get; set; }
    public ChannelMask Paints { get; set; } = ChannelMask.Rgb;
    /// <summary> The texture is a normal map: a mirrored copy turns its red, as the tangent flips with U. </summary>
    public bool NormalMap { get; set; }
    /// <summary> The texture's two sides share texels, so the mirror is off whatever <see cref="Mirror"/> says. </summary>
    public bool MirrorShared { get; set; }
    public override string Name => "Overlay";

    /// <summary> The mirror the compose uses. </summary>
    public OverlayMirror ShownMirror => MirrorShared ? OverlayMirror.Off : Mirror;

    public override TextureAdjustment Clone() => (OverlayAdjustment)MemberwiseClone();

    // An overlay needs the texel's place; the compose always gives it.
    internal override void Apply(ref TexturePixel pixel) { }

    internal override void Apply(ref TexturePixel pixel, int x, int y, int width, int height)
    {
        var image = Layer.Preview.Width == width && Layer.Preview.Height == height ? Layer.Preview : Layer.Full;
        var mirror = ShownMirror;
        var source = mirror == OverlayMirror.Other ? default : Sample(image, x, y, width, height);
        if (mirror != OverlayMirror.Off)
        {
            var mirrored = Sample(image, width - 1 - x, y, width, height);
            if (NormalMap)
                mirrored.R = 1 - mirrored.R;
            // Where both sides overlap, at the centre line, the stronger one shows rather than both.
            if (mirror == OverlayMirror.Other || mirrored.A > source.A)
                source = mirrored;
        }
        var cover = source.A * Math.Clamp(Opacity, 0, 1);
        if (cover <= 0)
            return;
        if ((Paints & ChannelMask.R) != 0) pixel.R = Mix(pixel.R, source.R, cover);
        if ((Paints & ChannelMask.G) != 0) pixel.G = Mix(pixel.G, source.G, cover);
        if ((Paints & ChannelMask.B) != 0) pixel.B = Mix(pixel.B, source.B, cover);
        if ((Paints & ChannelMask.A) != 0) pixel.A = Mix(pixel.A, source.A, cover);
    }

    private float Mix(float value, float over, float cover)
    {
        var blended = Blend switch
        {
            OverlayBlend.Multiply => value * over,
            OverlayBlend.Screen => 1 - (1 - value) * (1 - over),
            _ => over,
        };
        return value + (blended - value) * cover;
    }

    /// <summary> The texel of <paramref name="image"/> at (x, y) of an image <paramref name="width"/> × <paramref name="height"/>, the nearest one when the sizes differ. </summary>
    private static TexturePixel Sample(RgbaImage image, int x, int y, int width, int height)
    {
        if (image.Width != width || image.Height != height)
        {
            x = Math.Min(image.Width - 1, (int)((long)x * image.Width / width));
            y = Math.Min(image.Height - 1, (int)((long)y * image.Height / height));
        }
        var i = (y * image.Width + x) * 4;
        var pixels = image.Pixels;
        return new TexturePixel { R = pixels[i] / 255f, G = pixels[i + 1] / 255f, B = pixels[i + 2] / 255f, A = pixels[i + 3] / 255f };
    }
}
