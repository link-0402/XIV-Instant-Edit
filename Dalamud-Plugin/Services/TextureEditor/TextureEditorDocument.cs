using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// A texture open in the editor: its original pixels, a downscaled preview, the painted copy and the adjustment
/// stack. The stack runs on the painted copy once something was painted, on the original before that.
/// </summary>
internal sealed class TextureEditorDocument
{
    public const int PreviewEdge = 1024;

    private int savedRevision;
    private RgbaImage? basePreview;

    public TextureEditorDocument(RgbaImage original)
    {
        Original = original;
        Preview = TextureCompose.Downscale(original, PreviewEdge);
    }

    public RgbaImage Original { get; private set; }
    /// <summary> The original, downscaled: what Before shows. </summary>
    public RgbaImage Preview { get; private set; }
    /// <summary> The full-size painted copy of the original; null until the first paint. </summary>
    public RgbaImage? Painted { get; private set; }
    /// <summary> What the stack runs on: the painted copy, or the original. </summary>
    public RgbaImage Base => Painted ?? Original;
    /// <summary> <see cref="Base"/>, downscaled. </summary>
    public RgbaImage BasePreview => basePreview ?? Preview;
    public List<TextureAdjustment> Stack { get; } = [];
    public int Revision { get; private set; }
    public bool Dirty => Revision != savedRevision;

    public void Touch() => Revision++;

    public RgbaImage ComposePreview() => TextureCompose.Compose(BasePreview, Stack);

    /// <summary> A deep copy of the stack, safe to compose on a worker while the UI keeps editing. </summary>
    public IReadOnlyList<TextureAdjustment> Snapshot() => Stack.Select(adjustment => adjustment.Clone()).ToArray();

    public void ComposeFullInto(IReadOnlyList<TextureAdjustment> stack, RgbaImage output)
        => TextureCompose.ComposeInto(Base, stack, output);

    /// <summary> A texel of <see cref="Base"/>, under the adjustments: what the colour picker takes. </summary>
    public (byte R, byte G, byte B, byte A) BasePixel(int x, int y)
    {
        var image = Base;
        var i = (y * image.Width + x) * 4;
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]);
    }

    /// <summary> The painted copy, made from the original the first time. </summary>
    public RgbaImage BeginPaint()
    {
        if (Painted != null)
            return Painted;
        Painted = new RgbaImage(Original.Width, Original.Height, (byte[])Original.Pixels.Clone());
        // A texture that fits the preview is its own preview.
        basePreview = ReferenceEquals(Preview, Original) ? Painted : new RgbaImage(Preview.Width, Preview.Height, (byte[])Preview.Pixels.Clone());
        return Painted;
    }

    /// <summary> Paint changed <paramref name="rect"/> (full-size texels): the preview follows. The preview rect it updated. </summary>
    public PixelRect MarkPainted(PixelRect rect)
    {
        Touch();
        return RefreshPreview(rect);
    }

    /// <summary>
    /// The preview follows <paramref name="rect"/> of the painted copy, without a <see cref="Touch"/>: for a worker that owns the
    /// painted copy while it runs (a fill), whose result is then marked on the framework thread. The preview rect it updated.
    /// </summary>
    public PixelRect RefreshPreview(PixelRect rect)
    {
        if (Painted is null || basePreview is null || rect.IsEmpty)
            return PixelRect.Empty;
        if (ReferenceEquals(basePreview, Painted))
            return rect.Intersect(new PixelRect(0, 0, Painted.Width, Painted.Height));
        return TextureCompose.DownscaleRectInto(Painted, basePreview, rect);
    }

    public void Revert()
    {
        Stack.Clear();
        DropPaint();
        MarkClean();
    }

    public void ReplaceOriginal(RgbaImage saved)
    {
        Original = saved;
        Preview = TextureCompose.Downscale(saved, PreviewEdge);
        Stack.Clear();
        DropPaint();
        MarkClean();
    }

    private void DropPaint()
    {
        Painted = null;
        basePreview = null;
    }

    private void MarkClean() => savedRevision = ++Revision;
}
