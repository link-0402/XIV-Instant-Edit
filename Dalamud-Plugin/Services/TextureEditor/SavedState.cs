using InstantEdit.Services.Painter;

namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// A document as its last save (or its opening) left it, for Revert and for what counts as unsaved: a copy of the stack, and of
/// the texture and each overlay layer the tiles painted since, as they were at the save. Those tiles are the history's own
/// arrays, so nothing is copied here. What is unsaved goes by content: undoing back to the save leaves nothing to save.
/// </summary>
internal sealed class SavedState(IReadOnlyList<TextureAdjustment> stack, bool painted)
{
    // Tiles: as saved, every tile a step touched since. Changed: those that differ from it now.
    private sealed class Surface
    {
        public readonly Dictionary<int, byte[]> Tiles = [];
        public readonly HashSet<int> Changed = [];
    }

    private readonly Surface texture = new();
    private readonly Dictionary<OverlayLayer, Surface> layers = stack.OfType<OverlayAdjustment>().Select(card => card.Layer).Distinct()
        .ToDictionary(layer => layer, _ => new Surface());

    public IReadOnlyList<TextureAdjustment> Stack => stack;
    /// <summary> The document had a painted copy at the save. </summary>
    public bool Painted => painted;

    /// <summary>
    /// A paint step, its undo or its redo changed the tiles of the texture (or of <paramref name="layer"/>) from
    /// <paramref name="from"/> to <paramref name="to"/>. A layer the save didn't have is new as a whole and isn't followed.
    /// </summary>
    public void Follow(OverlayLayer? layer, IReadOnlyDictionary<int, byte[]> from, IReadOnlyDictionary<int, byte[]> to)
    {
        var surface = layer is null ? texture : layers.GetValueOrDefault(layer);
        if (surface is null)
            return;
        foreach (var (key, now) in to)
        {
            // The first change of a tile since the save: until now it was as saved.
            if (!surface.Tiles.TryGetValue(key, out var saved))
                surface.Tiles[key] = saved = from[key];
            if (ReferenceEquals(saved, now) || saved.AsSpan().SequenceEqual(now))
                surface.Changed.Remove(key);
            else
                surface.Changed.Add(key);
        }
    }

    public bool Differs(IReadOnlyList<TextureAdjustment> now)
        => texture.Changed.Count > 0 || layers.Values.Any(layer => layer.Changed.Count > 0) || !LayerCard.Same(stack, now);

    /// <summary> Puts the texels painted since the save back, on the painted copy if the save had one and on the saved overlay layers. </summary>
    public void Restore(TextureEditorDocument document)
    {
        if (painted && document.Painted is { } image)
            document.RefreshPreview(PutBack(image, texture));
        foreach (var (layer, surface) in layers)
            layer.RefreshPreview(PutBack(layer.Full, surface));
    }

    private static PixelRect PutBack(RgbaImage image, Surface surface)
    {
        var rect = PixelRect.Empty;
        foreach (var key in surface.Changed)
        {
            PaintStroke.WriteTile(image, key, surface.Tiles[key]);
            rect = rect.Union(PaintStroke.TileRect(key));
        }
        return rect;
    }
}
