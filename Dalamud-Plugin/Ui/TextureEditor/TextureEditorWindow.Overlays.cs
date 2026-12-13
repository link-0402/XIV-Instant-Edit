using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.TextureEditor;

namespace InstantEdit.Ui.TextureEditing;

/// <summary>
/// Overlays: image files laid over the texture as cards of the stack. A picked file is read and placed at the texture's size
/// on a worker, and its card and undo step are added once its pixels are ready. "Paint on" points the paint tools at an
/// overlay's layer instead of the texture.
/// </summary>
internal sealed partial class TextureEditorWindow
{
    private const string OverlayFilter = "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}";

    // Replaces: the layer of the card Load another file was used on; null adds a card.
    private sealed record OverlayRead(int Generation, OverlayLayer Layer, OverlayLayer? Replaces);

    private static readonly (OverlayBlend Value, string Label)[] Blends =
        [(OverlayBlend.Normal, "Normal"), (OverlayBlend.Multiply, "Multiply"), (OverlayBlend.Screen, "Screen")];

    private static readonly (OverlayMirror Value, string Label)[] Mirrors =
        [(OverlayMirror.Off, "Off"), (OverlayMirror.Both, "Both sides"), (OverlayMirror.Other, "Other side")];

    private Task<OverlayRead>? overlayReading;
    private string overlayReadingName = string.Empty;
    // What the file dialog picked, in which open, for which card; the dialog calls back outside the window.
    private (int Generation, string File, OverlayLayer? Replaces)? overlayPicked;
    private string? lastOverlayFolder;
    // The layer the paint tools work on; null paints the texture. A layer, not a card: undo puts copies of the cards back.
    private OverlayLayer? paintTarget;
    // What the overlay cards need to know about the texture: whether it is a normal map, and how its model lays out its sides.
    private bool textureIsNormal;
    private MirrorLayoutKind mirrorLayout;

    private void PickOverlay(OverlayLayer? replaces)
    {
        var start = lastOverlayFolder is { } folder && Directory.Exists(folder) ? folder : null;
        var picked = generation;
        if (start != null)
            LocalWidgets.Dialogs.OpenFileDialog("Overlay image", OverlayFilter, (ok, files) =>
            {
                if (ok && files.Count > 0)
                    overlayPicked = (picked, files[0], replaces);
            }, 1, start, false);
        else
            LocalWidgets.Dialogs.OpenFileDialog("Overlay image", OverlayFilter, (ok, file) =>
            {
                if (ok)
                    overlayPicked = (picked, file, replaces);
            });
    }

    /// <summary> Every frame: starts reading a picked file, adds a read overlay, and lets go of a paint target whose card is gone. </summary>
    private void PumpOverlays(TextureEditorDocument doc)
    {
        if (overlayPicked is { } pick)
        {
            overlayPicked = null;
            // A file for a card that left the stack (deleted, undone, Revert or Save) is dropped.
            if (pick.Generation == generation && overlayReading == null && session is { } id && request is { } open && Holds(doc, pick.Replaces))
                ReadOverlay(doc, id, open.GamePath, pick.File, pick.Replaces);
        }
        // A stroke, a fill or a save under way finishes first: a fill reads the canvas's images on a worker, and a save clears the stack.
        if (overlayReading is { IsCompleted: true } done && stroke == null && filling == null && saving == null)
        {
            overlayReading = null;
            if (!done.IsCompletedSuccessfully)
            {
                var error = done.Exception?.GetBaseException();
                if (error is not OperationCanceledException)
                {
                    log.Warning(error!, "The Texture Editor could not read an overlay.");
                    Say(Theme.Error, $"Could not read {overlayReadingName}: {error?.Message}");
                }
            }
            else if (done.Result.Generation == generation && Holds(doc, done.Result.Replaces))
                PlaceOverlay(doc, done.Result);
        }
        if (paintTarget != null && TargetCard(doc) == null)
            paintTarget = null;
    }

    private void ReadOverlay(TextureEditorDocument doc, Guid id, string texturePath, string file, OverlayLayer? replaces)
    {
        lastOverlayFolder = Path.GetDirectoryName(file) ?? lastOverlayFolder;
        var name = Path.GetFileName(file);
        overlayReadingName = name;
        var started = generation;
        var (width, height) = (doc.Original.Width, doc.Original.Height);
        var layout = mirrorLayout;
        var sources = maskSourcesTask;
        overlayReading = Task.Run(async () =>
        {
            var image = await textures.ReadOverlayAsync(id, file, CancellationToken.None).ConfigureAwait(false);
            // The model's layout may still be on its way: the face-side fit waits for it.
            if (sources != null)
            {
                try
                {
                    layout = (await sources.ConfigureAwait(false)).Mirror;
                }
                catch (Exception) { /* Logged where the sources are polled; the layout stays as it was. */ }
            }
            var fit = OverlayLayer.FaceFit(texturePath, layout, image.Width, image.Height, width, height);
            return new OverlayRead(started, OverlayLayer.Place(name, image, width, height, fit), replaces);
        });
    }

    /// <summary> Whether a card still holds <paramref name="layer"/>; true for a new card (null). </summary>
    private static bool Holds(TextureEditorDocument doc, OverlayLayer? layer)
        => layer is null || doc.Stack.OfType<OverlayAdjustment>().Any(card => card.Layer == layer);

    /// <summary> A read overlay becomes a card, or the new layer of the card it replaces: one stack edit. </summary>
    private void PlaceOverlay(TextureEditorDocument doc, OverlayRead read)
    {
        FlushStackStep(doc);
        var before = doc.Snapshot();
        if (read.Replaces is { } old)
        {
            // Holds checked the card is still there.
            var replaced = doc.Stack.OfType<OverlayAdjustment>().First(card => card.Layer == old);
            replaced.Layer = read.Layer;
            if (paintTarget == old)
                paintTarget = read.Layer;
        }
        else
            // The right side of a face is the one both sides showed before it was split: it shows on the left too.
            doc.Stack.Add(new OverlayAdjustment(read.Layer) { Mirror = read.Layer.FaceSide ? OverlayMirror.Both : OverlayMirror.Off });
        SyncOverlays(doc);
        history.RecordStack(before, doc.Stack);
        doc.Touch();
        schedule.Changed(Environment.TickCount64);
        RecomposePreview();
    }

    /// <summary> Gives every overlay card what it knows about the texture now; true when one changed. History copies need it again. </summary>
    private bool SyncOverlays(TextureEditorDocument doc)
    {
        var shared = mirrorLayout == MirrorLayoutKind.Shared;
        var changed = false;
        foreach (var card in doc.Stack.OfType<OverlayAdjustment>())
        {
            changed |= card.NormalMap != textureIsNormal || card.MirrorShared != shared;
            card.NormalMap = textureIsNormal;
            card.MirrorShared = shared;
        }
        return changed;
    }

    /// <summary> The card whose layer the tools paint on; null for the texture. </summary>
    private OverlayAdjustment? TargetCard(TextureEditorDocument doc)
        => paintTarget is { } layer ? doc.Stack.OfType<OverlayAdjustment>().FirstOrDefault(card => card.Layer == layer) : null;

    /// <summary> Whether a card shows <paramref name="layer"/> mirrored, so its paint also changes the other side. </summary>
    private static bool ShowsMirrored(TextureEditorDocument doc, OverlayLayer layer)
        => doc.Stack.OfType<OverlayAdjustment>().Any(card => card.Layer == layer && card.ShownMirror != OverlayMirror.Off);

    /// <summary> Paint changed these texels of an overlay's layer: the canvas shows it at once, mirrored copies included. </summary>
    private void LayerChanged(TextureEditorDocument doc, OverlayLayer layer, PixelRect dirty)
    {
        doc.Touch();
        ShowPaint(doc, dirty, layer.RefreshPreview(dirty), ShowsMirrored(doc, layer));
    }

    // ---- Tool settings ----

    /// <summary> The texture or an overlay to paint on; only while the stack has an overlay. </summary>
    private void PaintOnRow(TextureEditorDocument doc)
    {
        var overlays = doc.Stack.OfType<OverlayAdjustment>().ToList();
        if (overlays.Count == 0)
            return;
        var labels = TextureEditorStatus.PaintTargets(overlays.Select(card => card.Layer.FileName).ToList());
        var current = paintTarget is null ? 0 : overlays.FindIndex(card => card.Layer == paintTarget) + 1;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Paint on");
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(60), ImGui.CalcItemWidth() - LabelWidth));
        var picked = current;
        using (var combo = ImRaii.Combo("##paint-on", labels[current]))
        {
            if (combo.Success)
            {
                for (var i = 0; i < labels.Count; i++)
                    if (ImGui.Selectable(labels[i], i == current))
                        picked = i;
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                picked = LinkUi.ComboWheel.Pick(Enumerable.Range(0, labels.Count).ToList(), current, steps);
        }
        if (picked != current)
            paintTarget = picked == 0 ? null : overlays[picked - 1].Layer;
    }

    // ---- Card ----

    private void OverlayRows(OverlayAdjustment card)
    {
        var style = ImGui.GetStyle();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "File");
        ImGui.SameLine(LabelWidth);
        var buttonX = ImGui.CalcItemWidth() - ImGui.GetFrameHeight();
        var start = ImGui.GetCursorScreenPos();
        // A long name is cut short at the button.
        ImGui.PushClipRect(start, start + new Vector2(Math.Max(0, buttonX - LabelWidth - style.ItemSpacing.X), ImGui.GetFrameHeight()), true);
        ImGui.TextUnformatted(card.Layer.FileName);
        ImGui.PopClipRect();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(card.Layer.FileName);
        ImGui.SameLine(buttonX);
        if (Lu.IconButton("##overlay-file", FontAwesomeIcon.FolderOpen, "Load another file", overlayReading == null))
            PickOverlay(card.Layer);
        if (card.Layer.FaceSide)
            Lu.HintWrapped("Fits the right side of the face.");

        var opacity = card.Opacity;
        if (SliderRow("Opacity", "##overlay-opacity", ref opacity, 0, 1, "0%")) { card.Opacity = opacity; Changed(); }
        var blend = card.Blend;
        if (ComboRow("Blend", "##blend", ref blend, Blends)) { card.Blend = blend; Changed(); }

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Mirror");
        ImGui.SameLine(LabelWidth);
        using (ImRaii.Disabled(card.MirrorShared))
            for (var i = 0; i < Mirrors.Length; i++)
            {
                var (value, label) = Mirrors[i];
                if (i > 0)
                    ImGui.SameLine(0, Theme.Scaled(4));
                var on = card.Mirror == value;
                if (Lu.ToggleButton($"{label}##mirror-{value}", ref on) && card.Mirror != value)
                {
                    card.Mirror = value;
                    Changed();
                }
            }
        if (card.MirrorShared)
            Lu.HintWrapped("Both sides share this texture.");

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Paints");
        ImGui.SameLine(LabelWidth);
        for (var i = 0; i < PaintChannels.Length; i++)
        {
            var (channel, label) = PaintChannels[i];
            if (i > 0)
                ImGui.SameLine(0, Theme.Scaled(4));
            var on = (card.Paints & channel) != 0;
            if (Lu.ToggleButton($"{label}##overlay-paints-{label}", ref on))
            {
                card.Paints = on ? card.Paints | channel : card.Paints & ~channel;
                Changed();
            }
        }
    }
}
