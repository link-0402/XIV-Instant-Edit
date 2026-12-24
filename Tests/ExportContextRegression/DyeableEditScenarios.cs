using System.Numerics;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using Newtonsoft.Json;
using static InstantEdit.TestSupport.Assertions;

/// <summary> A dyeable diffuse's parts changed by hand: picking areas, moving, splitting and numbering them, and keeping that through a save. </summary>
internal static class DyeableEditScenarios
{
    public static void Run()
    {
        WithoutEditsNothingChanges();
        ClicksPickAreas();
        AnAreaBecomesAPart();
        AWholePartMerges();
        TexelsMovedBackLeaveNoEdit();
        PairsAreChosen();
        APartSplitsByColour();
        EditsOutliveTheGrouping();
        MasksMoveWhole();
        MasksOfOneNameStayApart();
        AreasThatJoinedOnePartStayTogether();
        AtMostSixteenParts();
        ThePreviewIsTheBuild();
        EditsAreSaved();
        TheKeyFollowsTheEdits();
    }

    // ── A shaded white fabric (x 8 to 167) with three black strokes, and a black rim (x 184 to 247), rows 8 to 247 ──

    private const int Size = 256;

    private static int[] TopDomain()
    {
        var domain = new int[Size * Size];
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                domain[y * Size + x] = y is < 8 or > 247 ? -1 : x is >= 8 and <= 167 ? 0 : x is >= 184 and <= 247 ? 1 : -1;
        return domain;
    }

    private static bool Letter(int x, int y) => y is >= 40 and <= 200 && x is >= 40 and <= 42 or >= 80 and <= 82 or >= 120 and <= 122;

    private static DecodedTexture Top() => Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : new Vector3(1f - 0.25f * y / (Size - 1)), Size, Size);

    private static DyeablePartMask Belt()
        => new("Belt", Enumerable.Range(0, Size * Size).Select(i => i % Size is >= 8 and <= 167 && i / Size is >= 210 and <= 230).ToArray(), DyeablePick.Auto);

    private static DyeableSplit Split(float slider = DyeableParts.DefaultSlider, params DyeablePartMask[] masks)
        => DyeableParts.Split(Top(), TopDomain(), DyeableParts.Tolerance(slider), masks);

    private static DyeableEditing Editing(DyeableSplit split, DyeableEdits? edits = null)
    {
        var editing = new DyeableEditing(edits);
        editing.Show(DyeableView.Of(split, edits)!);
        return editing;
    }

    /// <summary> What the popup does after an edit: shows the parts made from the edits as they are now. </summary>
    private static DyeableAnalysis Shown(DyeableEditing editing)
    {
        editing.Show(DyeableView.Of(editing.View!.Split, editing.Edits)!);
        return editing.View!.Analysis;
    }

    private static void Pick(DyeableEditing editing, int x, int y, bool add = false) => editing.PickAt((x + 0.5f) / Size, (y + 0.5f) / Size, add);

    private static int PairAt(DyeableAnalysis a, int x, int y) => a.PairOfTexel[y * a.Width + x];

    private static DyeablePart PartAt(DyeableAnalysis a, int x, int y) => a.Parts.Single(p => p.Pair == PairAt(a, x, y));

    // probes: the fabric, the strokes and the rim
    private static readonly (int X, int Y) Fabric = (60, 100), Stroke1 = (41, 100), Stroke2 = (81, 100), Stroke3 = (121, 100), Rim = (210, 100);

    private static int At(DyeableAnalysis a, (int X, int Y) probe) => PairAt(a, probe.X, probe.Y);

    private static void WithoutEditsNothingChanges()
    {
        foreach (var masks in new[] { Array.Empty<DyeablePartMask>(), [Belt()] })
        {
            var split = Split(masks: masks);
            var full = DyeableParts.Finish(split, null);
            var preview = DyeableView.Of(split, null)!.Analysis;
            Check(full.Map == null && preview.Map != null && full.Parts.SequenceEqual(preview.Parts) && full.PairOfTexel.SequenceEqual(preview.PairOfTexel)
                  && full.Parts.All(p => !p.Edited),
                $"hand edits: without any, the preview has the build's parts and texels ({masks.Length} masks)");
        }
        var nothing = DyeableParts.Split(Top(), Enumerable.Repeat(-1, Size * Size).ToArray(), DyeableParts.Tolerance(0.5f));
        Check(DyeableView.Of(nothing, null) == null && DyeableParts.Finish(nothing, null).Parts.Count == 0, "hand edits: a diffuse without used texels has no parts to edit");
    }

    private static void ClicksPickAreas()
    {
        var editing = Editing(Split());
        Check(!editing.Selection.Any && !editing.CanSplit && !editing.CanUndo, "hand edits: nothing is selected at first");
        Pick(editing, Stroke2.X, Stroke2.Y);
        var one = editing.Selection;
        Check(one is { Areas: 1, Whole: null } && one.Some.Count == 1 && one.All.Count == 0 && Math.Abs(one.Share - 161f * 3 / (224 * 240)) < 1e-4f,
            $"hand edits: a click picks one stroke, not the other strokes ({one.Areas} areas, {one.Share:P2})");
        Pick(editing, Stroke1.X, Stroke1.Y, add: true);
        Check(editing.Selection.Areas == 2, "hand edits: Ctrl+click adds an area");
        Pick(editing, Stroke3.X, Stroke3.Y, add: true);
        Check(editing.Selection is { Areas: 3, Whole: not null }, "hand edits: every area of a part is the whole part");
        Pick(editing, Stroke1.X, Stroke1.Y, add: true);
        Check(editing.Selection.Areas == 2, "hand edits: Ctrl+click on a picked area takes it out");
        Pick(editing, 176, 100, add: true);
        Check(editing.Selection.Areas == 2, "hand edits: Ctrl+click on nothing keeps the selection");
        Pick(editing, Rim.X, Rim.Y);
        Check(editing.Selection.Areas == 1 && editing.Selection.Whole == At(editing.View!.Analysis, Rim), "hand edits: a click replaces the selection");
        Pick(editing, 176, 100);
        Check(!editing.Selection.Any, "hand edits: a click on nothing clears it");
        editing.PickAt(-1, 0.5f, false);
        editing.PickAt(1f, 1f, false);
        Check(!editing.Selection.Any, "hand edits: a point outside the picture is nothing");

        var strokes = At(editing.View!.Analysis, Stroke1);
        editing.PickPart(strokes, false);
        Check(editing.Selection.Whole == strokes && editing.Selection.Areas == 3, "hand edits: a list row picks the whole part");
        editing.PickPart(At(editing.View.Analysis, Rim), true);
        Check(editing.Selection.Whole == null && editing.Selection.All.Count == 2, "hand edits: Ctrl+click adds a whole part");
        editing.PickPart(strokes, true);
        editing.PickPart(At(editing.View.Analysis, Rim), false);
        Check(!editing.Selection.Any, "hand edits: a second click on the only picked part clears it");
    }

    private static void AnAreaBecomesAPart()
    {
        var editing = Editing(Split());
        var before = editing.View!.Analysis;
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveToNew();
        var after = Shown(editing);
        Check(after.Parts.Count == 4 && At(after, Stroke2) == 3 && PartAt(after, Stroke2.X, Stroke2.Y).Edited
              && new[] { Fabric, Stroke1, Stroke3, Rim }.All(p => At(after, p) == At(before, p)),
            $"hand edits: a stroke becomes a part of its own on the first free pair, and nothing else changes ({after.Parts.Count} parts)");
        Check(after.Parts.Count(p => p.Edited) == 1 && Math.Abs(after.Parts.Sum(p => p.Share) - 1f) < 0.001f && after.Parts.Select(p => p.DyeChannel).Count(c => c >= 0) == 2,
            "hand edits: only that part says so, shares still fill the texture, and each dye is given once");
        Check(editing.Selection.Whole == 3, "hand edits: the new part stays selected");
        var edits = editing.Edits;
        editing.MoveToNew();
        Check(ReferenceEquals(edits, editing.Edits), "hand edits: a whole part can't become a new one");
        editing.Undo();
        Check(editing.Edits == null && !editing.CanUndo && !editing.Selection.Any && Shown(editing).Parts.SequenceEqual(before.Parts), "hand edits: undo gives the parts back");

        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveTo(At(before, Rim));
        var joined = Shown(editing);
        Check(joined.Parts.Count == 3 && At(joined, Stroke2) == At(joined, Rim) && At(joined, Stroke1) == At(before, Stroke1), "hand edits: a stroke moves into the rim's part");
        editing.Reset();
        Check(editing.Edits == null && editing.CanUndo && Shown(editing).Parts.SequenceEqual(before.Parts), "hand edits: reset drops every edit");
        editing.Undo();
        Check(Shown(editing).Parts.SequenceEqual(joined.Parts), "hand edits: undo brings them back");
    }

    private static void AWholePartMerges()
    {
        var editing = Editing(Split());
        var before = editing.View!.Analysis;
        int fabric = At(before, Fabric), rim = At(before, Rim), strokes = At(before, Stroke1);
        editing.PickPart(rim, false);
        editing.MoveTo(fabric);
        var merged = Shown(editing);
        Check(merged.Parts.Count == 2 && At(merged, Rim) == fabric && At(merged, Stroke1) == strokes && merged.Parts.All(p => p.Pair != rim),
            "hand edits: a whole part merges into another, and the rest keep their pairs");
        Check(DyeableTextures.IndexTexture(DyeableParts.Finish(editing.View!.Split, editing.Edits)).Length > 0, "hand edits: an index is made from pairs with a gap");
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveToNew();
        Check(At(Shown(editing), Stroke2) == rim, "hand edits: the next new part takes the pair that came free");

        // everything into one part: one pair is left, and the strokes are inside nothing
        editing.ClearSelection();
        editing.PickPart(rim, false);
        editing.PickPart(strokes, true);
        editing.MoveTo(fabric);
        var single = Shown(editing);
        Check(single.Parts is [{ InsidePair: null, DyeChannel: 0 }] && Math.Abs(single.Parts[0].Share - 1f) < 1e-4f, "hand edits: every part merged leaves one, inside nothing, on Dye 1");
    }

    private static void TexelsMovedBackLeaveNoEdit()
    {
        var editing = Editing(Split());
        var before = editing.View!.Analysis;
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveToNew();
        var after = Shown(editing);
        editing.MoveTo(At(after, Stroke1));
        Check(editing.Edits == null && Shown(editing).Parts.SequenceEqual(before.Parts), "hand edits: an area moved back to its own part leaves no edit");
    }

    private static void PairsAreChosen()
    {
        var editing = Editing(Split());
        var before = editing.View!.Analysis;
        int fabric = At(before, Fabric), rim = At(before, Rim);
        editing.PickPart(fabric, false);
        editing.ChangePair(rim);
        var swapped = Shown(editing);
        Check(At(swapped, Fabric) == rim && At(swapped, Rim) == fabric && swapped.Parts.Count == before.Parts.Count && editing.Selection.Whole == rim,
            "hand edits: a taken pair swaps the two parts");
        Check(PartAt(swapped, Stroke1.X, Stroke1.Y).InsidePair == rim && PartAt(swapped, Fabric.X, Fabric.Y).DyeChannel == PartAt(before, Fabric.X, Fabric.Y).DyeChannel,
            "hand edits: what is inside the part follows it, and dyes stay with their parts");
        editing.ChangePair(9);
        var far = Shown(editing);
        Check(At(far, Fabric) == 9 && At(far, Rim) == fabric && far.Parts.Select(p => p.Pair).SequenceEqual(far.Parts.Select(p => p.Pair).Order()),
            "hand edits: a free pair moves only that part");
        editing.ChangePair(fabric);
        var again = Shown(editing);
        Check(At(again, Fabric) == fabric && At(again, Rim) == 9, "hand edits: a part's newest pair counts");
        var edits = editing.Edits;
        editing.ChangePair(fabric);
        editing.ChangePair(16);
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.ChangePair(4);
        Check(ReferenceEquals(edits, editing.Edits), "hand edits: its own pair, one past 16 and a part of a part change nothing");

        // a part made by hand swaps too
        editing.MoveToNew();
        var made = At(Shown(editing), Stroke2);
        editing.ChangePair(fabric);
        var handSwap = Shown(editing);
        Check(At(handSwap, Stroke2) == fabric && At(handSwap, Fabric) == made, "hand edits: a part made by hand swaps pairs as well");
    }

    private static void SplitSelection(DyeableEditing editing)
    {
        if (DyeableEditing.SplitByColour(editing.View!.Split, editing.PickedTexels(), DyeableParts.MaxParts - editing.View.Analysis.Parts.Count) is { } labels)
            editing.ApplySplit(labels);
    }

    private static void APartSplitsByColour()
    {
        var editing = Editing(Split());
        var before = editing.View!.Analysis;
        editing.PickPart(At(before, Rim), false);
        editing.MoveTo(At(before, Fabric));
        Shown(editing);
        Check(editing.CanSplit && editing.Selection.Areas == 1, "hand edits: the moved part stays selected");
        editing.PickPart(At(before, Fabric), false);
        SplitSelection(editing);
        var split = Shown(editing);
        Check(split.Parts.Count == 3 && At(split, Rim) != At(split, Fabric) && At(split, Fabric) == At(before, Fabric) && editing.Selection.Whole == At(split, Rim),
            $"hand edits: a split gives the smaller colour a part of its own and selects it ({split.Parts.Count} parts)");

        var edits = editing.Edits;
        SplitSelection(editing);
        Check(ReferenceEquals(edits, editing.Edits), "hand edits: one flat colour doesn't split");
        Check(DyeableEditing.SplitByColour(editing.View!.Split, new bool[Size * Size], 5) == null, "hand edits: nothing selected doesn't split");

        // three colours in one part, and room for one of them
        var three = Texture((x, _) => x < 100 ? new Vector3(0.9f, 0.1f, 0.1f) : x < 180 ? new Vector3(0.1f, 0.8f, 0.1f) : new Vector3(0.1f, 0.1f, 0.9f), Size, Size);
        var whole = DyeableParts.Split(three, null, DyeableParts.Tolerance(0.5f));
        var all = Enumerable.Repeat(true, Size * Size).ToArray();
        Check(DyeableEditing.SplitByColour(whole, all, 5)?.Max() == 2 && DyeableEditing.SplitByColour(whole, all, 1)?.Max() == 1, "hand edits: a split never makes more parts than there are pairs left");
    }

    private static void EditsOutliveTheGrouping()
    {
        var editing = Editing(Split());
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveToNew();
        var pair = At(Shown(editing), Stroke2);
        Pick(editing, Stroke3.X, Stroke3.Y);
        editing.MoveTo(At(editing.View!.Analysis, Rim));
        Shown(editing);
        foreach (var slider in new[] { 0f, 0.25f, 0.75f, 1f })
        {
            var other = Split(slider);
            editing.Show(DyeableView.Of(other, editing.Edits)!);
            var a = editing.View!.Analysis;
            Check(!editing.Selection.Any && At(a, Stroke2) == pair && At(a, Stroke1) != pair && At(a, Fabric) != pair && At(a, Stroke3) == At(a, Rim),
                $"hand edits: at grouping {slider} the area keeps its part and pair, and the moved one follows the part it joined");
        }
    }

    private static void MasksMoveWhole()
    {
        var editing = Editing(Split(masks: Belt()));
        var before = editing.View!.Analysis;
        Pick(editing, 60, 220);
        Check(editing.Selection.Whole == PairAt(before, 60, 220) && !editing.CanSplit, "hand edits: a click in a mask picks its whole part, which doesn't split");
        editing.MoveTo(At(before, Fabric));
        var merged = Shown(editing);
        Check(merged.Parts.Count == before.Parts.Count - 1 && PairAt(merged, 60, 220) == At(merged, Fabric) && merged.Parts.All(p => p.Mask == null)
              && DyeableParts.Finish(editing.View!.Split, editing.Edits).Parts.Select(p => p.Pair).SequenceEqual(merged.Parts.Select(p => p.Pair)),
            "hand edits: a mask's part merges into another");
        editing.ClearSelection();
        Pick(editing, 60, 220);
        Check(editing.Selection is { Areas: 1, Whole: null }, "hand edits: the mask can still be picked in the part it went to");
        editing.MoveToNew();
        var own = Shown(editing);
        Check(own.Parts.Count == before.Parts.Count && PairAt(own, 60, 220) != At(own, Fabric), "hand edits: and becomes a part again");
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveTo(PairAt(own, 60, 220));
        Check(At(Shown(editing), Stroke2) == PairAt(own, 60, 220), "hand edits: an area joins a mask's part");

        // the mask taken off the slot: its edits do nothing
        var without = DyeableParts.Finish(Split(), editing.Edits);
        Check(without.Parts.Count >= 3 && At(without, Stroke2) != At(without, Stroke1), "hand edits: edits outlive a mask that was removed");
        var toMask = Editing(Split(masks: Belt()));
        Pick(toMask, Stroke2.X, Stroke2.Y);
        toMask.MoveTo(PairAt(before, 60, 220));
        Check(At(DyeableParts.Finish(Split(), toMask.Edits), Stroke2) != At(before, Fabric), "hand edits: an area that joined a removed mask keeps a part of its own");
    }

    private static void MasksOfOneNameStayApart()
    {
        DyeablePartMask Band(int from, int to) => new("Mask", Enumerable.Range(0, Size * Size).Select(i => i % Size is >= 8 and <= 167 && i / Size >= from && i / Size <= to).ToArray(), DyeablePick.Auto);
        var editing = Editing(Split(masks: [Band(208, 215), Band(225, 235)]));
        var before = editing.View!.Analysis;
        Pick(editing, 60, 230);
        editing.MoveTo(At(before, Rim));
        var moved = Shown(editing);
        Check(PairAt(moved, 60, 230) == At(moved, Rim) && PairAt(moved, 60, 210) == PairAt(before, 60, 210), "hand edits: of two masks with one file name, the picked one moves");
        editing.Undo();
        Shown(editing);
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveTo(PairAt(before, 60, 230));
        Check(At(Shown(editing), Stroke2) == PairAt(before, 60, 230), "hand edits: and an area joins the one picked in the menu");
        editing.PickPart(PairAt(before, 60, 230), false);
        if (editing.Selection.Whole == null)
            editing.PickPart(PairAt(before, 60, 230), false);
        editing.ChangePair(12);
        Check(PairAt(Shown(editing), 60, 230) == 12, "hand edits: whose pair changes");
    }

    private static void AreasThatJoinedOnePartStayTogether()
    {
        var editing = Editing(Split());
        foreach (var stroke in new[] { Stroke1, Stroke2, Stroke3 })
        {
            Pick(editing, stroke.X, stroke.Y);
            editing.MoveTo(At(editing.View!.Analysis, Rim));
            Shown(editing);
            editing.ClearSelection();
        }
        Check(editing.Edits!.Parts.Count == 1, "hand edits: areas moved into one part, one after another, are one entry");
        // a mask over the middle of the rim, where the part they joined is named
        var hole = new DyeablePartMask("Hole", Enumerable.Range(0, Size * Size).Select(i => i % Size is >= 195 and <= 235 && i / Size is >= 100 and <= 160).ToArray(), DyeablePick.Auto);
        var masked = DyeableParts.Finish(Split(masks: hole), editing.Edits);
        Check(PartAt(masked, 215, 130).Mask == "Hole" && new[] { Stroke1, Stroke2, Stroke3 }.All(s => At(masked, s) == PairAt(masked, 210, 40)),
            "hand edits: a mask over the point that names a part leaves them in that part");
    }

    private static void AtMostSixteenParts()
    {
        var labels = new byte[Size * Size];
        for (var h = 0; h < 15; h++)
            for (var y = 210; y < 220; y++)
                for (var x = 10 + 10 * h; x < 16 + 10 * h; x++)
                    labels[y * Size + x] = (byte)(h + 1);
        var edits = DyeableEdits.Create(Size, Size, labels, Enumerable.Range(0, 15).Select(_ => new DyeableHandPart()).ToList(), [], []);
        var editing = Editing(Split(), edits);
        var a = editing.View!.Analysis;
        Check(a.Parts.Count == DyeableParts.MaxParts && a.Merged && !editing.HasRoom && Enumerable.Range(0, 15).Select(h => PairAt(a, 12 + 10 * h, 215)).Distinct().Count() == 15,
            $"hand edits: past 16 parts the automatic ones join, never the ones made by hand ({a.Parts.Count} parts)");
        Check(a.PairOfTexel.All(p => p is >= 0 and < DyeableParts.MaxParts) && a.Parts.Select(p => p.Pair).Distinct().Count() == a.Parts.Count, "hand edits: each has a pair of its own");
        Pick(editing, Fabric.X, Fabric.Y);
        editing.MoveToNew();
        Check(!editing.CanSplit && ReferenceEquals(edits, editing.Edits), "hand edits: at 16 parts there is no new part and no split");
    }

    /// <summary> 2048 wide, worked at half its size: the preview and the build agree on parts, pairs and colours. </summary>
    private static void ThePreviewIsTheBuild()
    {
        const int w = 2048, h = 128;
        var wide = Texture((x, y) => x < 700 ? new Vector3(0.9f, 0.85f, 0.8f) : x < 1300 ? new Vector3(0.1f, 0.2f, 0.6f)
            : x is >= 1500 and < 1520 && y is >= 20 and < 100 ? new Vector3(0.8f, 0.1f, 0.1f) : new Vector3(0.1f, 0.1f, 0.1f), w, h);
        var split = DyeableParts.Split(wide, null, DyeableParts.Tolerance(DyeableParts.DefaultSlider));
        var editing = Editing(split);
        editing.PickAt(1510.5f / w, 60.5f / h, false);
        editing.MoveTo(PairAt(editing.View!.Analysis, 100 / split.Factor, 60 / split.Factor));
        Shown(editing);
        editing.PickPart(PairAt(editing.View.Analysis, 1000 / split.Factor, 60 / split.Factor), false);
        editing.ChangePair(7);
        var preview = Shown(editing);
        var full = DyeableParts.Finish(split, editing.Edits);
        Check(split.Factor == 2 && preview.Width == w / 2 && full.Width == w && preview.Map!.IdOf.Length == w / 2 * (h / 2), "hand edits: a large diffuse is edited at the work size");
        Check(full.Parts.Select(p => (p.Pair, p.MeanSrgb, p.BrightSrgb, p.DyeChannel, p.InsidePair, p.Edited)).SequenceEqual(preview.Parts.Select(p => (p.Pair, p.MeanSrgb, p.BrightSrgb, p.DyeChannel, p.InsidePair, p.Edited))),
            "hand edits: the build has the preview's pairs, colours and dyes");
        Check(PairAt(full, 1000, 60) == 7 && PairAt(full, 1510, 60) == PairAt(full, 100, 60) && PairAt(full, 1400, 60) != PairAt(full, 1510, 60), "hand edits: and its texels");
        var differ = Enumerable.Range(0, w * h).Count(i => full.PairOfTexel[i] != preview.PairOfTexel[i / w / 2 * (w / 2) + i % w / 2]);
        Check(differ < w * h / 100, $"hand edits: at full size only edges are drawn finer ({differ} texels)");
    }

    private static DyeableEdits SomeEdits()
    {
        var editing = Editing(Split(masks: Belt()));
        Pick(editing, Stroke2.X, Stroke2.Y);
        editing.MoveToNew();
        Shown(editing);
        Pick(editing, 60, 220);
        editing.MoveTo(At(editing.View!.Analysis, Rim));
        Shown(editing);
        editing.PickPart(At(editing.View!.Analysis, Fabric), false);
        editing.ChangePair(8);
        return editing.Edits!;
    }

    private static void EditsAreSaved()
    {
        var edits = SomeEdits();
        var slot = new TextureSlot { UseDyeable = true, DyeableEdits = edits };
        Check(ReferenceEquals(slot.Clone().DyeableEdits, edits), "hand edits: a copied slot keeps them");
        var json = JsonConvert.SerializeObject(slot);
        var back = JsonConvert.DeserializeObject<TextureSlot>(json)!.DyeableEdits;
        var split = Split(masks: Belt());
        DyeableAnalysis a = DyeableParts.Finish(split, edits), b = DyeableParts.Finish(split, back);
        Check(back != null && back.Key() == edits.Key() && a.Parts.SequenceEqual(b.Parts) && a.PairOfTexel.SequenceEqual(b.PairOfTexel),
            "hand edits: a saved slot reads back the same parts");
        Check(json.Length < 4000, $"hand edits: they stay small in the file ({json.Length} characters)");
        Check(JsonConvert.DeserializeObject<TextureSlot>("""{"Type":0,"SourcePath":"top_d.png","UseDyeable":true}""")!.DyeableEdits == null, "hand edits: an older slot has none");

        foreach (var areas in new[] { "not base64!", "AAAA", "" })
        {
            var broken = new DyeableEdits(Size, Size, areas, edits.Parts, null, null);
            Check(DyeableParts.Finish(split, broken).Parts.Count == DyeableParts.Finish(split, null).Parts.Count, $"hand edits: areas that can't be read change nothing (\"{areas}\")");
        }
        var huge = new DyeableEdits(int.MaxValue, int.MaxValue, edits.Areas, edits.Parts, null, null);
        Check(DyeableParts.Finish(split, huge).Parts.Count == DyeableParts.Finish(split, null).Parts.Count, "hand edits: nor does a size no picture has");
        var stray = new DyeableEdits(Size, Size, edits.Areas, [], [new DyeableMaskMove(new DyeableRef(Mask: "Belt"), new DyeableRef(Hand: 4))], [new DyeablePin(99, new DyeableRef()), new DyeablePin(3, new DyeableRef(Hand: 7))]);
        Check(DyeableParts.Finish(split, stray).Parts.SequenceEqual(DyeableParts.Finish(split, null).Parts), "hand edits: nor do parts and pairs that aren't there");

        var strayEditing = Editing(split, stray);
        strayEditing.PickPart(0, false);
        strayEditing.ChangePair(5);
        Check(Shown(strayEditing).Parts.Any(p => p.Pair == 5), "hand edits: with such entries, parts can still be edited");
        var gaps = JsonConvert.DeserializeObject<DyeableEdits>("""{"Width":256,"Height":256,"Areas":"","Parts":[null],"Masks":[null,{"Mask":{"Mask":"Belt"}},{"To":{"X":0.5}},{"Mask":{},"To":{"X":0.5}}],"Pins":[null,{"Pair":3}]}""")!;
        Check(DyeableParts.Finish(split, gaps).Parts.SequenceEqual(DyeableParts.Finish(split, null).Parts), "hand edits: entries with nothing in them are left out");

        // the mod sidecar
        var project = new StudioProject();
        var material = new MaterialSetup();
        material.Textures.Add(slot);
        project.Replacements.Add(new ResourceReplacement
        {
            GamePath = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl",
            Authored = material,
            Dyeable  = new DyeableBuildSource("top_d.png", 0.5f, true, 0, [], null, edits),
        });
        var stored = StudioProjectStore.DeepClone(project).Replacements[0];
        Check(stored.Authored!.Textures[0].DyeableEdits?.Key() == edits.Key() && stored.Dyeable!.Edits?.Key() == edits.Key()
              && DyeableParts.Finish(split, stored.Dyeable.Edits).Parts.SequenceEqual(a.Parts),
            "hand edits: a mod's sidecar keeps them, on the slot and in the stored source");

        // the same picture exported at half the size
        var half = Texture((x, y) => x * 2 >= 184 || Letter(x * 2, y * 2) ? Vector3.Zero : new Vector3(1f - 0.25f * y / (Size / 2 - 1)), Size / 2, Size / 2);
        var domain = TopDomain();
        var small = DyeableParts.Finish(DyeableParts.Split(half, Enumerable.Range(0, Size / 2 * (Size / 2)).Select(i => domain[i / (Size / 2) * 2 * Size + i % (Size / 2) * 2]).ToArray(),
            DyeableParts.Tolerance(DyeableParts.DefaultSlider)), edits);
        Check(PairAt(small, 30, 50) == 8 && PairAt(small, 40, 50) != PairAt(small, 20, 50), "hand edits: they fit the picture at another size");
    }

    private static void TheKeyFollowsTheEdits()
    {
        var plain = new DyeableBuildSource(@"C:\made\up\top_d.png", 0.5f, true, 0, []);
        var edited = plain with { Edits = SomeEdits() };
        Check(edited.AnalysisKey() != plain.AnalysisKey() && edited.AnalysisKey().StartsWith(plain.AnalysisKey() + "|", StringComparison.Ordinal)
              && edited.AnalysisKey() == (plain with { Edits = SomeEdits() }).AnalysisKey(),
            "hand edits: the key adds them after today's, the same for the same edits");
        var back = JsonConvert.DeserializeObject<DyeableBuildSource>(JsonConvert.SerializeObject(edited));
        Check(back?.Key() == edited.Key(), "hand edits: a stored source keeps them");

        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 205));
        var mat = MaterialSetup.FromPreset(MaterialPresets.All.Single(p => p.Name == "Gear with Diffuse"), "mt_c0101e0001_top_a");
        var diffuse = mat.Textures.Single(t => t.Type == TextureType.Diffuse);
        diffuse.SourcePath = "top_d.png";
        DyeableSetup.Enable(mat, diffuse);
        item.Materials.Add(mat);
        var before = ItemFingerprint.MaterialRef(item, 0);
        diffuse.DyeableEdits = edited.Edits;
        Check(ReferenceEquals(DyeableSetup.SourceFor(item, 0, race => race)?.Edits, edited.Edits) && ItemFingerprint.MaterialRef(item, 0) != before,
            "hand edits: a build reads the slot's, and its material counts as changed");
    }

    private static DecodedTexture Texture(Func<int, int, Vector3> srgb, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var c = srgb(x, y);
                var i = (y * width + x) * 4;
                bgra[i] = (byte)Math.Round(c.Z * 255);
                bgra[i + 1] = (byte)Math.Round(c.Y * 255);
                bgra[i + 2] = (byte)Math.Round(c.X * 255);
                bgra[i + 3] = 255;
            }
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }
}
