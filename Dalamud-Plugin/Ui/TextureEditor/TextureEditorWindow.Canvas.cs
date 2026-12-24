using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Painter;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui.TextureEditing;

/// <summary>
/// The canvas: the composed preview (or the original, with Before) in the chosen channel view, over a
/// checkerboard for RGBA, with wheel zoom, middle-drag pan, a full-size pixel readout and the paint tools on
/// the left button. Zoomed in past the preview, the visible area is shown again at full resolution (a crop of
/// at most 1024 x 1024 texels). The UV lines are one overlay image, made once per open. GPU images are made
/// again only when what they show changes, one upload at a time each.
/// </summary>
internal sealed partial class TextureEditorWindow
{
    private enum CanvasView { Rgba, Rgb, R, G, B, A }

    private static readonly (CanvasView View, string Label)[] Views =
        [(CanvasView.Rgba, "RGBA"), (CanvasView.Rgb, "RGB"), (CanvasView.R, "R"), (CanvasView.G, "G"), (CanvasView.B, "B"), (CanvasView.A, "A")];

    private const float MinZoom = 0.1f;
    private const float MaxZoom = 32f;
    private const int CropEdge = 1024;

    private CanvasView view = CanvasView.Rgba;
    private bool before;
    private float zoom = 1;
    private Vector2 pan;
    // The stack over the preview; its own buffer, since the preview can be the original itself.
    private RgbaImage? composedPreview;
    private bool canvasStale;
    private Task<IDalamudTextureWrap>? canvasUpload;
    private int canvasGeneration;
    private IDalamudTextureWrap? canvasWrap;

    // The full-resolution crop: composed on the framework thread, uploaded like the canvas.
    private sealed record CropShown(PixelRect Rect, bool Before);
    private RgbaImage? crop;
    private CropShown cropFor = new(PixelRect.Empty, false);
    private bool cropStale;
    private bool cropUploadStale;
    private Task<IDalamudTextureWrap>? cropUpload;
    private CropShown cropUploadFor = new(PixelRect.Empty, false);
    private int cropGeneration;
    private IDalamudTextureWrap? cropWrap;
    private CropShown cropWrapFor = new(PixelRect.Empty, false);

    private bool uvLinesOn;
    private bool uvLinesMade;
    private Task<IDalamudTextureWrap?>? uvLinesUpload;
    private int uvLinesGeneration;
    private IDalamudTextureWrap? uvLinesWrap;

    private void ResetView()
    {
        zoom = 1;
        pan = Vector2.Zero;
        before = false;
    }

    /// <summary> Runs the stack over the whole preview now; framework thread. </summary>
    private void RecomposePreview()
    {
        if (document is not { } doc)
            return;
        var source = doc.BasePreview;
        if (composedPreview is null || composedPreview.Width != source.Width || composedPreview.Height != source.Height)
            composedPreview = new RgbaImage(source.Width, source.Height);
        TextureCompose.ComposeInto(source, doc.Stack, composedPreview);
        canvasStale = true;
        cropStale = true;
    }

    /// <summary> Runs the stack over the preview texels paint changed; framework thread. </summary>
    private void RecomposePreviewRect(PixelRect previewRect)
    {
        if (document is not { } doc || previewRect.IsEmpty)
            return;
        var source = doc.BasePreview;
        if (composedPreview is null || composedPreview.Width != source.Width || composedPreview.Height != source.Height)
        {
            RecomposePreview();
            return;
        }
        TextureCompose.ComposeRectInto(source, doc.Stack, composedPreview, previewRect);
        canvasStale = true;
    }

    /// <summary> Paint changed these full-size texels: the canvas shows it at once, the character a second after the last change. </summary>
    private void PaintChanged(TextureEditorDocument doc, PixelRect dirty) => ShowPaint(doc, dirty, doc.MarkPainted(dirty));

    /// <summary>
    /// As <see cref="PaintChanged"/>, for paint whose preview a worker refreshed already (<paramref name="previewRect"/>). With
    /// <paramref name="mirrored"/> (an overlay's layer shown on the other side too) the texels mirrored across U 0.5 compose again as well.
    /// </summary>
    private void ShowPaint(TextureEditorDocument doc, PixelRect dirty, PixelRect previewRect, bool mirrored = false)
    {
        RecomposePreviewRect(previewRect);
        if (mirrored)
            RecomposePreviewRect(MirrorRect(previewRect, doc.BasePreview.Width));
        if (crop is { } shown && !cropFor.Before && !cropStale)
        {
            TextureCompose.ComposeCropInto(doc.Base, doc.Stack, shown, cropFor.Rect, dirty);
            if (mirrored)
                TextureCompose.ComposeCropInto(doc.Base, doc.Stack, shown, cropFor.Rect, MirrorRect(dirty, doc.Original.Width));
            cropUploadStale = true;
        }
        schedule.Changed(Environment.TickCount64);
    }

    /// <summary> <paramref name="rect"/> flipped across the middle of an image <paramref name="width"/> wide. </summary>
    private static PixelRect MirrorRect(PixelRect rect, int width)
        => rect.IsEmpty ? rect : new PixelRect(width - rect.Right, rect.Y, rect.Width, rect.Height);

    /// <summary> Lets go of the canvas images, also ones still on their way. </summary>
    private void DropCanvas()
    {
        canvasWrap?.Dispose();
        canvasWrap = null;
        DisposeLater(canvasUpload);
        canvasUpload = null;
        composedPreview = null;
        canvasStale = false;
        DropCrop();
        uvLinesWrap?.Dispose();
        uvLinesWrap = null;
        DisposeLater(uvLinesUpload);
        uvLinesUpload = null;
        uvLinesMade = false;
    }

    private void DropCrop()
    {
        cropWrap?.Dispose();
        cropWrap = null;
        DisposeLater(cropUpload);
        cropUpload = null;
        crop = null;
        cropStale = false;
        cropUploadStale = false;
    }

    private static void DisposeLater<T>(Task<T>? upload) where T : IDalamudTextureWrap?
        => upload?.ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully)
                task.Result?.Dispose();
        }, TaskScheduler.Default);

    /// <summary> Takes finished uploads, and starts the next ones when what they show changed. </summary>
    private void PumpCanvas(TextureEditorDocument doc)
    {
        if (canvasUpload is { IsCompleted: true } done)
        {
            canvasUpload = null;
            if (!done.IsCompletedSuccessfully)
                log.Warning(done.Exception?.GetBaseException()!, "The Texture Editor could not show its canvas.");
            else if (canvasGeneration != generation)
                done.Result.Dispose();
            else
            {
                canvasWrap?.Dispose();
                canvasWrap = done.Result;
            }
        }
        if (canvasStale && canvasUpload == null && (before ? doc.Preview : composedPreview) is { } source)
        {
            canvasStale = false;
            canvasGeneration = generation;
            canvasUpload = textureProvider.CreateFromRawAsync(RawImageSpecification.Rgba32(source.Width, source.Height), ViewPixels(source, view),
                "InstantEdit.TextureEditor.Canvas");
        }
        PumpCrop(doc);
        PumpUvLines(doc);
    }

    private void PumpCrop(TextureEditorDocument doc)
    {
        if (cropUpload is { IsCompleted: true } done)
        {
            cropUpload = null;
            if (!done.IsCompletedSuccessfully)
                log.Warning(done.Exception?.GetBaseException()!, "The Texture Editor could not show its zoomed-in view.");
            else if (cropGeneration != generation || crop is null)
                done.Result.Dispose();
            else
            {
                cropWrap?.Dispose();
                cropWrap = done.Result;
                cropWrapFor = cropUploadFor;
            }
        }
        if (crop is not { } shown)
            return;
        if (cropStale)
        {
            cropStale = false;
            TextureCompose.ComposeCropInto(cropFor.Before ? doc.Original : doc.Base, cropFor.Before ? [] : doc.Stack, shown, cropFor.Rect, cropFor.Rect);
            cropUploadStale = true;
        }
        if (!cropUploadStale || cropUpload != null)
            return;
        cropUploadStale = false;
        cropGeneration = generation;
        cropUploadFor = cropFor;
        cropUpload = textureProvider.CreateFromRawAsync(RawImageSpecification.Rgba32(shown.Width, shown.Height), ViewPixels(shown, view),
            "InstantEdit.TextureEditor.Crop");
    }

    /// <summary> Makes the UV lines overlay the first time they're shown in this open. </summary>
    private void PumpUvLines(TextureEditorDocument doc)
    {
        if (uvLinesUpload is { IsCompleted: true } done)
        {
            uvLinesUpload = null;
            if (!done.IsCompletedSuccessfully)
                log.Warning(done.Exception?.GetBaseException()!, "The Texture Editor could not draw the UV lines.");
            else if (uvLinesGeneration != generation)
                done.Result?.Dispose();
            else
                uvLinesWrap = done.Result;
        }
        if (!uvLinesOn || uvLinesMade || !UvMaskAvailable || uvLinesUpload != null)
            return;
        uvLinesMade = true;
        uvLinesGeneration = generation;
        var meshes = maskSources!.Meshes;
        var (width, height) = (doc.Original.Width, doc.Original.Height);
        var provider = textureProvider;
        uvLinesUpload = Task.Run(async () => UvLines.Rasterize(meshes, width, height) is { } overlay
            ? (IDalamudTextureWrap?)await provider.CreateFromRawAsync(RawImageSpecification.Rgba32(overlay.Width, overlay.Height), overlay.Pixels,
                "InstantEdit.TextureEditor.UvLines").ConfigureAwait(false)
            : null);
    }

    /// <summary> A copy of the image as the view shows it: one channel as grey, or the colour without alpha. </summary>
    private static byte[] ViewPixels(RgbaImage image, CanvasView shown)
    {
        var source = image.Pixels;
        var pixels = new byte[source.Length];
        if (shown == CanvasView.Rgba)
        {
            Buffer.BlockCopy(source, 0, pixels, 0, source.Length);
            return pixels;
        }
        var channel = shown switch { CanvasView.R => 0, CanvasView.G => 1, CanvasView.B => 2, CanvasView.A => 3, _ => -1 };
        for (var i = 0; i < source.Length; i += 4)
        {
            if (channel < 0)
            {
                pixels[i] = source[i];
                pixels[i + 1] = source[i + 1];
                pixels[i + 2] = source[i + 2];
            }
            else
                pixels[i] = pixels[i + 1] = pixels[i + 2] = source[i + channel];
            pixels[i + 3] = 255;
        }
        return pixels;
    }

    private void DrawCanvasColumn(TextureEditorDocument doc, Vector2 size)
    {
        PumpCanvas(doc);
        using var column = ImRaii.Child("##canvas-column", size, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!column.Success)
            return;
        DrawViewRow();
        var readout = ImGui.GetTextLineHeightWithSpacing();
        var area = Vector2.Max(new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y - readout), Vector2.One);
        var pixel = DrawCanvas(doc, area);
        if (pixel is { } at)
        {
            var (r, g, b, a) = before ? Raw(doc.Original, at.X, at.Y) : TextureCompose.ComposePixel(doc.Base, doc.Stack, at.X, at.Y);
            ImGui.TextColored(Theme.Muted, $"X {at.X}  Y {at.Y}    R {r}  G {g}  B {b}  A {a}");
        }
        else
            ImGui.TextColored(Theme.Hint, "Scroll to zoom, middle-drag to pan");
    }

    private void DrawViewRow()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "View");
        var viewsMin = ImGui.GetItemRectMin();
        foreach (var (shown, label) in Views)
        {
            ImGui.SameLine(0, Theme.Scaled(4));
            var on = view == shown;
            if (Lu.ToggleButton(label, ref on) && view != shown)
            {
                view = shown;
                canvasStale = true;
                cropUploadStale = true;
            }
        }
        TourTargets.MarkRect(TourTargetIds.TexViewRow, viewsMin, ImGui.GetItemRectMax());
        ImGui.SameLine(0, Theme.Gap * 2);
        if (Lu.ToggleButton("Before", ref before))
            canvasStale = true;
        TourTargets.Mark(TourTargetIds.TexViewBefore);
        ImGui.SameLine(0, Theme.Scaled(4));
        var lines = uvLinesOn && UvMaskAvailable;
        if (Lu.ToggleButton("UV lines", ref lines, UvMaskAvailable))
            uvLinesOn = lines;
        if (TextureEditorStatus.UvMaskHint(maskInputsKnown, maskSourcesTask != null, UvMaskAvailable) is { } hint
            && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(hint);
    }

    /// <summary> Draws the canvas and handles zoom, pan and the tools; the full-size pixel under the mouse, if any. </summary>
    private (int X, int Y)? DrawCanvas(TextureEditorDocument doc, Vector2 area)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##canvas", area, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonMiddle);
        TourTargets.Mark(TourTargetIds.TexCanvas);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var pressed = ImGui.IsItemActivated() && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        var io = ImGui.GetIO();
        int width = doc.Original.Width, height = doc.Original.Height;
        var fit = Math.Min(area.X / width, area.Y / height);
        var centre = origin + area / 2;
        if (hovered && io.MouseWheel != 0)
        {
            var next = Math.Clamp(zoom * (io.MouseWheel > 0 ? 1.25f : 0.8f), MinZoom, MaxZoom);
            // The point under the mouse stays put.
            var mouse = io.MousePos - centre - pan;
            pan -= mouse * (next / zoom - 1);
            zoom = next;
        }
        if (active && ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 0))
            pan += io.MouseDelta;
        var shown = new Vector2(width, height) * fit * zoom;
        var min = centre + pan - shown / 2;
        var max = min + shown;
        // Screen pixels per full-size texel.
        var scale = shown.X / width;
        var visibleMin = Vector2.Max(min, origin);
        var visibleMax = Vector2.Min(max, origin + area);
        var visible = PixelRect.FromBounds((int)MathF.Floor((visibleMin.X - min.X) / scale), (int)MathF.Floor((visibleMin.Y - min.Y) / scale),
                (int)MathF.Ceiling((visibleMax.X - min.X) / scale), (int)MathF.Ceiling((visibleMax.Y - min.Y) / scale))
            .Intersect(new PixelRect(0, 0, width, height));
        PlanCrop(doc, visible, shown.X / doc.Preview.Width);

        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRect(origin, origin + area, true);
        var zoomed = crop != null && cropWrapFor.Before == before ? cropWrap : null;
        // The crop covering the whole view replaces the preview; one covering part of it gets its own checkerboard, so
        // see-through texels aren't drawn over the preview's.
        var cropCovers = zoomed != null && cropWrapFor.Rect.Covers(visible);
        if (view == CanvasView.Rgba && visibleMax.X > visibleMin.X && visibleMax.Y > visibleMin.Y)
            LocalWidgets.Checkerboard(visibleMin, visibleMax - visibleMin, Theme.Scaled(8));
        if (canvasWrap is { } wrap && !cropCovers)
            drawList.AddImage(wrap.Handle, min, max);
        if (zoomed != null)
        {
            var rect = cropWrapFor.Rect;
            var cropMin = min + new Vector2(rect.X, rect.Y) * scale;
            var cropMax = min + new Vector2(rect.Right, rect.Bottom) * scale;
            var checkerMin = Vector2.Max(cropMin, visibleMin);
            var checkerMax = Vector2.Min(cropMax, visibleMax);
            if (!cropCovers && view == CanvasView.Rgba && checkerMax.X > checkerMin.X && checkerMax.Y > checkerMin.Y)
                LocalWidgets.Checkerboard(checkerMin, checkerMax - checkerMin, Theme.Scaled(8));
            drawList.AddImage(zoomed.Handle, cropMin, cropMax);
        }
        if (uvLinesOn && uvLinesWrap is { } lines)
            drawList.AddImage(lines.Handle, min, max);

        var local = (io.MousePos - min) / shown;
        var texel = local * new Vector2(width, height);
        var inside = local.X >= 0 && local.Y >= 0 && local.X < 1 && local.Y < 1;
        // ComposePixel and the tools read without a bounds check.
        var at = (X: Math.Clamp((int)texel.X, 0, width - 1), Y: Math.Clamp((int)texel.Y, 0, height - 1));
        UseTool(doc, texel, at, hovered && inside, pressed, active);
        if (hovered && tool is EditorTool.Brush or EditorTool.Eraser)
        {
            var radius = MathF.Max(brush.Size / 2, 0.71f) * scale;
            var colour = CanPaint ? Theme.Text : Theme.Muted;
            drawList.AddCircle(io.MousePos, radius, ImGui.GetColorU32(new Vector4(0, 0, 0, .6f)), 0, Theme.Scaled(3));
            drawList.AddCircle(io.MousePos, radius, ImGui.GetColorU32(colour), 0, Theme.Scaled(1));
        }
        drawList.PopClipRect();
        if (hovered && stroke == null && (tool is EditorTool.Brush or EditorTool.Eraser or EditorTool.Fill && !CanPaint || !CanEdit))
            ImGui.SetMouseCursor(ImGuiMouseCursor.NotAllowed);
        if (!hovered || canvasWrap is null || !inside)
            return null;
        return at;
    }

    /// <summary>
    /// Decides whether the visible area <paramref name="visible"/> (full-size texels) needs the full-resolution crop: zoomed in past the
    /// preview (<paramref name="previewScale"/>, screen pixels per preview texel, above 1) with at most 1024 x 1024 texels in view.
    /// </summary>
    private void PlanCrop(TextureEditorDocument doc, PixelRect visible, float previewScale)
    {
        int width = doc.Original.Width, height = doc.Original.Height;
        var wanted = doc.Preview.Width < width && previewScale > 1 && !visible.IsEmpty && visible.Width <= CropEdge && visible.Height <= CropEdge;
        if (!wanted)
        {
            if (crop != null)
                DropCrop();
            return;
        }
        if (crop != null && cropFor.Before == before && cropFor.Rect.Covers(visible))
            return;
        // Some room around the visible area, so a short pan keeps the crop.
        var cropWidth = Math.Min(CropEdge, width);
        var cropHeight = Math.Min(CropEdge, height);
        var x = Math.Clamp(visible.X + visible.Width / 2 - cropWidth / 2, 0, width - cropWidth);
        var y = Math.Clamp(visible.Y + visible.Height / 2 - cropHeight / 2, 0, height - cropHeight);
        cropFor = new CropShown(new PixelRect(x, y, cropWidth, cropHeight), before);
        if (crop is null || crop.Width != cropWidth || crop.Height != cropHeight)
            crop = new RgbaImage(cropWidth, cropHeight);
        cropStale = true;
    }

    private static (byte R, byte G, byte B, byte A) Raw(RgbaImage image, int x, int y)
    {
        var i = (y * image.Width + x) * 4;
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]);
    }
}
