using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// What an undo or redo changed: the adjustment stack or an overlay's layer (<paramref name="Stack"/>: the whole canvas composes
/// again), or painted texels whose preview rect it updated.
/// </summary>
internal sealed record HistoryResult(bool Stack, PixelRect PreviewRect);

/// <summary>
/// The Texture Editor's undo and redo: paint steps keep the tiles a stroke or fill touched before and after it,
/// on the painted texture or on an overlay's layer, and stack steps keep copies of the adjustment stack before and
/// after an edit. Past the byte cap the oldest steps drop; the newest step always stays. It stays over a save; Revert clears
/// it. Every paint step, undo and redo tells the document's saved state which tiles it changed.
/// </summary>
internal sealed class EditHistory(long cap = EditHistory.DefaultCap)
{
    public const long DefaultCap = 512L * 1024 * 1024;

    private abstract record Step(long Bytes);

    // Layer: the overlay layer the step painted; null for the painted texture.
    private sealed record PaintStep(IReadOnlyDictionary<int, byte[]> Before, IReadOnlyDictionary<int, byte[]> After, PixelRect Dirty, long Bytes,
        OverlayLayer? Layer) : Step(Bytes);

    private sealed record StackStep(TextureAdjustment[] Before, TextureAdjustment[] After) : Step(StackBytes(Before, After));

    /// <summary>
    /// A stack step's size: a little per card, and the images of every overlay layer only one side holds (an overlay added,
    /// deleted or loaded again), which the step alone may keep alive.
    /// </summary>
    private static long StackBytes(TextureAdjustment[] before, TextureAdjustment[] after)
    {
        var bytes = 64L * (before.Length + after.Length);
        var earlier = before.OfType<OverlayAdjustment>().Select(card => card.Layer).ToHashSet();
        var later = after.OfType<OverlayAdjustment>().Select(card => card.Layer).ToHashSet();
        foreach (var layer in earlier)
            if (!later.Contains(layer))
                bytes += layer.Bytes;
        foreach (var layer in later)
            if (!earlier.Contains(layer))
                bytes += layer.Bytes;
        return bytes;
    }

    private readonly LinkedList<Step> undo = [];
    private readonly Stack<Step> redo = [];

    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    /// <summary> What the kept steps hold, both directions. </summary>
    public long Bytes { get; private set; }

    /// <summary>
    /// A stroke or fill that changed <paramref name="dirty"/> of the document's painted copy, or of <paramref name="layer"/>: its
    /// tiles before, and after as they are now.
    /// </summary>
    public void RecordPaint(TextureEditorDocument document, IReadOnlyDictionary<int, byte[]> before, PixelRect dirty, OverlayLayer? layer = null)
        => RecordPaint(document, before, AfterTiles(layer?.Full ?? document.Base, before), dirty, layer);

    /// <summary> A paint step whose after-tiles were copied already (by <see cref="AfterTiles"/>, on the worker that painted). </summary>
    public void RecordPaint(TextureEditorDocument document, IReadOnlyDictionary<int, byte[]> before, IReadOnlyDictionary<int, byte[]> after, PixelRect dirty,
        OverlayLayer? layer = null)
    {
        if (before.Count == 0)
            return;
        document.Saved.Follow(layer, before, after);
        long bytes = 0;
        foreach (var tile in before.Values)
            bytes += tile.Length * 2L;
        Push(new PaintStep(before, after, dirty, bytes, layer));
    }

    /// <summary> The tiles <paramref name="before"/> holds, as <paramref name="painted"/> holds them now. </summary>
    public static IReadOnlyDictionary<int, byte[]> AfterTiles(RgbaImage painted, IReadOnlyDictionary<int, byte[]> before)
    {
        var after = new Dictionary<int, byte[]>(before.Count);
        foreach (var key in before.Keys)
            after[key] = PaintStroke.CopyTile(painted, key & 0xFFFF, key >> 16);
        return after;
    }

    /// <summary> An adjustment edit: the stack before and after it (copied here, so later edits don't reach them). </summary>
    public void RecordStack(IReadOnlyList<TextureAdjustment> before, IReadOnlyList<TextureAdjustment> after)
        => Push(new StackStep(Copy(before), Copy(after)));

    public HistoryResult? Undo(TextureEditorDocument document)
    {
        if (undo.Last is not { } last)
            return null;
        undo.RemoveLast();
        redo.Push(last.Value);
        return Apply(document, last.Value, forward: false);
    }

    public HistoryResult? Redo(TextureEditorDocument document)
    {
        if (!redo.TryPop(out var step))
            return null;
        undo.AddLast(step);
        return Apply(document, step, forward: true);
    }

    public void Clear()
    {
        undo.Clear();
        redo.Clear();
        Bytes = 0;
    }

    private void Push(Step step)
    {
        foreach (var dropped in redo)
            Bytes -= dropped.Bytes;
        redo.Clear();
        undo.AddLast(step);
        Bytes += step.Bytes;
        while (Bytes > cap && undo.Count > 1)
        {
            Bytes -= undo.First!.Value.Bytes;
            undo.RemoveFirst();
        }
    }

    private static HistoryResult Apply(TextureEditorDocument document, Step step, bool forward)
    {
        switch (step)
        {
            case PaintStep { Layer: { } layer } paint:
                // A layer's texels change what the whole stack shows, mirrored copies included: the canvas composes again.
                Write(document, paint, layer.Full, forward);
                layer.RefreshPreview(paint.Dirty);
                document.Touch();
                return new HistoryResult(true, PixelRect.Empty);
            case PaintStep paint:
                Write(document, paint, document.BeginPaint(), forward);
                return new HistoryResult(false, document.MarkPainted(paint.Dirty));
            case StackStep stack:
                document.Stack.Clear();
                document.Stack.AddRange(Copy(forward ? stack.After : stack.Before));
                document.Touch();
                return new HistoryResult(true, PixelRect.Empty);
            default:
                throw new InvalidOperationException($"Unknown history step {step.GetType().Name}.");
        }
    }

    private static void Write(TextureEditorDocument document, PaintStep paint, RgbaImage image, bool forward)
    {
        var (from, to) = forward ? (paint.Before, paint.After) : (paint.After, paint.Before);
        foreach (var (key, tile) in to)
            PaintStroke.WriteTile(image, key, tile);
        document.Saved.Follow(paint.Layer, from, to);
    }

    private static TextureAdjustment[] Copy(IReadOnlyList<TextureAdjustment> stack) => stack.Select(adjustment => adjustment.Clone()).ToArray();
}
