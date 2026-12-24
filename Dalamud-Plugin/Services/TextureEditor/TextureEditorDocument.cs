using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// A texture open in the editor: its original pixels, a downscaled preview, the painted copy and the adjustment
/// stack. The stack runs on the painted copy once something was painted, on the original before that. A save leaves
/// all of them as they are, so every save starts from the original; <see cref="Saved"/> remembers what it saved.
/// </summary>
internal sealed class TextureEditorDocument
{
    public const int PreviewEdge = 1024;

    private RgbaImage? basePreview;

    /// <param name="stack">The layers of a texture that was saved with some, and <paramref name="painted"/> its painted copy.</param>
    public TextureEditorDocument(RgbaImage original, IReadOnlyList<TextureAdjustment>? stack = null, RgbaImage? painted = null)
    {
        Original = original;
        Preview = TextureCompose.Downscale(original, PreviewEdge);
        Stack.AddRange(stack ?? []);
        Painted = painted;
        basePreview = painted is null ? null : TextureCompose.Downscale(painted, PreviewEdge);
        Saved = new SavedState(Snapshot(), painted != null);
    }

    public RgbaImage Original { get; }
    /// <summary> The original, downscaled: what Before shows. </summary>
    public RgbaImage Preview { get; }
    /// <summary> The full-size painted copy of the original; null until the first paint. </summary>
    public RgbaImage? Painted { get; private set; }
    /// <summary> What the stack runs on: the painted copy, or the original. </summary>
    public RgbaImage Base => Painted ?? Original;
    /// <summary> <see cref="Base"/>, downscaled. </summary>
    public RgbaImage BasePreview => basePreview ?? Preview;
    public List<TextureAdjustment> Stack { get; } = [];
    public int Revision { get; private set; }
    /// <summary> The document as last saved, or as opened. </summary>
    public SavedState Saved { get; private set; }
    /// <summary> Something differs from the last save. A stroke or fill counts once the history has it. </summary>
    public bool Dirty => Saved.Differs(Stack);

    public void Touch() => Revision++;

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

    /// <summary> Back to the last save, or to the texture as opened. The history's steps don't fit the document any more. </summary>
    public void Revert()
    {
        Saved.Restore(this);
        if (!Saved.Painted)
        {
            Painted = null;
            basePreview = null;
        }
        Stack.Clear();
        Stack.AddRange(Saved.Stack.Select(adjustment => adjustment.Clone()));
        MarkSaved(Saved.Stack);
        Touch();
    }

    /// <summary> The texture was saved with <paramref name="stack"/> (a <see cref="Snapshot"/>) over the paint as it is now. </summary>
    public void MarkSaved(IReadOnlyList<TextureAdjustment> stack) => Saved = new SavedState(stack, Painted != null);
}
