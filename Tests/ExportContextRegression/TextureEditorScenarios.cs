using InstantEdit.Services.Materials;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;
using InstantEdit.Services.TextureEditor;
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
        ComposeIntoReusesBuffer();
        PreviewLongEdge1024();
        DocumentDirtyRevertReplace();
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
        history.RecordPaint(document.Painted!, stroke.Before, dirty);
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
        history.RecordPaint(document.Painted!, edit.Before, edit.Dirty);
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
        new PaintStroke(document.BeginPaint(), document.Original, Brush(8, 1), PaintTool.Brush).MoveTo(8, 8);
        document.MarkPainted(new PixelRect(0, 0, 16, 16));
        var dirty = document.Dirty;
        document.Revert();
        var reverted = document.Painted is null && ReferenceEquals(document.BasePreview, document.Preview) && !document.Dirty;
        document.BeginPaint();
        document.ReplaceOriginal(RandomImage(16, 16));
        Require(dirty && reverted && document.Painted is null, "revert_drops_paint: paint makes the document dirty; Revert and a save drop it");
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

    private static void DocumentDirtyRevertReplace()
    {
        var document = new TextureEditorDocument(RandomImage(8, 8));
        var cleanAtStart = !document.Dirty;
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.A });
        document.Touch();
        var dirtyAfterEdit = document.Dirty;
        document.Revert();
        var revertCleared = document.Stack.Count == 0 && !document.Dirty;
        document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.A });
        document.Touch();
        var saved = RandomImage(8, 8);
        document.ReplaceOriginal(saved);
        Require(cleanAtStart && dirtyAfterEdit && revertCleared && ReferenceEquals(document.Original, saved)
                && document.Stack.Count == 0 && !document.Dirty,
            "document_dirty_revert_replace: edits make the document dirty, revert and replace make it clean");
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
