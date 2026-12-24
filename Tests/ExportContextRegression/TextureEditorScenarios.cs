using InstantEdit.Services.Materials;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Ui.TextureEditing;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The Texture Editor's adjustment stack, its document and the live-update debounce. </summary>
internal static class TextureEditorScenarios
{
    public static void Run()
    {
        LevelsMapsBlackWhite();
        ThresholdCut062();
        StackOrderMatters();
        DisabledSkipped();
        RgbTargetSkipsAlpha();
        CopyChannel();
        HueRotates();
        ComposeUntouchedChannelsIdentical();
        ComposePixelMatchesFull();
        ComposeMatchesEachPixel();
        ComposeIntoReusesBuffer();
        PreviewLongEdge1024();
        DocumentDirtyAndRevert();
        SaveKeepsLayersAndHistory();
        DirtyByContent();
        RevertGoesToLastSave();
        RevertRestoresLayerPaint();
        SavesDoNotAddUp();
        SnapshotIsIndependent();
        ScheduleWaitsOneSecond();
        PathMatch();
        SwapFollowing();
        PaintHardness();
        PaintOpacityCapsPerStroke();
        PaintLockedChannelsIdentical();
        EraserBringsBackOriginal();
        PaintMaskWeightZero();
        PaintBeforeTiles();
        PaintLongSegmentReachesEnd();
        PaintDirtyPreviewMatchesDownscale();
        PaintSmallImagePreviewIsPainted();
        ComposeWithoutPaintUnchanged();
        ComposeRectMatchesFull();
        ComposeCropMatchesFull();
        RevertDropsPaint();
        FillContiguousStopsAtEdge();
        FillGlobalReachesApart();
        FillTolerance();
        SaveNotes();
        FillLockedChannels();
        FillMask();
        FillBeforeTiles();
        PickerReadsBase();
        HistoryPaintUndoRedo();
        HistoryFillStep();
        HistoryNewEditClearsRedo();
        HistoryStackSteps();
        HistoryCapDropsOldest();
        HistoryClear();
        MaskRowsMatchMaskPainting();
        MaskRowsNearestResample();
        MaskUvsTriangleInside();
        MaskUvsWrap();
        MaskCombine();
        MaskMeshesByMaterial();
        MaskRowsAvailable();
        UvLinesSharedEdgeOnce();
        UvLinesSize();
        UvLinesDrawEdges();
        OverlayBlends();
        OverlayMirrorModes();
        OverlayNormalMirrorRed();
        OverlaySharedMirrorOff();
        OverlayPreviewUsesPreviewLayer();
        OverlayClonesShareLayer();
        LayerBrushNoFringe();
        LayerEraserLowersAlpha();
        LayerFillOver();
        LayerPick();
        LayerUndoRedo();
        OverlayStretchPremultiplied();
        OverlayFaceSideFit();
        OverlayAuRaFaceFit();
        OverlayAuRaUnknownStretches();
        LayerBrushIgnoresColourAlpha();
        LayerFillClearMatches();
        LayerPreviewNoFringe();
        HistoryCapCountsLayers();
        TargetFollowsSwapUndo();
        MirrorLayoutShared();
        MirrorLayoutFlip();
        MirrorLayoutWrapped();
        MirrorLayoutUnknown();
    }

    // ---- Overlays ----

    /// <summary> An overlay card on <paramref name="layer"/>, which is the texture's size. </summary>
    private static OverlayAdjustment Overlay(RgbaImage layer, OverlayBlend blend = OverlayBlend.Normal, float opacity = 1,
        ChannelMask paints = ChannelMask.Rgb, OverlayMirror mirror = OverlayMirror.Off)
        => new(new OverlayLayer("Ring Mod overlay.png", layer)) { Blend = blend, Opacity = opacity, Paints = paints, Mirror = mirror };

    private static RgbaImage Filled(int width, int height, (byte R, byte G, byte B, byte A) colour)
    {
        var image = new RgbaImage(width, height);
        for (var i = 0; i < image.Pixels.Length; i += 4)
            (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]) = colour;
        return image;
    }

    private static void Set(RgbaImage image, int x, int y, (byte R, byte G, byte B, byte A) colour)
    {
        var p = (y * image.Width + x) * 4;
        (image.Pixels[p], image.Pixels[p + 1], image.Pixels[p + 2], image.Pixels[p + 3]) = colour;
    }

    private static bool Near((byte R, byte G, byte B, byte A) actual, (int R, int G, int B, int A) expected)
        => Math.Abs(actual.R - expected.R) <= 1 && Math.Abs(actual.G - expected.G) <= 1 && Math.Abs(actual.B - expected.B) <= 1
           && Math.Abs(actual.A - expected.A) <= 1;

    private static void OverlayBlends()
    {
        var texture = Filled(4, 2, (128, 64, 255, 200));
        var layer = new RgbaImage(4, 2);
        Set(layer, 0, 0, (255, 0, 128, 255));
        (byte, byte, byte, byte) At0(OverlayAdjustment card) => TextureCompose.ComposePixel(texture, [card], 0, 0);
        Require(Near(At0(Overlay(layer)), (255, 0, 128, 200)) && Near(At0(Overlay(layer, opacity: .5f)), (192, 32, 192, 200))
                && TextureCompose.ComposePixel(texture, [Overlay(layer)], 1, 0) == (128, 64, 255, 200),
            "overlay_normal_opacity: Normal lays the overlay's colour over by its alpha times the opacity; clear texels change nothing");
        Require(Near(At0(Overlay(layer, OverlayBlend.Multiply)), (128, 0, 128, 200)) && Near(At0(Overlay(layer, OverlayBlend.Screen)), (255, 64, 255, 200)),
            "overlay_multiply_screen: Multiply darkens by the overlay, Screen lightens by it");
        Require(Near(At0(Overlay(layer, paints: ChannelMask.R)), (255, 64, 255, 200)) && Near(At0(Overlay(layer, paints: ChannelMask.All)), (255, 0, 128, 255)),
            "overlay_channels: only the channels Paints names change, and alpha takes the overlay's alpha");
    }

    /// <summary> 8 x 1, black: the layer is opaque red at x 1 and half-clear green at x 6, which mirror each other. </summary>
    private static (RgbaImage Texture, RgbaImage Layer) MirrorPair()
    {
        var layer = new RgbaImage(8, 1);
        Set(layer, 1, 0, (255, 0, 0, 255));
        Set(layer, 6, 0, (0, 255, 0, 128));
        return (Filled(8, 1, (0, 0, 0, 255)), layer);
    }

    private static void OverlayMirrorModes()
    {
        var (texture, layer) = MirrorPair();
        (byte, byte, byte, byte) At(OverlayMirror mirror, int x) => TextureCompose.ComposePixel(texture, [Overlay(layer, mirror: mirror)], x, 0);
        Require(Near(At(OverlayMirror.Off, 1), (255, 0, 0, 255)) && Near(At(OverlayMirror.Off, 6), (0, 128, 0, 255)),
            "overlay_mirror_off: without the mirror each texel shows where it was placed");
        Require(Near(At(OverlayMirror.Other, 1), (0, 128, 0, 255)) && Near(At(OverlayMirror.Other, 6), (255, 0, 0, 255)),
            "overlay_mirror_other: Other side shows the overlay flipped across U 0.5 only");
        Require(Near(At(OverlayMirror.Both, 1), (255, 0, 0, 255)) && Near(At(OverlayMirror.Both, 6), (255, 0, 0, 255))
                && Near(At(OverlayMirror.Both, 3), (0, 0, 0, 255)),
            "overlay_mirror_both: Both sides shows whichever of a texel and its mirror has the larger alpha");
    }

    private static void OverlayNormalMirrorRed()
    {
        var texture = Filled(8, 1, (0, 0, 0, 255));
        var layer = new RgbaImage(8, 1);
        Set(layer, 1, 0, (200, 100, 50, 255));
        var card = Overlay(layer, mirror: OverlayMirror.Both);
        card.NormalMap = true;
        Require(Near(TextureCompose.ComposePixel(texture, [card], 1, 0), (200, 100, 50, 255)) && Near(TextureCompose.ComposePixel(texture, [card], 6, 0), (55, 100, 50, 255)),
            "overlay_normal_mirror_red: on a normal map the mirrored copy's red is turned, the placed one's kept");
    }

    private static void OverlaySharedMirrorOff()
    {
        var (texture, layer) = MirrorPair();
        var card = Overlay(layer, mirror: OverlayMirror.Both);
        card.MirrorShared = true;
        Require(Near(TextureCompose.ComposePixel(texture, [card], 6, 0), (0, 128, 0, 255)) && card.Mirror == OverlayMirror.Both,
            "overlay_shared_mirror_off: on a texture both sides share, a card's mirror is kept but composes as off");
    }

    private static void OverlayPreviewUsesPreviewLayer()
    {
        var document = new TextureEditorDocument(Filled(2048, 8, (1, 2, 3, 4)));
        var full = RandomImage(2048, 8);
        for (var i = 3; i < full.Pixels.Length; i += 4)
            full.Pixels[i] = 255;
        var card = Overlay(full, paints: ChannelMask.All);
        var preview = TextureCompose.Compose(document.BasePreview, [card]);
        var output = new RgbaImage(2048, 8);
        document.ComposeFullInto([card], output);
        var crop = new RgbaImage(16, 4);
        var cropRect = new PixelRect(1000, 2, 16, 4);
        TextureCompose.ComposeCropInto(document.Base, [card], crop, cropRect, cropRect);
        var cropMatches = true;
        for (var y = 0; y < 4; y++)
        for (var x = 0; x < 16; x++)
            for (var c = 0; c < 4; c++)
                cropMatches &= At(crop, x, y, c) == At(full, x + 1000, y + 2, c);
        Require(preview.Width == 1024 && preview.Pixels.SequenceEqual(card.Layer.Preview.Pixels) && !card.Layer.Preview.Pixels.SequenceEqual(Nearest(full, 1024, 4).Pixels)
                && output.Pixels.SequenceEqual(full.Pixels) && cropMatches,
            "overlay_preview_layer: the preview composes with the overlay's own downscaled layer, full size and the zoomed crop with its full layer");
    }

    private static RgbaImage Nearest(RgbaImage source, int width, int height)
    {
        var image = new RgbaImage(width, height);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            for (var c = 0; c < 4; c++)
                image.Pixels[(y * width + x) * 4 + c] = At(source, x * source.Width / width, y * source.Height / height, c);
        return image;
    }

    private static void OverlayClonesShareLayer()
    {
        var document = new TextureEditorDocument(RandomImage(8, 8));
        var card = Overlay(new RgbaImage(8, 8));
        document.Stack.Add(card);
        var copy = (OverlayAdjustment)document.Snapshot()[0];
        Require(!ReferenceEquals(copy, card) && ReferenceEquals(copy.Layer, card.Layer) && ReferenceEquals(card.Layer.Preview, card.Layer.Full),
            "overlay_clones_share_layer: copies of an overlay card share its layer; a small layer is its own preview");
    }

    private static void LayerBrushNoFringe()
    {
        var layer = new RgbaImage(32, 32);
        // Locked channels don't matter on a layer: the colour covers every channel.
        var soft = new BrushSettings { Size = 16, Hardness = 0, Opacity = .5f, Colour = (255, 0, 0, 255), Channels = ChannelMask.G };
        PaintStroke.OnLayer(layer, soft, PaintTool.Brush).MoveTo(16, 16);
        var clean = true;
        var painted = 0;
        for (var i = 0; i < layer.Pixels.Length; i += 4)
            if (layer.Pixels[i + 3] > 0)
            {
                painted++;
                clean &= layer.Pixels[i] == 255 && layer.Pixels[i + 1] == 0 && layer.Pixels[i + 2] == 0;
            }
        var hard = new RgbaImage(32, 32);
        PaintStroke.OnLayer(hard, new BrushSettings { Size = 10, Hardness = 1, Opacity = .5f, Colour = (255, 0, 0, 255) }, PaintTool.Brush).MoveTo(16, 16);
        Require(painted > 0 && clean && At(hard, 16, 16, 0) == 255 && At(hard, 16, 16, 3) is 127 or 128,
            "layer_brush_no_fringe: a brush over a clear layer texel gives the brush colour with alpha = strength, soft edges included");
    }

    private static void LayerEraserLowersAlpha()
    {
        var layer = Filled(32, 32, (10, 200, 30, 200));
        PaintStroke.OnLayer(layer, new BrushSettings { Size = 10, Hardness = 1, Opacity = .5f }, PaintTool.Eraser).MoveTo(16, 16);
        Require(At(layer, 16, 16, 3) == 100 && At(layer, 16, 16, 0) == 10 && At(layer, 16, 16, 1) == 200 && At(layer, 2, 2, 3) == 200,
            "layer_eraser_lowers_alpha: the eraser lowers a layer texel's alpha by its strength and keeps its colour");
    }

    private static void LayerFillOver()
    {
        var layer = new RgbaImage(4, 4);
        var mask = new byte[16];
        Array.Fill(mask, (byte)255);
        mask[5] = 128;
        var settings = new BrushSettings { Colour = (0, 255, 0, 255), Channels = ChannelMask.R };
        var edit = FloodFill.Run(layer, 0, 0, settings, 0, contiguous: true, mask, over: true);
        Require(At(layer, 0, 0, 1) == 255 && At(layer, 0, 0, 3) == 255 && At(layer, 1, 1, 1) == 255 && At(layer, 1, 1, 3) == 128
                && edit.Dirty == new PixelRect(0, 0, 4, 4),
            "layer_fill_over: a fill on a layer lays its colour over every channel, the mask weight giving its alpha");
    }

    private static void LayerPick()
    {
        var full = new RgbaImage(2, 1);
        Set(full, 1, 0, (10, 20, 30, 40));
        var layer = new OverlayLayer("Ring Mod overlay.png", full);
        Require(layer.Pick(0, 0) is null && layer.Pick(1, 0) == (10, 20, 30, 255),
            "layer_pick: the picker takes a layer texel as opaque where it isn't clear, and nothing where it is");
    }

    private static void LayerUndoRedo()
    {
        var document = new TextureEditorDocument(RandomImage(2048, 64));
        var layer = new OverlayLayer("Ring Mod overlay.png", new RgbaImage(2048, 64));
        document.Stack.Add(new OverlayAdjustment(layer));
        var history = new EditHistory();
        var stroke = PaintStroke.OnLayer(layer.Full, new BrushSettings { Size = 20, Hardness = 1, Colour = (255, 0, 0, 255) }, PaintTool.Brush);
        stroke.MoveTo(500, 30);
        stroke.MoveTo(560, 30);
        var dirty = stroke.TakeDirty();
        layer.RefreshPreview(dirty);
        history.RecordPaint(document, stroke.Before, dirty, layer);
        var after = (byte[])layer.Full.Pixels.Clone();
        var revision = document.Revision;
        var undone = history.Undo(document);
        var cleared = layer.Full.Pixels.All(b => b == 0) && layer.Preview.Pixels.All(b => b == 0);
        var redone = history.Redo(document);
        Require(undone is { Stack: true } && cleared && document.Painted is null && document.Revision != revision && redone is { Stack: true }
                && layer.Full.Pixels.SequenceEqual(after)
                && layer.Preview.Pixels.SequenceEqual(TextureCompose.Downscale(layer.Full, TextureEditorDocument.PreviewEdge, premultiplied: true).Pixels),
            "layer_undo_redo: undo and redo of a layer stroke write the layer and its preview back, not the texture");
    }

    private static void OverlayStretchPremultiplied()
    {
        var image = new RgbaImage(2, 1);
        Set(image, 0, 0, (255, 0, 0, 255));
        Set(image, 1, 0, (0, 0, 255, 0));
        var placed = OverlayLayer.Place("Ring Mod overlay.png", image, 8, 2, FaceSideFit.None).Full;
        var clean = true;
        int shown = 0, clear = 0;
        for (var i = 0; i < placed.Pixels.Length; i += 4)
        {
            if (placed.Pixels[i + 3] == 0)
            {
                clear++;
                continue;
            }
            shown++;
            clean &= placed.Pixels[i + 2] == 0 && placed.Pixels[i] >= 250;
        }
        Require(placed is { Width: 8, Height: 2 } && shown > 0 && clear > 0 && clean,
            "overlay_stretch_premultiplied: an overlay is stretched to the texture with no colour bleeding from its clear texels");
    }

    private static void OverlayFaceSideFit()
    {
        const string face = "chara/human/c0201/obj/face/f0001/texture/c0201f0001_fac_n.tex";
        var fits = OverlayLayer.FaceFit(face, MirrorLayoutKind.Flip, 512, 1024, 2048, 2048) == FaceSideFit.Whole
                   && OverlayLayer.FaceFit(face, MirrorLayoutKind.Unknown, 101, 200, 100, 100) == FaceSideFit.Whole
                   && OverlayLayer.FaceFit(face, MirrorLayoutKind.Shared, 512, 1024, 2048, 2048) == FaceSideFit.None
                   && OverlayLayer.FaceFit(face, MirrorLayoutKind.Flip, 1024, 1024, 2048, 2048) == FaceSideFit.None
                   && OverlayLayer.FaceFit(face, MirrorLayoutKind.Flip, 110, 200, 100, 100) == FaceSideFit.None
                   && OverlayLayer.FaceFit("chara/human/c0201/obj/body/b0001/texture/c0201b0001_b_d.tex", MirrorLayoutKind.Flip, 512, 1024, 2048, 2048)
                   == FaceSideFit.None;
        var placed = OverlayLayer.Place("Ring Mod overlay.png", Filled(4, 8, (90, 80, 70, 255)), 16, 16, FaceSideFit.Whole);
        var left = true;
        var right = true;
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 16; x++)
            if (x < 8)
                left &= At(placed.Full, x, y, 3) == 0;
            else
                right &= At(placed.Full, x, y, 3) == 255 && At(placed.Full, x, y, 0) == 90;
        Require(fits && placed.FaceSide && left && right,
            "overlay_face_side_fit: a half-wide overlay on a split face fills its right half and leaves the left clear");
    }

    private static void OverlayAuRaFaceFit()
    {
        const string face = "chara/human/c1401/obj/face/f0101/texture/c1401f0101_fac_d.tex";
        var fits = OverlayLayer.FaceFit(face, MirrorLayoutKind.Flip, 1024, 1024, 1024, 1024) == FaceSideFit.LeftHalf
                   && OverlayLayer.FaceFit(face, MirrorLayoutKind.Flip, 512, 1024, 1024, 1024) == FaceSideFit.Whole
                   && OverlayLayer.FaceFit("chara/human/c0201/obj/face/f0001/texture/c0201f0001_fac_d.tex", MirrorLayoutKind.Flip, 1024, 1024, 1024, 1024)
                   == FaceSideFit.None;
        // A vanilla-layout overlay: red face in its left half, blue in its unused right half.
        var image = new RgbaImage(8, 8);
        for (var y = 0; y < 8; y++)
        for (var x = 0; x < 8; x++)
            Set(image, x, y, x < 4 ? ((byte)200, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)200, (byte)255));
        var placed = OverlayLayer.Place("Ring Mod overlay.png", image, 16, 16, FaceSideFit.LeftHalf);
        var left = true;
        var right = true;
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 16; x++)
            if (x < 8)
                left &= At(placed.Full, x, y, 3) == 0;
            else
                right &= At(placed.Full, x, y, 3) == 255 && At(placed.Full, x, y, 0) == 200 && At(placed.Full, x, y, 2) == 0;
        Require(fits && placed.FaceSide && left && right,
            "overlay_aura_face_fit: on a split Au Ra female face, a same-shape overlay's left half fills the right half and the left stays clear");
    }

    private static void OverlayAuRaUnknownStretches()
    {
        const string face = "chara/human/c1401/obj/face/f0101/texture/c1401f0101_fac_d.tex";
        Require(OverlayLayer.FaceFit(face, MirrorLayoutKind.Unknown, 1024, 1024, 1024, 1024) == FaceSideFit.None
                && OverlayLayer.FaceFit(face, MirrorLayoutKind.Shared, 1024, 1024, 1024, 1024) == FaceSideFit.None,
            "overlay_aura_unknown_stretches: on an Au Ra female face not known to be split, a same-shape overlay covers the texture");
    }

    private static void LayerBrushIgnoresColourAlpha()
    {
        var layer = new RgbaImage(32, 32);
        PaintStroke.OnLayer(layer, new BrushSettings { Size = 10, Hardness = 1, Opacity = .5f, Colour = (0, 0, 255, 0) }, PaintTool.Brush).MoveTo(16, 16);
        var fill = new RgbaImage(2, 1);
        FloodFill.Run(fill, 0, 0, new BrushSettings { Colour = (0, 255, 0, 0) }, 0, contiguous: true, over: true);
        Require(At(layer, 16, 16, 2) == 255 && At(layer, 16, 16, 3) is 127 or 128 && At(fill, 1, 0, 1) == 255 && At(fill, 1, 0, 3) == 255,
            "layer_brush_ignores_colour_alpha: on a layer the brush's opacity is the strength, whatever the colour's alpha");
    }

    private static void LayerFillClearMatches()
    {
        // Clear texels that kept different colours (an erased patch) fill together; the opaque one stops the fill.
        var layer = new RgbaImage(4, 1);
        Set(layer, 1, 0, (90, 10, 10, 0));
        Set(layer, 2, 0, (10, 90, 200, 0));
        Set(layer, 3, 0, (0, 0, 0, 255));
        FloodFill.Run(layer, 0, 0, new BrushSettings { Colour = (0, 255, 0, 255) }, 0, contiguous: true, over: true);
        Require(At(layer, 1, 0, 1) == 255 && At(layer, 2, 0, 3) == 255 && At(layer, 3, 0, 1) == 0,
            "layer_fill_clear_matches: a fill on a layer treats every clear texel alike, whatever colour it kept");
    }

    private static void LayerPreviewNoFringe()
    {
        // 2048 wide: the preview halves it, so each preview texel averages a white texel and three clear black ones.
        var full = new RgbaImage(2048, 2);
        Set(full, 0, 0, (255, 255, 255, 255));
        var layer = new OverlayLayer("Ring Mod overlay.png", full);
        var first = At(layer.Preview, 0, 0, 0) == 255 && At(layer.Preview, 0, 0, 3) == 64;
        Set(full, 10, 1, (255, 255, 255, 255));
        layer.RefreshPreview(new PixelRect(10, 1, 1, 1));
        Require(first && At(layer.Preview, 5, 0, 0) == 255 && At(layer.Preview, 5, 0, 3) == 64,
            "layer_preview_no_fringe: a white texel next to clear ones stays white in the layer's preview, refreshed or not");
    }

    private static void HistoryCapCountsLayers()
    {
        // Each overlay layer is 64 x 64: 16384 bytes, its own preview. The cap holds one added layer, not two.
        var document = new TextureEditorDocument(RandomImage(64, 64));
        var history = new EditHistory(cap: 20000);
        for (var i = 0; i < 2; i++)
        {
            var before = document.Snapshot();
            document.Stack.Add(new OverlayAdjustment(new OverlayLayer("Ring Mod overlay.png", new RgbaImage(64, 64))));
            history.RecordStack(before, document.Snapshot());
        }
        var bytes = history.Bytes;
        var newest = history.Undo(document) != null && document.Stack.Count == 1;
        Require(bytes is > 16384 and < 20000 && newest && history.Undo(document) == null,
            "history_cap_counts_layers: a step that adds an overlay counts its layer's images, so the cap drops older ones");
    }

    private static void TargetFollowsSwapUndo()
    {
        var document = new TextureEditorDocument(RandomImage(8, 8));
        var first = new OverlayLayer("Ring Mod overlay.png", new RgbaImage(8, 8));
        var second = new OverlayLayer("Ring Mod overlay 2.png", new RgbaImage(8, 8));
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.R });
        document.Stack.Add(new OverlayAdjustment(first));
        var history = new EditHistory();
        var before = document.Snapshot();
        ((OverlayAdjustment)document.Stack[1]).Layer = second;
        history.RecordStack(before, document.Snapshot());
        OverlayLayer? Step(bool undo, OverlayLayer target)
        {
            var layers = document.Stack.OfType<OverlayAdjustment>().Select(card => card.Layer).ToList();
            var index = document.Stack.FindIndex(card => card is OverlayAdjustment overlay && overlay.Layer == target);
            if (undo) history.Undo(document); else history.Redo(document);
            return OverlayLayer.FollowSwap(document.Stack, target, index, layers);
        }
        var undone = Step(undo: true, second);
        var redone = Step(undo: false, first);
        // A card that's gone with nothing swapped in at its place falls back to the texture.
        var removed = OverlayLayer.FollowSwap([new InvertAdjustment()], second, 1, [second]);
        var kept = OverlayLayer.FollowSwap(document.Stack, second, 1, [second]);
        Require(undone == first && redone == second && removed is null && kept == second,
            "target_follows_swap_undo: undoing and redoing Load another file keeps painting on that card");
    }

    /// <summary> Mirrored vertex pairs (+X and -X), each pair's UVs given by <paramref name="uvs"/>. </summary>
    private static (System.Numerics.Vector3[] Positions, System.Numerics.Vector2[] Uvs, int[] Indices) MirrorMesh(int pairs,
        Func<int, (System.Numerics.Vector2 Right, System.Numerics.Vector2 Left)> uvs)
    {
        var positions = new System.Numerics.Vector3[pairs * 2];
        var coords = new System.Numerics.Vector2[pairs * 2];
        for (var i = 0; i < pairs; i++)
        {
            var at = new System.Numerics.Vector3(0.01f + 0.003f * (i % 10), 0.5f + 0.004f * (i / 10), 0.1f);
            positions[i * 2] = at;
            // Off by less than the 0.2 mm reach, as a real model's mirror is.
            positions[i * 2 + 1] = at with { X = -at.X + 0.00005f };
            (coords[i * 2], coords[i * 2 + 1]) = uvs(i);
        }
        return (positions, coords, Enumerable.Range(0, pairs * 2).ToArray());
    }

    private static System.Numerics.Vector2 Uv(int i) => new(0.55f + 0.01f * (i % 10), 0.2f + 0.01f * (i / 10));

    private static void MirrorLayoutShared()
        => Require(MirrorLayout.Detect([MirrorMesh(40, i => (Uv(i), Uv(i)))]) == MirrorLayoutKind.Shared,
            "mirror_layout_shared: both sides on the same texels are Shared");

    private static void MirrorLayoutFlip()
        => Require(MirrorLayout.Detect([MirrorMesh(40, i => (Uv(i), Uv(i) with { X = 1 - Uv(i).X }))]) == MirrorLayoutKind.Flip,
            "mirror_layout_flip: sides flipped across U 0.5 are Flip");

    private static void MirrorLayoutWrapped()
        => Require(MirrorLayout.Detect([MirrorMesh(40, i => (Uv(i) with { X = Uv(i).X + 1 }, Uv(i) with { X = 2 - Uv(i).X }))]) == MirrorLayoutKind.Flip
                && MirrorLayout.Detect([MirrorMesh(40, i => (Uv(i) with { X = Uv(i).X + 1 }, Uv(i)))]) == MirrorLayoutKind.Shared,
            "mirror_layout_wrapped: UVs past 1 (U 1 to 2) are wrapped before they're compared");

    private static void MirrorLayoutUnknown()
    {
        var random = new Random(77);
        var asymmetric = MirrorMesh(40, _ => (new((float)random.NextDouble(), (float)random.NextDouble()), new((float)random.NextDouble(), (float)random.NextDouble())));
        var unmatched = MirrorMesh(40, i => (Uv(i), Uv(i)));
        for (var i = 1; i < unmatched.Positions.Length; i += 2)
            unmatched.Positions[i].Z += 0.01f;
        Require(MirrorLayout.Detect([asymmetric]) == MirrorLayoutKind.Unknown && MirrorLayout.Detect([unmatched]) == MirrorLayoutKind.Unknown
                && MirrorLayout.Detect([MirrorMesh(MirrorLayout.MinPairs - 1, i => (Uv(i), Uv(i)))]) == MirrorLayoutKind.Unknown && MirrorLayout.Detect([]) == MirrorLayoutKind.Unknown,
            "mirror_layout_unknown: sides that disagree, vertices without a mirror, too few pairs and no meshes are Unknown");
    }

    // ---- UV lines (part 2a) ----

    /// <summary> A unit quad as two triangles sharing the diagonal. </summary>
    private static (System.Numerics.Vector2[] Uvs, int[] Indices) Quad()
        => ([new(0, 0), new(0, .5f), new(1, .5f), new(1, 0)], [0, 1, 2, 0, 2, 3]);

    private static void UvLinesSharedEdgeOnce()
    {
        // The same quad again as separate vertices (a UV seam) adds no edges either.
        var seam = Quad();
        Require(UvLines.Edges([Quad()]).Count == 5 && UvLines.Edges([Quad(), seam]).Count == 5,
            "uv_lines_shared_edge_once: an edge two triangles share is drawn once");
    }

    private static void UvLinesSize()
    {
        var big = UvLines.Rasterize([Quad()], 8192, 4096);
        var small = UvLines.Rasterize([Quad()], 512, 512);
        Require(big is { Width: 2048, Height: 1024 } && small is { Width: 512, Height: 512 } && UvLines.Rasterize([], 512, 512) is null,
            "uv_lines_size: the overlay fits 2048 on its long edge, keeps smaller textures' size, and is null without meshes");
    }

    private static void UvLinesDrawEdges()
    {
        var overlay = UvLines.Rasterize([Quad()], 64, 64)!;
        // The quad's bottom edge runs along v 0.5 (row 32 or the row above it); its middle is far from every edge.
        var onEdge = At(overlay, 20, 32, 3) > 0 || At(overlay, 20, 31, 3) > 0;
        Require(onEdge && At(overlay, 40, 10, 3) == 0 && At(overlay, 20, 50, 3) == 0,
            "uv_lines_draw_edges: the overlay is drawn on the edges and clear elsewhere");
    }

    // ---- Masks (part 2a) ----

    /// <summary> An index texture: red picks the pair (17 per pair), green gives the top row its share. </summary>
    private static DecodedTexture Index(int width, int height, params (int Pair, byte Green)[] texels)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < texels.Length; i++)
        {
            bgra[i * 4 + 1] = texels[i].Green;
            bgra[i * 4 + 2] = (byte)(texels[i].Pair * 17);
            bgra[i * 4 + 3] = 255;
        }
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }

    private static void MaskRowsMatchMaskPainting()
    {
        // Pairs 1, 8, 15 in a row make texel 1 a compression ramp between 1 and 15.
        var index = Index(4, 2, (1, 255), (8, 255), (15, 0), (3, 128), (1, 255), (1, 0), (15, 0), (3, 64));
        int[] rows = [2, 31, 6];
        var weights = PaintMask.Rows(index, rows, 4, 2);
        var black = new DecodedTexture(new byte[4 * 2 * 4], 4, 2, 4, 2, 0, 1);
        var (painted, _) = MaskPainting.Paint(black, index, rows, new MaskEdit(1f, null));
        var same = true;
        for (var i = 0; i < 8; i++)
            same &= weights[i] == painted[i * 4 + 2];
        Require(same && weights[0] == 255 && weights[3] == 128 && weights[7] == 64,
            "mask_rows_match_mask_painting: the rows mask gives each texel the share the Material window paints with");
    }

    private static void MaskRowsNearestResample()
    {
        var index = Index(2, 2, (0, 255), (1, 255), (2, 255), (3, 255));
        var weights = PaintMask.Rows(index, [2], 4, 4);
        Require(weights.SequenceEqual(new byte[] { 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0 }),
            "mask_rows_nearest_resample: an index smaller than the texture is read at the nearest texel");
    }

    private static (System.Numerics.Vector2[] Uvs, int[] Indices) Triangle(float shift)
        => ([new(shift, 0), new(shift, 1), new(shift + 1, 1)], [0, 1, 2]);

    private static void MaskUvsTriangleInside()
    {
        var weights = PaintMask.Uvs([Triangle(0)], 8, 8);
        Require(weights[6 * 8 + 1] == 255 && weights[1 * 8 + 6] == 0, "mask_uvs_triangle_inside: only texels inside the model's triangles are painted");
    }

    private static void MaskUvsWrap()
        => Require(PaintMask.Uvs([Triangle(1)], 8, 8).SequenceEqual(PaintMask.Uvs([Triangle(0)], 8, 8)),
            "mask_uvs_wrap: UVs past 1 wrap onto the texture");

    private static void MaskCombine()
    {
        var rows = new byte[] { 255, 128, 0 };
        var uvs = new byte[] { 128, 128, 255 };
        Require(PaintMask.Combine(rows, uvs)!.SequenceEqual(new byte[] { 128, 64, 0 }) && ReferenceEquals(PaintMask.Combine(rows, null), rows)
                && PaintMask.Combine(null, null) is null,
            "mask_combine: two masks intersect; one alone is kept as it is");
    }

    private static void MaskMeshesByMaterial()
    {
        // A body model names the skin for Hyur; the character loads its own race's copy.
        const string material = "chara/human/c0801/obj/body/b0001/material/v0001/mt_c0801b0001_a.mtrl";
        var skin = new ModelMeshPart(0, 0, [], [], [new(0, 0), new(0, 1), new(1, 1), new(1, 0)],
            [new ModelSubmesh(0, [0, 1, 2], 0), new ModelSubmesh(1, [0, 2, 3], 0b10)]);
        var other = new ModelMeshPart(1, 1, [], [], [new(0, 0), new(0, 1), new(1, 1)], [new ModelSubmesh(2, [0, 1, 2], 0)]);
        var model = new ModelMesh([skin, other], ["/mt_c0101b0001_a.mtrl", "/mt_c0101b0001_b.mtrl"], ["atr_a", "atr_b"]);
        string[] loaded = [material, "chara/human/c0801/obj/body/b0001/material/v0001/mt_c0801b0001_b.mtrl"];
        var all = PaintMaskSource.MeshesFor(model, "chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl", loaded, material, null);
        var shown = PaintMaskSource.MeshesFor(model, "chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl", loaded, material, [0b01u]);
        Require(all.Count == 1 && all[0].Indices.SequenceEqual(new[] { 0, 1, 2, 0, 2, 3 }) && shown.Count == 1 && shown[0].Indices.SequenceEqual(new[] { 0, 1, 2 }),
            "mask_meshes_by_material: the meshes of this material are found under a race's name, without the submeshes it hides");
    }

    private static void MaskRowsAvailable()
        => Require(PaintMaskSource.RowsAvailable(ColorTableKind.Dawntrail, indexFound: true)
                && !PaintMaskSource.RowsAvailable(ColorTableKind.Legacy, indexFound: true)
                && !PaintMaskSource.RowsAvailable(ColorTableKind.Dawntrail, indexFound: false),
            "mask_rows_available: the rows mask needs a Dawntrail table and its index map");

    // ---- Edit history (part 2a) ----

    /// <summary> A stroke at (x, 16) on the document, recorded in the history. </summary>
    private static void Stroke(TextureEditorDocument document, EditHistory history, float x, byte red)
    {
        var settings = new BrushSettings { Size = 10, Hardness = 1, Colour = (red, 0, 0, 255), Channels = ChannelMask.All };
        var stroke = new PaintStroke(document.BeginPaint(), document.Original, settings, PaintTool.Brush);
        stroke.MoveTo(x, 16);
        stroke.MoveTo(x + 5, 16);
        var dirty = stroke.TakeDirty();
        document.MarkPainted(dirty);
        history.RecordPaint(document, stroke.Before, dirty);
    }

    private static void HistoryPaintUndoRedo()
    {
        var document = new TextureEditorDocument(RandomImage(100, 40));
        var history = new EditHistory();
        var start = (byte[])document.Original.Pixels.Clone();
        Stroke(document, history, 20, 200);
        var after = (byte[])document.Painted!.Pixels.Clone();
        var revision = document.Revision;
        var undone = history.Undo(document);
        var backToStart = document.Painted.Pixels.SequenceEqual(start) && document.Revision != revision && undone is { Stack: false, PreviewRect.IsEmpty: false };
        var preview = document.BasePreview.Pixels.SequenceEqual(TextureCompose.Downscale(document.Painted, TextureEditorDocument.PreviewEdge).Pixels);
        history.Redo(document);
        Require(backToStart && preview && document.Painted.Pixels.SequenceEqual(after) && history.CanUndo && !history.CanRedo,
            "history_paint_undo_redo: undo puts a stroke's texels back, redo paints them again, and the preview follows");
    }

    private static void HistoryFillStep()
    {
        var document = new TextureEditorDocument(Split());
        var history = new EditHistory();
        var edit = FloodFill.Run(document.BeginPaint(), 1, 1, FillColour(), 0, contiguous: true);
        document.MarkPainted(edit.Dirty);
        history.RecordPaint(document, edit.Before, edit.After, edit.Dirty);
        history.Undo(document);
        Require(document.Painted!.Pixels.SequenceEqual(Split().Pixels), "history_fill_step: a fill is one undo step");
    }

    private static void HistoryNewEditClearsRedo()
    {
        var document = new TextureEditorDocument(RandomImage(64, 32));
        var history = new EditHistory();
        Stroke(document, history, 10, 50);
        history.Undo(document);
        var couldRedo = history.CanRedo;
        Stroke(document, history, 40, 90);
        Require(couldRedo && !history.CanRedo && history.Undo(document) != null && history.Undo(document) == null,
            "history_new_edit_clears_redo: an edit after an undo drops what could be redone");
    }

    private static void HistoryStackSteps()
    {
        var document = new TextureEditorDocument(RandomImage(8, 8));
        var history = new EditHistory();
        var levels = new LevelsAdjustment { Target = ChannelTarget.A, White = .8f };
        var before = document.Snapshot();
        document.Stack.Add(levels);
        history.RecordStack(before, document.Snapshot());
        before = document.Snapshot();
        levels.White = .4f;
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.R });
        history.RecordStack(before, document.Snapshot());
        // The live objects change again; the history keeps its own copies.
        levels.White = .1f;
        var undone = history.Undo(document);
        var firstUndo = undone is { Stack: true } && document.Stack.Count == 1 && document.Stack[0] is LevelsAdjustment { White: .8f }
                        && !ReferenceEquals(document.Stack[0], levels);
        history.Undo(document);
        var empty = document.Stack.Count == 0;
        history.Redo(document);
        history.Redo(document);
        Require(firstUndo && empty && document.Stack.Count == 2 && document.Stack[0] is LevelsAdjustment { White: .4f } && document.Stack[1] is InvertAdjustment,
            "history_stack_steps: undo and redo put the adjustments back with their settings and order");
    }

    private static void HistoryCapDropsOldest()
    {
        var document = new TextureEditorDocument(RandomImage(200, 40));
        // Each stroke below touches one 64 x 40 tile, kept before and after: 20480 bytes a step.
        var history = new EditHistory(cap: 2 * 20480);
        Stroke(document, history, 10, 50);
        var afterFirst = (byte[])document.Painted!.Pixels.Clone();
        Stroke(document, history, 74, 90);
        Stroke(document, history, 138, 130);
        var bytes = history.Bytes;
        var two = history.Undo(document) != null && history.Undo(document) != null;
        Require(bytes == 2 * 20480 && two && history.Undo(document) == null && document.Painted.Pixels.SequenceEqual(afterFirst),
            "history_cap_drops_oldest: past the cap the oldest step drops and undo stops at the oldest kept one");
    }

    private static void HistoryClear()
    {
        var document = new TextureEditorDocument(RandomImage(32, 32));
        var history = new EditHistory();
        Stroke(document, history, 10, 50);
        history.Clear();
        Require(!history.CanUndo && !history.CanRedo && history.Bytes == 0 && history.Undo(document) == null,
            "history_clear: a cleared history has nothing to undo or redo");
    }

    // ---- Fill and picker (part 2a) ----

    /// <summary> 10 x 4: columns 0-3 grey 10, column 4 grey 200, columns 5-9 grey 10. </summary>
    private static RgbaImage Split()
    {
        var image = new RgbaImage(10, 4);
        for (var y = 0; y < 4; y++)
        for (var x = 0; x < 10; x++)
        {
            var v = (byte)(x == 4 ? 200 : 10);
            var p = (y * 10 + x) * 4;
            (image.Pixels[p], image.Pixels[p + 1], image.Pixels[p + 2], image.Pixels[p + 3]) = (v, v, v, 255);
        }
        return image;
    }

    private static BrushSettings FillColour(ChannelMask channels = ChannelMask.Rgb)
        => new() { Colour = (255, 0, 0, 0), Channels = channels };

    private static void FillContiguousStopsAtEdge()
    {
        var image = Split();
        FloodFill.Run(image, 1, 1, FillColour(), 0, contiguous: true);
        Require(At(image, 0, 0, 0) == 255 && At(image, 3, 3, 0) == 255 && At(image, 4, 1, 0) == 200 && At(image, 7, 1, 0) == 10 && At(image, 0, 0, 1) == 0,
            "fill_contiguous_stops_at_edge: a contiguous fill stops where the colour changes");
    }

    private static void FillGlobalReachesApart()
    {
        var image = Split();
        FloodFill.Run(image, 1, 1, FillColour(), 0, contiguous: false);
        Require(At(image, 0, 0, 0) == 255 && At(image, 7, 1, 0) == 255 && At(image, 4, 1, 0) == 200,
            "fill_global_reaches_apart: a fill that isn't contiguous fills every matching texel");
    }

    /// <summary> The editor finds a save that needs a look by phrases in the services' status, so those must still say them. </summary>
    private static void SaveNotes()
    {
        const string attention = "refresh needs attention: ", uncompressed = " (saved uncompressed: ";
        var services = Path.Combine(ResultCodeScenarios.RepositoryRoot(), "Dalamud-Plugin", "Services");
        Require(File.ReadAllText(Path.Combine(services, "PenumbraMods", "TextureModBackend.cs")).Contains(attention, StringComparison.Ordinal) &&
                File.ReadAllText(Path.Combine(services, "TextureEditService.cs")).Contains(uncompressed, StringComparison.Ordinal),
            "save_notes: the services still say what the editor looks for");
        Require(TextureEditorStatus.SaveNote(attention).Length > 0 && TextureEditorStatus.SaveNote(uncompressed).Length > 0 &&
                TextureEditorStatus.SaveNote("Texture saved and redrawn").Length == 0,
            "save_notes: a save Penumbra couldn't show or that stayed uncompressed is passed on, a plain one isn't");
    }

    private static void FillTolerance()
    {
        var tight = Image((10, 10, 10, 255), (14, 10, 10, 255));
        FloodFill.Run(tight, 0, 0, FillColour(), 3, contiguous: true);
        var loose = Image((10, 10, 10, 255), (14, 10, 10, 255));
        FloodFill.Run(loose, 0, 0, FillColour(), 4, contiguous: true);
        Require(At(tight, 1, 0, 0) == 14 && At(loose, 1, 0, 0) == 255,
            "fill_tolerance: a texel 4 away is left at tolerance 3 and filled at 4");
    }

    private static void FillLockedChannels()
    {
        // Differences in a locked channel don't stop the fill, and locked channels stay as they were.
        var image = Image((10, 10, 10, 255), (10, 90, 30, 40));
        FloodFill.Run(image, 0, 0, FillColour(ChannelMask.R), 0, contiguous: true);
        Require(image.Pixels.SequenceEqual(new byte[] { 255, 10, 10, 255, 255, 90, 30, 40 }),
            "fill_locked_channels: a red-only fill compares and writes red only");
    }

    private static void FillMask()
    {
        var image = Split();
        var mask = new byte[40];
        for (var y = 0; y < 4; y++)
            mask[y * 10 + 2] = mask[y * 10 + 3] = 255;
        FloodFill.Run(image, 1, 1, FillColour(), 0, contiguous: true, mask);
        Require(At(image, 1, 1, 0) == 10 && At(image, 2, 1, 0) == 255 && At(image, 3, 2, 0) == 255,
            "fill_mask: a fill paints only where the mask allows");
    }

    private static void FillBeforeTiles()
    {
        // Black, but for one texel in the edge tile (2,1): the fill changes that texel only.
        var image = new RgbaImage(130, 70);
        image.Pixels[(65 * 130 + 129) * 4] = 9;
        var kept = (byte[])image.Pixels.Clone();
        var edit = FloodFill.Run(image, 129, 65, FillColour(), 0, contiguous: true);
        var tile = edit.Before[PaintStroke.TileKey(2, 1)];
        Require(edit.Before.Keys.SequenceEqual([PaintStroke.TileKey(2, 1)]) && edit.Dirty == new PixelRect(129, 65, 1, 1)
                && tile.Length == 2 * 6 * 4 && tile[(1 * 2 + 1) * 4] == kept[(65 * 130 + 129) * 4],
            "fill_before_tiles: a fill keeps only the tiles it changes, as they were");
    }

    private static void PickerReadsBase()
    {
        var document = new TextureEditorDocument(Image((10, 20, 30, 40)));
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.Rgb });
        var unpainted = document.BasePixel(0, 0);
        document.BeginPaint().Pixels[0] = 99;
        Require(unpainted == (10, 20, 30, 40) && document.BasePixel(0, 0) == (99, 20, 30, 40),
            "picker_reads_base: the picker reads the painted texture under the adjustments");
    }

    // ---- Paint (part 2a) ----

    private static BrushSettings Brush(float size, float hardness, float opacity = 1, ChannelMask channels = ChannelMask.Rgb)
        => new() { Size = size, Hardness = hardness, Opacity = opacity, Colour = (255, 0, 0, 0), Channels = channels };

    private static byte At(RgbaImage image, int x, int y, int channel) => image.Pixels[(y * image.Width + x) * 4 + channel];

    private static void PaintHardness()
    {
        var hard = new TextureEditorDocument(new RgbaImage(32, 32));
        new PaintStroke(hard.BeginPaint(), hard.Original, Brush(16, 1), PaintTool.Brush).MoveTo(16, 16);
        var soft = new TextureEditorDocument(new RgbaImage(32, 32));
        new PaintStroke(soft.BeginPaint(), soft.Original, Brush(16, 0), PaintTool.Brush).MoveTo(16, 16);
        var h = hard.Painted!;
        var s = soft.Painted!;
        Require(At(h, 16, 16, 0) == 255 && At(h, 19, 16, 0) == 255 && At(h, 26, 16, 0) == 0,
            "paint_hardness_full: a hard brush paints full strength inside its radius and nothing outside");
        Require(At(s, 15, 15, 0) > At(s, 19, 15, 0) && At(s, 19, 15, 0) is > 0 and < 255 && At(s, 26, 15, 0) == 0,
            "paint_hardness_soft: a soft brush fades from its centre to its edge");
    }

    private static void PaintOpacityCapsPerStroke()
    {
        var document = new TextureEditorDocument(new RgbaImage(32, 32));
        var stroke = new PaintStroke(document.BeginPaint(), document.Original, Brush(12, 1, opacity: .5f), PaintTool.Brush);
        for (var i = 0; i < 20; i++)
            stroke.MoveTo(16 + (i % 2), 16);
        var once = At(document.Painted!, 16, 16, 0);
        var second = new PaintStroke(document.Painted!, document.Original, Brush(12, 1, opacity: .5f), PaintTool.Brush);
        second.MoveTo(16, 16);
        Require(once == 128 && At(document.Painted!, 16, 16, 0) == 192,
            "paint_opacity_caps_per_stroke: dabs of one stroke don't build up past its opacity; a second stroke does");
    }

    private static void PaintLockedChannelsIdentical()
    {
        var document = new TextureEditorDocument(RandomImage(64, 64));
        var stroke = new PaintStroke(document.BeginPaint(), document.Original, Brush(40, .5f, channels: ChannelMask.R | ChannelMask.A), PaintTool.Brush);
        stroke.MoveTo(10, 10);
        stroke.MoveTo(50, 50);
        var untouched = true;
        var changedRed = false;
        for (var i = 0; i < document.Original.Pixels.Length; i += 4)
        {
            untouched &= document.Painted!.Pixels[i + 1] == document.Original.Pixels[i + 1] && document.Painted.Pixels[i + 2] == document.Original.Pixels[i + 2];
            changedRed |= document.Painted.Pixels[i] != document.Original.Pixels[i];
        }
        Require(untouched && changedRed, "paint_locked_channels_identical: locked G and B stay byte-identical while R is painted");
    }

    private static void EraserBringsBackOriginal()
    {
        var document = new TextureEditorDocument(RandomImage(64, 64));
        var paint = new PaintStroke(document.BeginPaint(), document.Original, Brush(30, 1, channels: ChannelMask.All), PaintTool.Brush);
        paint.MoveTo(32, 32);
        var painted = At(document.Painted!, 32, 32, 0) == 255;
        var erase = new PaintStroke(document.Painted!, document.Original, Brush(30, 1, channels: ChannelMask.All), PaintTool.Eraser);
        erase.MoveTo(32, 32);
        var same = true;
        for (var y = 22; y < 42; y++)
        for (var x = 22; x < 42; x++)
            for (var c = 0; c < 4; c++)
                same &= At(document.Painted!, x, y, c) == At(document.Original, x, y, c);
        Require(painted && same, "eraser_brings_back_original: a full-strength eraser puts the original texels back");
    }

    private static void PaintMaskWeightZero()
    {
        var document = new TextureEditorDocument(new RgbaImage(32, 32));
        var mask = new byte[32 * 32];
        for (var y = 0; y < 32; y++)
        for (var x = 16; x < 32; x++)
            mask[y * 32 + x] = 255;
        new PaintStroke(document.BeginPaint(), document.Original, Brush(30, 1), PaintTool.Brush, mask).MoveTo(16, 16);
        Require(At(document.Painted!, 10, 16, 0) == 0 && At(document.Painted!, 20, 16, 0) == 255,
            "paint_mask_weight_zero: texels with mask weight 0 stay as they were");
    }

    private static void PaintBeforeTiles()
    {
        var document = new TextureEditorDocument(RandomImage(200, 130));
        var painted = document.BeginPaint();
        // Tiles are 64 texels: the first stroke covers x 55..75 and y 55..65, tiles (0,0), (1,0), (0,1) and (1,1).
        var first = new PaintStroke(painted, document.Original, Brush(10, 1), PaintTool.Brush);
        first.MoveTo(60, 60);
        first.MoveTo(70, 60);
        // The second covers x 195..199 and y 127..129: the edge tiles (3,1) and (3,2), 8 x 64 and 8 x 2.
        var second = new PaintStroke(painted, document.Original, Brush(4, 1), PaintTool.Brush);
        second.MoveTo(197, 129);
        var edge = second.Before[PaintStroke.TileKey(3, 2)];
        var edgeMatches = edge.Length == 8 * 2 * 4 && edge.AsSpan(0, 4).SequenceEqual(document.Original.Pixels.AsSpan((128 * 200 + 192) * 4, 4));
        Require(first.Before.Keys.Order().SequenceEqual(new[] { PaintStroke.TileKey(0, 0), PaintStroke.TileKey(1, 0), PaintStroke.TileKey(0, 1), PaintStroke.TileKey(1, 1) }.Order())
                && second.Before.Keys.Order().SequenceEqual(new[] { PaintStroke.TileKey(3, 1), PaintStroke.TileKey(3, 2) }.Order()) && edgeMatches,
            "paint_before_tiles: a stroke keeps each touched tile as it was, edge tiles cut to the image");
    }

    private static void PaintLongSegmentReachesEnd()
    {
        var document = new TextureEditorDocument(new RgbaImage(2048, 4));
        var stroke = new PaintStroke(document.BeginPaint(), document.Original, Brush(2, 1), PaintTool.Brush);
        stroke.MoveTo(1, 2);
        stroke.MoveTo(2046, 2);
        Require(At(document.Painted!, 1, 2, 0) == 255 && At(document.Painted!, 2046, 2, 0) == 255 && stroke.LastDabCount <= PaintStroke.MaxDabsPerMove,
            "paint_long_segment_reaches_end: a long move paints to its end within the dab limit");
    }

    private static void PaintDirtyPreviewMatchesDownscale()
    {
        var document = new TextureEditorDocument(RandomImage(2048, 1024));
        var stroke = new PaintStroke(document.BeginPaint(), document.Original, Brush(37, .3f, opacity: .7f, channels: ChannelMask.All), PaintTool.Brush);
        stroke.MoveTo(301, 507);
        stroke.MoveTo(1203, 333);
        var previewRect = document.MarkPainted(stroke.TakeDirty());
        var expected = TextureCompose.Downscale(document.Painted!, TextureEditorDocument.PreviewEdge);
        Require(document.BasePreview.Pixels.SequenceEqual(expected.Pixels) && !previewRect.IsEmpty && stroke.TakeDirty().IsEmpty,
            "paint_dirty_preview_matches_downscale: updating only the painted rect gives the same preview as a full downscale");
    }

    private static void PaintSmallImagePreviewIsPainted()
    {
        var document = new TextureEditorDocument(RandomImage(64, 64));
        var painted = document.BeginPaint();
        Require(ReferenceEquals(document.BasePreview, painted) && !ReferenceEquals(painted, document.Original) && painted.Pixels.SequenceEqual(document.Original.Pixels)
                && ReferenceEquals(document.BeginPaint(), painted),
            "paint_small_image_preview_is_painted: a texture that fits the preview shows its painted copy, made once");
    }

    private static void ComposeWithoutPaintUnchanged()
    {
        var document = new TextureEditorDocument(RandomImage(16, 16));
        var output = new RgbaImage(16, 16);
        document.ComposeFullInto(AlphaStack(), output);
        Require(document.Painted is null && ReferenceEquals(document.Base, document.Original) && ReferenceEquals(document.BasePreview, document.Preview)
                && output.Pixels.SequenceEqual(TextureCompose.Compose(document.Original, AlphaStack()).Pixels),
            "compose_without_paint_unchanged: with no paint the stack runs on the original, as in part 1");
    }

    private static void ComposeRectMatchesFull()
    {
        var source = RandomImage(40, 30);
        var full = TextureCompose.Compose(source, AlphaStack());
        var output = new RgbaImage(40, 30);
        Array.Fill(output.Pixels, (byte)7);
        var rect = new PixelRect(5, 4, 20, 10);
        TextureCompose.ComposeRectInto(source, AlphaStack(), output, rect);
        var ok = true;
        for (var y = 0; y < 30; y++)
        for (var x = 0; x < 40; x++)
            for (var c = 0; c < 4; c++)
                ok &= At(output, x, y, c) == (rect.Contains(x, y) ? At(full, x, y, c) : 7);
        Require(ok, "compose_rect_matches_full: composing a rect writes the full compose's texels there and nothing elsewhere");
    }

    private static void ComposeCropMatchesFull()
    {
        var source = RandomImage(40, 30);
        var full = TextureCompose.Compose(source, AlphaStack());
        var cropRect = new PixelRect(8, 6, 24, 16);
        var crop = new RgbaImage(24, 16);
        TextureCompose.ComposeCropInto(source, AlphaStack(), crop, cropRect, cropRect);
        var ok = true;
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 24; x++)
            for (var c = 0; c < 4; c++)
                ok &= At(crop, x, y, c) == At(full, x + 8, y + 6, c);
        Require(ok, "compose_crop_matches_full: the zoomed-in crop holds the full compose's texels of its rect");
        Array.Fill(crop.Pixels, (byte)7);
        // A paint rect that runs past the crop only updates the part inside it.
        TextureCompose.ComposeCropInto(source, AlphaStack(), crop, cropRect, new PixelRect(0, 0, 12, 10));
        ok = true;
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 24; x++)
            for (var c = 0; c < 4; c++)
                ok &= At(crop, x, y, c) == (x + 8 < 12 && y + 6 < 10 ? At(full, x + 8, y + 6, c) : 7);
        Require(ok, "compose_crop_dirty_rect: a dirty rect updates only its texels inside the crop");
    }

    private static void RevertDropsPaint()
    {
        var document = new TextureEditorDocument(RandomImage(16, 16));
        Stroke(document, new EditHistory(), 8, 50);
        var dirty = document.Dirty;
        document.Revert();
        Require(dirty && document.Painted is null && ReferenceEquals(document.BasePreview, document.Preview) && !document.Dirty,
            "revert_drops_paint: paint makes the document dirty; Revert drops it when nothing was saved");
    }

    private static void SwapFollowing()
    {
        Require(TextureSwapFollow.Follow(stored: true, detached: true, reached: true, nameMatches: true, holdsOurs: true) == SwapFollow.Reattach
                && TextureSwapFollow.Follow(stored: true, detached: false, reached: true, nameMatches: true, holdsOurs: true) == SwapFollow.Keep,
            "swap_reattach: a detached handle reached again with ours in it is attached again");
        Require(TextureSwapFollow.Follow(stored: true, detached: false, reached: true, nameMatches: true, holdsOurs: false) == SwapFollow.GameReplaced
                && TextureSwapFollow.Push(stored: false, detached: false, hasMatch: true, matchIsStored: false, matchTextureNull: false, matchHoldsOurs: false) == SwapPush.Bind,
            "swap_game_replaced: a handle holding another texture lets go of the original, and the next push binds afresh");
        Require(TextureSwapFollow.Follow(stored: true, detached: true, reached: true, nameMatches: false, holdsOurs: true) == SwapFollow.AddressReused,
            "swap_address_reused: a remembered handle under another file name is dropped without letting go of anything");
        Require(TextureSwapFollow.Follow(stored: true, detached: true, reached: false, nameMatches: false, holdsOurs: false) == SwapFollow.Detach
                && TextureSwapFollow.Restore(stored: true, detached: true) == SwapRestore.Leak
                && TextureSwapFollow.Restore(stored: true, detached: false) == SwapRestore.PutBack,
            "swap_restore_detached: a handle no actor reaches at restore is leaked, a reached one gets its original back");
        Require(TextureSwapFollow.Push(stored: false, detached: false, hasMatch: true, matchIsStored: false, matchTextureNull: false, matchHoldsOurs: true) == SwapPush.SkipOurs
                && TextureSwapFollow.Push(stored: true, detached: true, hasMatch: true, matchIsStored: false, matchTextureNull: false, matchHoldsOurs: true) == SwapPush.SkipOurs,
            "swap_skip_leaked: a matching handle that holds a texture of ours is never taken as the original");
        Require(TextureSwapFollow.Push(stored: true, detached: false, hasMatch: true, matchIsStored: true, matchTextureNull: false, matchHoldsOurs: true) == SwapPush.Swap
                && TextureSwapFollow.Push(stored: true, detached: true, hasMatch: true, matchIsStored: false, matchTextureNull: false, matchHoldsOurs: false) == SwapPush.LeakThenBind
                && TextureSwapFollow.Push(stored: true, detached: false, hasMatch: false, matchIsStored: false, matchTextureNull: false, matchHoldsOurs: false) == SwapPush.PutBackLost,
            "swap_push: the bound handle is swapped again, a detached one is left for a new match, an attached one is put back when nothing matches");
        Require(TextureSwapFollow.Push(stored: true, detached: false, hasMatch: true, matchIsStored: true, matchTextureNull: true, matchHoldsOurs: false) == SwapPush.Lost
                && TextureSwapFollow.Push(stored: false, detached: false, hasMatch: true, matchIsStored: false, matchTextureNull: true, matchHoldsOurs: false) == SwapPush.Lost,
            "swap_match_texture_null: a matching handle with no texture in it is Lost, bound or not");
        Require(TextureSwapFollow.Push(stored: true, detached: false, hasMatch: true, matchIsStored: false, matchTextureNull: false, matchHoldsOurs: false) == SwapPush.PutBackThenBind,
            "swap_put_back_then_bind: an attached handle gets its original back before another match is bound");

        var ours = new TextureStamp(1024, 1024, 0x1450, 1);
        var reused = ours with { Width = 512, Height = 512 };
        var gameMips = ours with { Mips = 11 };
        Require(TextureSwapFollow.IsOurs(0x1000, ours, 0x1000, ours)
                && !TextureSwapFollow.IsOurs(0x1000, reused, 0x1000, ours)
                && !TextureSwapFollow.IsOurs(0x1000, gameMips, 0x1000, ours)
                && !TextureSwapFollow.IsOurs(0x2000, ours, 0x1000, ours)
                && !TextureSwapFollow.IsOurs(0, default, 0, default),
            "swap_address_reused_stamp: the same address with another size or mip count is not ours");
        Require(TextureSwapFollow.Follow(stored: true, detached: true, reached: true, nameMatches: true,
                    holdsOurs: TextureSwapFollow.IsOurs(0x1000, reused, 0x1000, ours)) == SwapFollow.GameReplaced,
            "swap_address_reused_follow: a reached handle holding the game's texture at our old address is not re-attached");
        var leaked = new Dictionary<nint, TextureStamp> { [0x1000] = ours, [0x3000] = ours };
        var stillOurs = TextureSwapFollow.IsLeaked(leaked, 0x3000, ours);
        var reusedLeak = TextureSwapFollow.IsLeaked(leaked, 0x1000, reused);
        Require(stillOurs && !reusedLeak && !leaked.ContainsKey(0x1000) && leaked.ContainsKey(0x3000)
                && !TextureSwapFollow.IsLeaked(leaked, 0x1000, ours) && !TextureSwapFollow.IsLeaked(leaked, 0, ours),
            "swap_leaked_stamp: a leaked address holding another texture now is dropped and not taken for ours");
    }

    private static void PathMatch()
        => Require(TexturePathMatch.Matches("|abc_1|G:/Mods/Ring Mod/chara/x.tex", ["g:\\mods\\ring mod\\chara\\X.tex"])
                && !TexturePathMatch.Matches("chara/common/texture/x.tex", ["chara/common/texture/y.tex"])
                && !TexturePathMatch.Matches("", [""]),
            "path_match: a texture's file name matches its path whatever the prefix, slashes or case");

    private static void SnapshotIsIndependent()
    {
        var document = new TextureEditorDocument(Image((0, 0, 0, 128)));
        var threshold = new ThresholdAdjustment { Target = ChannelTarget.A, Cut = .5f };
        document.Stack.Add(threshold);
        var snapshot = document.Snapshot();
        threshold.Cut = .9f;
        document.Stack.Clear();
        var output = new RgbaImage(1, 1);
        document.ComposeFullInto(snapshot, output);
        Require(output.Pixels[3] == 255, "snapshot_is_independent: a snapshot keeps the stack as it was when taken");
    }

    private static void LevelsMapsBlackWhite()
    {
        TextureAdjustment[] stack = [new LevelsAdjustment { Target = ChannelTarget.A, Black = .2f, White = .6f, Gamma = 1 }];
        Require(Alpha(102, stack) == 128 && Alpha(40, stack) == 0 && Alpha(200, stack) == 255,
            "levels_maps_black_white: black .2 and white .6 map 102 to 128, 40 to 0 and 200 to 255");
    }

    private static void ThresholdCut062()
    {
        TextureAdjustment[] stack = [new ThresholdAdjustment { Target = ChannelTarget.A, Cut = .62f }];
        Require(Alpha(158, stack) == 0 && Alpha(159, stack) == 255, "threshold_cut_062: 158 falls below the cut, 159 reaches it");
    }

    private static void StackOrderMatters()
    {
        var levels = new LevelsAdjustment { Target = ChannelTarget.A, Black = .2f, White = .6f, Gamma = 1 };
        var threshold = new ThresholdAdjustment { Target = ChannelTarget.A, Cut = .5f };
        Require(Alpha(102, [levels, threshold]) == 255 && Alpha(102, [threshold, levels]) == 0,
            "stack_order_matters: each adjustment runs on the previous one's output");
    }

    private static void DisabledSkipped()
        => Require(Alpha(77, [new InvertAdjustment { Target = ChannelTarget.A, Enabled = false }]) == 77,
            "disabled_skipped: a disabled adjustment leaves the pixel unchanged");

    private static void RgbTargetSkipsAlpha()
        => Require(TextureCompose.Compose(Image((10, 20, 30, 40)), [new InvertAdjustment { Target = ChannelTarget.Rgb }]).Pixels
                .SequenceEqual(new byte[] { 245, 235, 225, 40 }),
            "rgb_target_skips_alpha: an RGB invert leaves alpha alone");

    private static void CopyChannel()
        => Require(TextureCompose.ComposePixel(Image((90, 0, 0, 255)),
                [new CopyChannelAdjustment { Target = Channel.A, Source = Channel.R }], 0, 0) == (90, 0, 0, 90),
            "copy_channel: alpha takes red's value");

    private static void HueRotates()
        => Require(TextureCompose.ComposePixel(Image((255, 0, 0, 255)), [new HueSaturationAdjustment { Hue = 120 }], 0, 0)
                == (0, 255, 0, 255),
            "hue_rotates: a 120 degree hue turn makes red green");

    private static void ComposeUntouchedChannelsIdentical()
    {
        var source = RandomImage(64, 64);
        var result = TextureCompose.Compose(source, AlphaStack());
        var identical = true;
        for (var i = 0; i < source.Pixels.Length; i += 4)
            identical &= source.Pixels[i] == result.Pixels[i] && source.Pixels[i + 1] == result.Pixels[i + 1]
                && source.Pixels[i + 2] == result.Pixels[i + 2];
        Require(identical, "compose_untouched_channels_identical: an alpha-only stack keeps R, G and B byte-identical");
    }

    private static void ComposePixelMatchesFull()
    {
        var source = RandomImage(64, 64);
        var stack = AlphaStack();
        var full = TextureCompose.Compose(source, stack);
        var at = (7 * 64 + 13) * 4;
        Require(TextureCompose.ComposePixel(source, stack, 13, 7)
                == (full.Pixels[at], full.Pixels[at + 1], full.Pixels[at + 2], full.Pixels[at + 3]),
            "compose_pixel_matches_full: one pixel composes the same as the whole image");
    }

    /// <summary>
    /// The whole image, a rect and a crop against <see cref="TextureCompose.ComposePixel"/>, which runs every card on its own texel: hand-picked
    /// stacks, then seeded random ones over every kind of card.
    /// </summary>
    private static void ComposeMatchesEachPixel()
    {
        const int width = 23, height = 17;
        var source = RandomImage(width, height);
        // Every byte value turns up in every channel.
        for (var i = 0; i < 256; i++)
            for (var c = 0; c < 4; c++)
                source.Pixels[i * 4 + c] = (byte)(i * (2 * c + 1) + c);
        var layer = RandomImage(width, height);
        LevelsAdjustment Levels(ChannelTarget target, float black, float white, float gamma) => new() { Target = target, Black = black, White = white, Gamma = gamma };
        CopyChannelAdjustment Copy(Channel to, Channel from) => new() { Target = to, Source = from };
        InvertAdjustment Invert(ChannelTarget target) => new() { Target = target };
        var hue = new HueSaturationAdjustment { Hue = 77, Saturation = 1.3f, Brightness = .8f };

        (string Name, TextureAdjustment[] Stack)[] cases =
        [
            ("an empty stack", []),
            ("only disabled cards", [new InvertAdjustment { Target = ChannelTarget.Rgb, Enabled = false }, new HueSaturationAdjustment { Hue = 90, Enabled = false }]),
            ("Levels on RGB", [Levels(ChannelTarget.Rgb, .1f, .8f, 1.7f)]),
            ("Levels with Black above White", [Levels(ChannelTarget.Rgb, .7f, .2f, .6f)]),
            ("a copy, then a card on the channel it was copied from", [Copy(Channel.A, Channel.R), Invert(ChannelTarget.R)]),
            ("a copy, then a card on the copy", [Copy(Channel.A, Channel.R), Levels(ChannelTarget.A, .2f, .6f, 1)]),
            ("a card, then a copy, then a card on both", [Levels(ChannelTarget.R, .2f, .9f, 1.4f), Copy(Channel.G, Channel.R), Invert(ChannelTarget.Rgb)]),
            ("a chain of copies", [Copy(Channel.G, Channel.R), Copy(Channel.B, Channel.G), Copy(Channel.A, Channel.B)]),
            ("red and blue swapped through alpha", [Copy(Channel.A, Channel.R), Copy(Channel.R, Channel.B), Copy(Channel.B, Channel.A)]),
            ("a channel copied onto itself", [Copy(Channel.G, Channel.G), Invert(ChannelTarget.G)]),
            ("a channel no project should hold, read as alpha", [Copy((Channel)9, Channel.R), Copy(Channel.G, (Channel)9), Invert((ChannelTarget)9)]),
            ("cards after a hue card", [Levels(ChannelTarget.Rgb, .1f, .9f, 1.2f), hue, Invert(ChannelTarget.R), Copy(Channel.A, Channel.G)]),
            ("an overlay after a card", [Invert(ChannelTarget.G), Overlay(layer, OverlayBlend.Multiply, .7f, ChannelMask.All, OverlayMirror.Both), Levels(ChannelTarget.A, 0, .5f, 1)]),
        ];
        foreach (var (name, stack) in cases)
            Require(MatchesEachPixel(source, stack), $"compose_matches_each_pixel: {name}");

        var random = new Random(20261222);
        ChannelTarget Target() => (ChannelTarget)random.Next(5);
        var wrong = new List<int>();
        for (var run = 0; run < 200; run++)
        {
            var stack = new TextureAdjustment[random.Next(7)];
            for (var i = 0; i < stack.Length; i++)
            {
                stack[i] = random.Next(8) switch
                {
                    0 or 1 => Levels(Target(), random.NextSingle(), random.NextSingle(), .2f + 3 * random.NextSingle()),
                    2 => new ThresholdAdjustment { Target = Target(), Cut = random.NextSingle() },
                    3 => Invert(Target()),
                    4 => new FillAdjustment { Target = Target(), Value = 1.4f * random.NextSingle() - .2f },
                    5 => Copy((Channel)random.Next(4), (Channel)random.Next(4)),
                    6 => new HueSaturationAdjustment { Hue = 360 * random.NextSingle(), Saturation = 2 * random.NextSingle(), Brightness = 2 * random.NextSingle() },
                    _ => Overlay(layer, (OverlayBlend)random.Next(3), random.NextSingle(), (ChannelMask)random.Next(16), (OverlayMirror)random.Next(3)),
                };
                stack[i].Enabled = random.Next(5) > 0;
            }
            if (!MatchesEachPixel(source, stack))
                wrong.Add(run);
        }
        Require(wrong.Count == 0, $"compose_matches_each_pixel: 200 random stacks ({string.Join(", ", wrong)})");

        // Composing an image over itself: a texel's channels are all read before any is written.
        var onto = new RgbaImage(width, height, (byte[])source.Pixels.Clone());
        TextureAdjustment[] swap = [Copy(Channel.A, Channel.R), Copy(Channel.R, Channel.B), Copy(Channel.B, Channel.A)];
        TextureCompose.ComposeInto(onto, swap, onto);
        Require(onto.Pixels.SequenceEqual(TextureCompose.Compose(source, swap).Pixels), "compose_matches_each_pixel: an image composed over itself");
    }

    /// <summary> Composing the image, a rect of it and a crop all give what <see cref="TextureCompose.ComposePixel"/> does, and write nothing else. </summary>
    private static bool MatchesEachPixel(RgbaImage source, TextureAdjustment[] stack)
    {
        var (width, height) = (source.Width, source.Height);
        var full = TextureCompose.Compose(source, stack);
        var rect = new PixelRect(5, 4, 11, 9);
        var inRect = new RgbaImage(width, height);
        Array.Fill(inRect.Pixels, (byte)7);
        TextureCompose.ComposeRectInto(source, stack, inRect, rect);
        var cropRect = new PixelRect(3, 2, 12, 10);
        var crop = new RgbaImage(cropRect.Width, cropRect.Height);
        Array.Fill(crop.Pixels, (byte)7);
        TextureCompose.ComposeCropInto(source, stack, crop, cropRect, rect);
        (byte, byte, byte, byte) Texel(RgbaImage image, int x, int y) => (At(image, x, y, 0), At(image, x, y, 1), At(image, x, y, 2), At(image, x, y, 3));
        var ok = true;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var expected = TextureCompose.ComposePixel(source, stack, x, y);
            ok &= Texel(full, x, y) == expected && Texel(inRect, x, y) == (rect.Contains(x, y) ? expected : (7, 7, 7, 7));
            if (cropRect.Contains(x, y))
                ok &= Texel(crop, x - cropRect.X, y - cropRect.Y) == (rect.Contains(x, y) ? expected : (7, 7, 7, 7));
        }
        return ok;
    }

    private static void ComposeIntoReusesBuffer()
    {
        var source = Image((10, 20, 30, 40));
        var output = new RgbaImage(1, 1);
        var buffer = output.Pixels;
        TextureCompose.ComposeInto(source, [new InvertAdjustment { Target = ChannelTarget.Rgb }], output);
        TextureCompose.ComposeInto(source, [new FillAdjustment { Target = ChannelTarget.A, Value = 1 }], output);
        Require(ReferenceEquals(output.Pixels, buffer) && output.Pixels.SequenceEqual(new byte[] { 10, 20, 30, 255 }),
            "compose_into_reuses_buffer: composing again writes the second result into the same array");
    }

    private static void PreviewLongEdge1024()
    {
        var wide = new TextureEditorDocument(new RgbaImage(4096, 2048));
        var small = new TextureEditorDocument(new RgbaImage(512, 512));
        Require(wide.Preview.Width == 1024 && wide.Preview.Height == 512 && small.Preview.Width == 512 && small.Preview.Height == 512,
            "preview_long_edge_1024: the preview fits 1024 on the long edge and keeps smaller images as they are");
    }

    private static void DocumentDirtyAndRevert()
    {
        var document = new TextureEditorDocument(RandomImage(8, 8));
        var cleanAtStart = !document.Dirty;
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.A });
        var dirtyAfterEdit = document.Dirty;
        document.Revert();
        Require(cleanAtStart && dirtyAfterEdit && document.Stack.Count == 0 && !document.Dirty,
            "document_dirty_and_revert: an edit makes the document dirty, and Revert before any save clears it");
    }

    // ---- What a save leaves ----

    /// <summary> An adjustment added as one undo step. </summary>
    private static void Add(TextureEditorDocument document, EditHistory history, TextureAdjustment adjustment)
    {
        var before = document.Snapshot();
        document.Stack.Add(adjustment);
        history.RecordStack(before, document.Stack);
    }

    /// <summary> What the document shows, at full size. </summary>
    private static byte[] Shown(TextureEditorDocument document) => TextureCompose.Compose(document.Base, document.Snapshot()).Pixels;

    /// <summary> The preview is what a full downscale of the painted copy gives. </summary>
    private static bool PreviewFollows(TextureEditorDocument document)
        => document.BasePreview.Pixels.SequenceEqual(TextureCompose.Downscale(document.Base, TextureEditorDocument.PreviewEdge).Pixels);

    private static void SaveKeepsLayersAndHistory()
    {
        var original = RandomImage(200, 40);
        var document = new TextureEditorDocument(original);
        var history = new EditHistory();
        Stroke(document, history, 20, 200);
        Add(document, history, new InvertAdjustment { Target = ChannelTarget.R });
        var shown = Shown(document);
        document.MarkSaved(document.Snapshot());
        Require(!document.Dirty && document.Stack is [InvertAdjustment] && document.Painted != null && ReferenceEquals(document.Original, original)
                && Shown(document).SequenceEqual(shown),
            "save_keeps_layers: after a save the original, the paint and the adjustments are still there, and nothing is left to save");
        history.Undo(document);
        var stepBack = document.Dirty;
        history.Undo(document);
        var further = document.Dirty;
        history.Redo(document);
        history.Redo(document);
        Require(stepBack && further && !document.Dirty && Shown(document).SequenceEqual(shown),
            "save_keeps_history: undoing past the save leaves something to save, and redoing up to it nothing");
    }

    private static void DirtyByContent()
    {
        var document = new TextureEditorDocument(RandomImage(200, 40));
        var history = new EditHistory();
        var levels = new LevelsAdjustment { Target = ChannelTarget.A, White = .8f };
        document.Stack.Add(levels);
        document.MarkSaved(document.Snapshot());
        levels.White = .4f;
        var changed = document.Dirty;
        levels.White = .8f;
        var back = !document.Dirty;
        // The same dab twice: the second changes nothing.
        Stroke(document, history, 20, 200);
        document.MarkSaved(document.Snapshot());
        Stroke(document, history, 20, 200);
        var same = !document.Dirty;
        Stroke(document, history, 100, 90);
        var painted = document.Dirty;
        history.Undo(document);
        Require(changed && back && same && painted && !document.Dirty,
            "dirty_by_content: only what differs from the last save counts as unsaved");
        var overlay = new OverlayAdjustment(new OverlayLayer("Ring Mod overlay.png", new RgbaImage(200, 40)));
        document.Stack.Add(overlay);
        document.MarkSaved(document.Snapshot());
        overlay.Layer = new OverlayLayer("Ring Mod overlay.png", new RgbaImage(200, 40));
        Require(document.Dirty, "dirty_other_layer: another image in an overlay's card is something to save");

        // What the model on screen says about the texture, for an overlay it may not matter to.
        bool Differs(OverlayMirror mirror, ChannelMask paints, bool normal, bool shared)
        {
            overlay.Mirror = mirror;
            overlay.Paints = paints;
            overlay.NormalMap = overlay.MirrorShared = false;
            document.MarkSaved(document.Snapshot());
            overlay.NormalMap = normal;
            overlay.MirrorShared = shared;
            return document.Dirty;
        }
        Require(!Differs(OverlayMirror.Off, ChannelMask.All, true, true) && !Differs(OverlayMirror.Both, ChannelMask.G | ChannelMask.A, true, false),
            "dirty_model_verdict: what the model says about a texture isn't an edit where it changes nothing an overlay shows");
        Require(Differs(OverlayMirror.Both, ChannelMask.R, true, false) && Differs(OverlayMirror.Other, ChannelMask.All, false, true),
            "dirty_model_verdict_shown: it is one where the overlay shows it");
        overlay.MirrorShared = overlay.NormalMap = true;
        overlay.Mirror = OverlayMirror.Both;
        document.MarkSaved(document.Snapshot());
        overlay.NormalMap = false;
        Require(!document.Dirty, "dirty_model_verdict: nor on a texture both sides share, which is never mirrored");
    }

    private static void RevertGoesToLastSave()
    {
        // Larger than the preview, so it has one of its own.
        var document = new TextureEditorDocument(RandomImage(2048, 40));
        var history = new EditHistory();
        Stroke(document, history, 20, 200);
        var levels = new LevelsAdjustment { Target = ChannelTarget.A, White = .8f };
        Add(document, history, levels);
        var saved = Shown(document);
        document.MarkSaved(document.Snapshot());
        Stroke(document, history, 22, 90);
        Stroke(document, history, 700, 90);
        levels.White = .3f;
        document.Stack.Add(new InvertAdjustment());
        document.Revert();
        history.Clear();
        Require(!document.Dirty && document.Stack is [LevelsAdjustment { White: .8f }] && Shown(document).SequenceEqual(saved) && PreviewFollows(document),
            "revert_goes_to_last_save: Revert brings back the paint and adjustments of the last save, its preview too");
        document.Stack.Clear();
        Require(document.Dirty, "revert_goes_to_last_save: the next edit counts as unsaved again");
        document.Revert();
        Require(Shown(document).SequenceEqual(saved), "revert_goes_to_last_save: a second Revert goes to the same save");

        // Undone past the save, painted again, saved again.
        Stroke(document, history, 300, 60);
        Stroke(document, history, 305, 61);
        saved = Shown(document);
        document.MarkSaved(document.Snapshot());
        history.Undo(document);
        history.Undo(document);
        Stroke(document, history, 310, 62);
        document.Revert();
        Require(Shown(document).SequenceEqual(saved) && PreviewFollows(document) && !document.Dirty,
            "revert_after_undo_past_save: Revert goes to the last save also after undoing past it");

        // Nothing was painted when it was saved.
        document = new TextureEditorDocument(RandomImage(64, 64));
        document.Stack.Add(new InvertAdjustment());
        document.MarkSaved(document.Snapshot());
        Stroke(document, new EditHistory(), 20, 200);
        document.Revert();
        Require(document.Painted is null && document.Stack.Count == 1 && !document.Dirty,
            "revert_unpainted_save: paint since a save without any goes with Revert");
    }

    private static void RevertRestoresLayerPaint()
    {
        var document = new TextureEditorDocument(RandomImage(2048, 64));
        var layer = new OverlayLayer("Ring Mod overlay.png", new RgbaImage(2048, 64));
        document.Stack.Add(new OverlayAdjustment(layer));
        var history = new EditHistory();
        void Paint(float x)
        {
            var stroke = PaintStroke.OnLayer(layer.Full, new BrushSettings { Size = 20, Hardness = 1, Colour = (255, 0, 0, 255) }, PaintTool.Brush);
            stroke.MoveTo(x, 30);
            var dirty = stroke.TakeDirty();
            layer.RefreshPreview(dirty);
            history.RecordPaint(document, stroke.Before, dirty, layer);
        }
        Paint(500);
        document.MarkSaved(document.Snapshot());
        var saved = (byte[])layer.Full.Pixels.Clone();
        Paint(505);
        Paint(900);
        var painted = document.Dirty;
        history.Undo(document);
        history.Undo(document);
        var back = !document.Dirty;
        history.Undo(document);
        var past = document.Dirty;
        Paint(1200);
        document.Revert();
        Require(painted && back && past && !document.Dirty && layer.Full.Pixels.SequenceEqual(saved)
                && layer.Preview.Pixels.SequenceEqual(TextureCompose.Downscale(layer.Full, TextureEditorDocument.PreviewEdge, premultiplied: true).Pixels),
            "revert_restores_layer_paint: paint on an overlay counts as unsaved, and Revert brings back the layer of the last save");
        document.Stack.Clear();
        document.Revert();
        Require(document.Stack is [OverlayAdjustment { Layer: var held }] && held == layer, "revert_restores_layer_paint: a deleted overlay comes back with its layer");
    }

    /// <summary> What compression does to an image: every 4 x 4 block moves toward its first texel, so doing it again moves it further. </summary>
    private static RgbaImage Compressed(RgbaImage image)
    {
        var result = new RgbaImage(image.Width, image.Height);
        for (var i = 0; i < image.Pixels.Length; i++)
        {
            var (x, y) = (i / 4 % image.Width, i / 4 / image.Width);
            result.Pixels[i] = (byte)((image.Pixels[i] * 3 + image.Pixels[((y & ~3) * image.Width + (x & ~3)) * 4 + i % 4]) / 4);
        }
        return result;
    }

    private static void SavesDoNotAddUp()
    {
        RgbaImage Save(TextureEditorDocument document)
        {
            var stack = document.Snapshot();
            var image = new RgbaImage(document.Original.Width, document.Original.Height);
            document.ComposeFullInto(stack, image);
            document.MarkSaved(stack);
            return Compressed(image);
        }
        var once = new TextureEditorDocument(RandomImage(256, 64));
        once.Stack.Add(new InvertAdjustment { Target = ChannelTarget.R });
        var single = Save(once);
        var document = new TextureEditorDocument(RandomImage(256, 64));
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.R });
        var history = new EditHistory();
        var last = Save(document);
        for (var i = 0; i < 4; i++)
        {
            Stroke(document, history, 10 + i, (byte)(50 + i));
            last = Save(document);
        }
        var far = true;
        for (var y = 0; y < 64; y++)
            far &= last.Pixels.AsSpan((y * 256 + 64) * 4, 192 * 4).SequenceEqual(single.Pixels.AsSpan((y * 256 + 64) * 4, 192 * 4));
        Require(far && !last.Pixels.SequenceEqual(single.Pixels),
            "saves_do_not_add_up: after five saves with a small change each, the rest is as a single save leaves it");
    }
    private static void ScheduleWaitsOneSecond()
    {
        var schedule = new LiveUpdateSchedule();
        schedule.Changed(0);
        var early = schedule.TakeDue(999);
        schedule.Changed(500);
        var restarted = schedule.TakeDue(1400);
        var due = schedule.TakeDue(1500);
        var once = schedule.TakeDue(1600);
        var pendingAfter = schedule.Pending;
        schedule.Changed(2000);
        schedule.Cancel();
        var cancelled = schedule.TakeDue(5000);
        Require(!early && !restarted && due && !once && !pendingAfter && !cancelled,
            "schedule_waits_one_second: an update is due once, a second after the last change, and cancel drops it");
    }

    private static TextureAdjustment[] AlphaStack()
        => [new LevelsAdjustment { Target = ChannelTarget.A, Black = .1f, White = .9f, Gamma = 1.3f },
            new ThresholdAdjustment { Target = ChannelTarget.A, Cut = .62f }];

    private static byte Alpha(byte alpha, IReadOnlyList<TextureAdjustment> stack)
        => TextureCompose.ComposePixel(Image((0, 0, 0, alpha)), stack, 0, 0).A;

    private static RgbaImage Image(params (byte r, byte g, byte b, byte a)[] pixels)
    {
        var image = new RgbaImage(pixels.Length, 1);
        for (var i = 0; i < pixels.Length; i++)
        {
            image.Pixels[i * 4] = pixels[i].r;
            image.Pixels[i * 4 + 1] = pixels[i].g;
            image.Pixels[i * 4 + 2] = pixels[i].b;
            image.Pixels[i * 4 + 3] = pixels[i].a;
        }
        return image;
    }

    private static RgbaImage RandomImage(int width, int height)
    {
        var image = new RgbaImage(width, height);
        new Random(1234).NextBytes(image.Pixels);
        return image;
    }
}
