using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.TextureEditor;

namespace InstantEdit.Ui.TextureEditing;

/// <summary>
/// The paint tools: the tool column, the tool's settings, the "Only paint on" masks, and Undo and Redo over paint and
/// adjustments. A stroke paints on the framework thread one mouse move at a time; a fill runs on a worker, and every edit
/// waits for it. Each paint change calls <see cref="TextureEditorDocument.Touch"/>, so a live compose that read the texture
/// mid-change is dropped.
/// </summary>
internal sealed partial class TextureEditorWindow
{
    private enum EditorTool { Brush, Eraser, Picker, Fill }

    private static readonly (EditorTool Tool, FontAwesomeIcon Icon, string Label)[] ToolButtons =
    [
        (EditorTool.Brush, FontAwesomeIcon.PaintBrush, "Brush"),
        (EditorTool.Eraser, FontAwesomeIcon.Eraser, "Eraser"),
        (EditorTool.Picker, FontAwesomeIcon.EyeDropper, "Colour picker"),
        (EditorTool.Fill, FontAwesomeIcon.FillDrip, "Fill"),
    ];

    private static readonly (ChannelMask Channel, string Label)[] PaintChannels =
        [(ChannelMask.R, "R"), (ChannelMask.G, "G"), (ChannelMask.B, "B"), (ChannelMask.A, "A")];

    private const string ColourPopup = "##texture-editor-colour";
    private const int RowPairs = 16;

    // After and PreviewRect: the fill's undo tiles and the preview it refreshed, made on the worker so an 8K fill doesn't stall a frame.
    // Layer: the overlay layer it filled; null for the texture.
    private sealed record Filled(int Generation, PaintEdit Edit, IReadOnlyDictionary<int, byte[]> After, PixelRect PreviewRect, OverlayLayer? Layer);

    // Kept while the window is open, also from one texture to the next.
    private readonly BrushSettings brush = new();
    private readonly EditHistory history = new();
    private EditorTool tool = EditorTool.Brush;
    private float fillTolerance = 10;
    private bool fillContiguous = true;
    private PaintStroke? stroke;
    // The overlay layers the stroke and the fill paint on; null for the texture.
    private OverlayLayer? strokeLayer;
    private OverlayLayer? fillLayer;
    private PixelRect strokeDirty;
    private Vector2? strokeLast;
    private Task<Filled>? filling;
    // The stack before an adjustment edit not recorded yet: a slider still held records once it lets go.
    private IReadOnlyList<TextureAdjustment>? stackBefore;

    private bool CanEdit => TextureEditorStatus.CanEdit(saving != null, filling != null);
    private bool CanPaint => TextureEditorStatus.CanPaint(saving != null, filling != null, before, MaskPending,
        targetOff: document is { } doc && TargetCard(doc) is { Enabled: false });

    private Vector4 BrushColour
    {
        get => new(brush.Colour.R / 255f, brush.Colour.G / 255f, brush.Colour.B / 255f, brush.Colour.A / 255f);
        set => brush.Colour = (ToByte(value.X), ToByte(value.Y), ToByte(value.Z), ToByte(value.W));
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);

    // ---- Tool column ----

    private static float ToolColumnWidth => ImGui.GetFrameHeight() + Theme.Scaled(4);

    private void DrawToolColumn(Vector2 size)
    {
        using var column = ImRaii.Child("##tools", size, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!column.Success)
            return;
        var enabled = CanEdit && stroke == null;
        var draw = ImGui.GetWindowDrawList();
        foreach (var (value, icon, label) in ToolButtons)
        {
            if (Lu.IconButton($"##tool-{value}", icon, label, enabled))
                tool = value;
            if (tool == value)
                draw.AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImGui.GetColorU32(Theme.Accent), Theme.Scaled(3), ImDrawFlags.None,
                    Theme.Scaled(2));
        }
        ImGui.Spacing();
        var colour = BrushColour;
        using (ImRaii.Disabled(!enabled))
            if (ImGui.ColorButton("##colour", colour, ImGuiColorEditFlags.AlphaPreviewHalf, new Vector2(ImGui.GetFrameHeight())))
                ImGui.OpenPopup(ColourPopup);
        using var popup = ImRaii.Popup(ColourPopup);
        if (popup.Success && ImGui.ColorPicker4("##colour-picker", ref colour, ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf))
            BrushColour = colour;
    }

    // ---- Right column ----

    private void DrawSidePanel(TextureEditorDocument doc, Vector2 size)
    {
        using var panel = ImRaii.Child("##side-panel", size, false);
        if (!panel.Success)
            return;
        using (ImRaii.ItemWidth(ImGui.GetContentRegionAvail().X))
            DrawToolSettings(doc);
        ImGui.Spacing();
        DrawMaskPanel();
        ImGui.Spacing();
        DrawAdjustments(doc);
    }

    private void DrawToolSettings(TextureEditorDocument doc)
    {
        Lu.SectionHeader(ToolButtons.First(button => button.Tool == tool).Label);
        using var disabled = ImRaii.Disabled(!CanEdit || stroke != null);
        PaintOnRow(doc);
        var target = TargetCard(doc);
        if (tool != EditorTool.Eraser)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Label, "Colour");
            ImGui.SameLine(LabelWidth);
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(60), ImGui.CalcItemWidth() - LabelWidth));
            var colour = BrushColour;
            if (ImGui.ColorEdit4("##brush-colour", ref colour, ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf))
                BrushColour = colour;
        }
        if (tool is EditorTool.Brush or EditorTool.Eraser)
        {
            var size = brush.Size;
            if (SliderRow("Size", "##size", ref size, BrushSettings.MinSize, BrushSettings.MaxSize, "0"))
                brush.Size = MathF.Round(size);
            var opacity = brush.Opacity;
            if (SliderRow("Opacity", "##opacity", ref opacity, 0, 1, "0%"))
                brush.Opacity = opacity;
            var hardness = brush.Hardness;
            if (SliderRow("Hardness", "##hardness", ref hardness, 0, 1, "0%"))
                brush.Hardness = hardness;
        }
        if (tool == EditorTool.Fill)
        {
            SliderRow("Tolerance", "##tolerance", ref fillTolerance, 0, 100, "0");
            ImGui.Checkbox("Contiguous", ref fillContiguous);
        }
        if (tool == EditorTool.Picker)
            Lu.HintWrapped("Click the texture to take its colour.");
        // On an overlay, its card's Paints decide the channels.
        else if (target is null)
            ChannelsRow();
        if (target is { ShownMirror: OverlayMirror.Both })
            ImGui.TextColored(Theme.Muted, "Shows on both sides.");
    }

    /// <summary> The channels the tools paint; the others stay as they are. </summary>
    private void ChannelsRow()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Paints");
        ImGui.SameLine(LabelWidth);
        for (var i = 0; i < PaintChannels.Length; i++)
        {
            var (channel, label) = PaintChannels[i];
            if (i > 0)
                ImGui.SameLine(0, Theme.Scaled(4));
            var on = (brush.Channels & channel) != 0;
            if (Lu.ToggleButton($"{label}##paints-{label}", ref on))
                brush.Channels = on ? brush.Channels | channel : brush.Channels & ~channel;
        }
    }

    private void DrawMaskPanel()
    {
        Lu.SectionHeader("Only paint on");
        using var disabled = ImRaii.Disabled(!CanEdit || stroke != null);
        var reading = maskSourcesTask != null;
        var rowsHint = TextureEditorStatus.RowsMaskHint(maskInputsKnown, reading, RowsMaskAvailable);
        var uvHint = TextureEditorStatus.UvMaskHint(maskInputsKnown, reading, UvMaskAvailable);
        using (ImRaii.Disabled(rowsHint != null))
        {
            var on = rowsMaskOn && rowsHint == null;
            if (ImGui.Checkbox("Colorset rows", ref on))
                rowsMaskOn = on;
        }
        if (rowsHint != null && maskInputsKnown)
            Lu.HintWrapped(rowsHint);
        else if (rowsMaskOn && rowsHint == null)
            DrawRowPicker();
        using (ImRaii.Disabled(uvHint != null))
        {
            var on = uvMaskOn && uvHint == null;
            if (ImGui.Checkbox("This model's UVs", ref on))
                uvMaskOn = on;
        }
        if (uvHint != null)
            Lu.HintWrapped(uvHint);
        if (MaskFailed)
            ImGui.TextColored(Theme.Error, "Could not make the mask");
        else if (MaskPending && (rowsMaskOn || uvMaskOn))
            ImGui.TextColored(Theme.Muted, "Making the mask");
    }

    /// <summary> The 16 pairs, each split into its top row (A) and bottom row (B); a click picks or drops one row. </summary>
    private void DrawRowPicker()
    {
        var colours = maskSources?.RowColours;
        var spacing = Theme.Scaled(4);
        var width = (ImGui.GetContentRegionAvail().X - spacing * 7) / 8;
        var height = ImGui.GetFrameHeight() * 1.6f;
        var half = height / 2;
        var draw = ImGui.GetWindowDrawList();
        var dim = ImGui.GetColorU32(Theme.WithAlpha(Theme.PanelBg, 0.65f));
        for (var pair = 0; pair < RowPairs; pair++)
        {
            if (pair % 8 != 0)
                ImGui.SameLine(0, spacing);
            var position = ImGui.GetCursorScreenPos();
            var clicked = ImGui.InvisibleButton($"##rows-{pair}", new Vector2(width, height));
            var hovered = ImGui.IsItemHovered();
            var bottom = ImGui.GetMousePos().Y >= position.Y + half;
            var hoveredRow = pair * 2 + (bottom ? 1 : 0);
            if (clicked && !maskRows.Remove(hoveredRow))
                maskRows.Add(hoveredRow);
            for (var side = 0; side < 2; side++)
            {
                var row = pair * 2 + side;
                var top = position + new Vector2(0, half * side);
                var end = top + new Vector2(width, half);
                var colour = colours is { } known && row < known.Length
                    ? new Vector4(Math.Clamp(known[row].X, 0, 1), Math.Clamp(known[row].Y, 0, 1), Math.Clamp(known[row].Z, 0, 1), 1)
                    : Theme.Muted;
                draw.AddRectFilled(top, end, ImGui.GetColorU32(colour));
                if (!maskRows.Contains(row))
                    draw.AddRectFilled(top, end, dim);
            }
            draw.AddLine(position + new Vector2(0, half), position + new Vector2(width, half), ImGui.GetColorU32(new Vector4(0, 0, 0, .6f)), Theme.Scaled(1));
            for (var side = 0; side < 2; side++)
                if (maskRows.Contains(pair * 2 + side))
                {
                    var top = position + new Vector2(0, half * side);
                    draw.AddRect(top, top + new Vector2(width, half), ImGui.GetColorU32(Theme.Accent), Theme.Scaled(2), ImDrawFlags.None, 2);
                }
            if (hovered)
            {
                var top = position + new Vector2(0, bottom ? half : 0);
                draw.AddRect(top, top + new Vector2(width, half), ImGui.GetColorU32(Theme.Text), Theme.Scaled(2), ImDrawFlags.None, 1);
                ImGui.SetTooltip($"Row {pair + 1}{(bottom ? "B" : "A")}");
            }
            var number = (pair + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var text = ImGui.CalcTextSize(number);
            draw.AddRectFilled(position + new Vector2(2, 2), position + new Vector2(text.X + 6, text.Y + 2), ImGui.GetColorU32(new Vector4(0, 0, 0, .55f)),
                Theme.Scaled(2));
            draw.AddText(position + new Vector2(4, 2), ImGui.GetColorU32(Theme.Text), number);
        }
        if (maskRows.Count == 0)
            Lu.HintWrapped("Pick the rows to paint on.");
    }

    // ---- Canvas tools ----

    /// <summary> The tool's part of a canvas frame. <paramref name="texel"/> is the mouse in full-size texels, <paramref name="at"/> its texel. </summary>
    private void UseTool(TextureEditorDocument doc, Vector2 texel, (int X, int Y) at, bool overImage, bool pressed, bool active)
    {
        if (tool is EditorTool.Brush or EditorTool.Eraser)
        {
            if (pressed && overImage && stroke == null && CanPaint)
                BeginStroke(doc, texel);
            else if (stroke != null && active && ImGui.IsMouseDown(ImGuiMouseButton.Left))
                ContinueStroke(doc, texel);
            return;
        }
        if (!pressed || !overImage)
            return;
        if (tool == EditorTool.Picker && CanEdit)
            brush.Colour = TargetCard(doc)?.Layer.Pick(at.X, at.Y) ?? doc.BasePixel(at.X, at.Y);
        else if (tool == EditorTool.Fill && CanPaint)
            StartFill(doc, at.X, at.Y);
    }

    private void BeginStroke(TextureEditorDocument doc, Vector2 texel)
    {
        FlushStackStep(doc);
        var paintTool = tool == EditorTool.Eraser ? PaintTool.Eraser : PaintTool.Brush;
        strokeLayer = TargetCard(doc)?.Layer;
        stroke = strokeLayer is { } layer
            ? PaintStroke.OnLayer(layer.Full, brush, paintTool, paintMask)
            : new PaintStroke(doc.BeginPaint(), doc.Original, brush, paintTool, paintMask);
        strokeDirty = PixelRect.Empty;
        strokeLast = null;
        ContinueStroke(doc, texel);
    }

    private void ContinueStroke(TextureEditorDocument doc, Vector2 texel)
    {
        if (stroke is null || strokeLast == texel)
            return;
        strokeLast = texel;
        stroke.MoveTo(texel.X, texel.Y);
        var dirty = stroke.TakeDirty();
        if (dirty.IsEmpty)
            return;
        strokeDirty = strokeDirty.Union(dirty);
        if (strokeLayer is { } layer)
            LayerChanged(doc, layer, dirty);
        else
            PaintChanged(doc, dirty);
    }

    /// <summary> The mouse let go: the stroke becomes one undo step. </summary>
    private void EndStroke()
    {
        if (stroke is null)
            return;
        if (!strokeDirty.IsEmpty)
        {
            if (strokeLayer is { } layer)
                history.RecordPaint(layer.Full, stroke.Before, strokeDirty, layer);
            else if (document is { Painted: { } painted })
                history.RecordPaint(painted, stroke.Before, strokeDirty);
        }
        stroke = null;
        strokeLayer = null;
        strokeLast = null;
        strokeDirty = PixelRect.Empty;
    }

    private void StartFill(TextureEditorDocument doc, int x, int y)
    {
        FlushStackStep(doc);
        var layer = TargetCard(doc)?.Layer;
        var painted = layer?.Full ?? doc.BeginPaint();
        var settings = brush.Clone();
        var tolerance = TextureEditorStatus.FillTolerance((int)MathF.Round(fillTolerance));
        var contiguous = fillContiguous;
        var mask = paintMask;
        var started = generation;
        fillLayer = layer;
        // A live compose already reading the texture must not reach the character with half a fill; none starts until it's done.
        doc.Touch();
        filling = Task.Run(() =>
        {
            var edit = FloodFill.Run(painted, x, y, settings, tolerance, contiguous, mask, over: layer != null);
            // Nothing else writes the painted copy, the layer or their previews while the fill runs.
            var previewRect = layer?.RefreshPreview(edit.Dirty) ?? doc.RefreshPreview(edit.Dirty);
            return new Filled(started, edit, EditHistory.AfterTiles(painted, edit.Before), previewRect, layer);
        });
    }

    private void PollFill()
    {
        if (filling is not { IsCompleted: true } done)
            return;
        filling = null;
        var layer = fillLayer;
        fillLayer = null;
        if (document is not { } doc || layer is null && doc.Painted is null)
            return;
        if (!done.IsCompletedSuccessfully)
        {
            var error = done.Exception?.GetBaseException();
            log.Warning(error!, "The Texture Editor could not fill.");
            Say(Theme.Error, $"Could not fill: {error?.Message}");
            // It may have stopped partway: the canvas and the character show the texture as it is now.
            var whole = new PixelRect(0, 0, doc.Original.Width, doc.Original.Height);
            if (layer != null)
            {
                layer.RefreshPreview(whole);
                doc.Touch();
                RecomposePreview();
                schedule.Changed(Environment.TickCount64);
            }
            else
            {
                PaintChanged(doc, whole);
                cropStale = true;
            }
            return;
        }
        if (done.Result.Generation != generation)
            return;
        if (done.Result.Edit.Dirty.IsEmpty)
        {
            // The fill dropped a live update when it started.
            schedule.Changed(Environment.TickCount64);
            return;
        }
        history.RecordPaint(done.Result.Edit.Before, done.Result.After, done.Result.Edit.Dirty, layer);
        doc.Touch();
        ShowPaint(doc, done.Result.Edit.Dirty, done.Result.PreviewRect, layer != null && ShowsMirrored(doc, layer));
    }

    // ---- Undo and redo ----

    private bool CanUndo => TextureEditorStatus.CanStep(history.CanUndo, saving != null, filling != null, stroke != null);
    private bool CanRedo => TextureEditorStatus.CanStep(history.CanRedo, saving != null, filling != null, stroke != null);

    private void DrawUndoButtons()
    {
        if (Lu.IconButton("##undo", FontAwesomeIcon.Undo, "Undo", CanUndo))
            StepHistory(undo: true);
        ImGui.SameLine(0, Theme.Scaled(4));
        if (Lu.IconButton("##redo", FontAwesomeIcon.Redo, "Redo", CanRedo))
            StepHistory(undo: false);
    }

    private void StepHistory(bool undo)
    {
        if (document is not { } doc || !(undo ? CanUndo : CanRedo))
            return;
        FlushStackStep(doc);
        // Where the paint target's card sits, and the layers the stack holds, so the target can follow Load another file undone.
        var targetIndex = TargetCard(doc) is { } card ? doc.Stack.IndexOf(card) : -1;
        var layersBefore = doc.Stack.OfType<OverlayAdjustment>().Select(overlay => overlay.Layer).ToList();
        if ((undo ? history.Undo(doc) : history.Redo(doc)) is not { } result)
            return;
        if (result.Stack)
        {
            paintTarget = OverlayLayer.FollowSwap(doc.Stack, paintTarget, targetIndex, layersBefore);
            // The history's copies of the cards may be from before the texture's verdicts arrived.
            SyncOverlays(doc);
            RecomposePreview();
        }
        else
        {
            RecomposePreviewRect(result.PreviewRect);
            cropStale = true;
        }
        schedule.Changed(Environment.TickCount64);
    }

    /// <summary> Ctrl+Z undoes, Ctrl+Y and Ctrl+Shift+Z redo, while the editor has the focus and nothing is held or typed. </summary>
    private void HandleShortcuts()
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        keys.Claim();
        if (ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        if (keys.Ctrl && keys.Pressed(ImGuiKey.Z, VirtualKey.Z, ctrl: true))
            StepHistory(undo: !keys.Shift);
        else if (keys.Ctrl && keys.Pressed(ImGuiKey.Y, VirtualKey.Y, ctrl: true))
            StepHistory(undo: false);
    }

    /// <summary> Records an adjustment edit still waiting for its slider to let go. </summary>
    private void FlushStackStep(TextureEditorDocument doc)
    {
        if (stackBefore is not { } beforeEdit)
            return;
        stackBefore = null;
        history.RecordStack(beforeEdit, doc.Stack);
    }

    /// <summary> Forgets the paint state and the history: after a save, a revert or a close. </summary>
    private void DropEdits()
    {
        stroke = null;
        strokeLayer = null;
        strokeLast = null;
        strokeDirty = PixelRect.Empty;
        filling = null;
        fillLayer = null;
        stackBefore = null;
        history.Clear();
    }
}
