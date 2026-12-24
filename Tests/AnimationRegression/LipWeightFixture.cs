using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The weight of lips made from a sound: points ease Mouth open up and down over the lips as a layer's weight does,
/// edited on the lips' row; they follow the lips, save in the clip's name and come back with the library's record.
/// </summary>
internal static class LipWeightFixture
{
    private const int SoundLength = 63;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Curve(check);
        Edits(check);
        Encoding(check);
        Follow(check);
        Canvas(check);
    }

    /// <summary>The Weight tick edits the line on the lips' row, which grows while it is edited; one weight is edited at a time.</summary>
    private static void Canvas(Action<bool, string> check)
    {
        var offset = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear);
        var doc = WithLips(out var key) with { Motion = [offset], NextMotionKey = 2 };
        var editor = new TimelineEditor(doc);
        editor.History.SoundFrames = _ => SoundLength;
        editor.SetWidth(440);
        var start = Lips(doc, key).Start;
        TimelineGeometry Geometry() => new(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9, Layout: editor.Layout);
        int Row() => editor.Layout.RowOf(editor.Layout.IndexOf(key));
        TimelineHit Hit(float frame, float weight) =>
            editor.HitTest(Geometry(), new Vector2(100 + editor.View.X(start + frame), Geometry().WeightY(Row(), weight)));
        ImmutableArray<MotionWeight>? Points() => Lips(editor.Document, key).Weights;

        check(Hit(30, .5f) is { Part: TimelinePart.Body } body && body.Key == key && editor.WeightRow == null && Geometry().RowHeight(Row()) == 20,
            "with their weight not edited the lips' bar is an ordinary event, one row tall");
        editor.SetLipWeightEditing(key, true);
        check(editor.WeightLips == key && editor.WeightLayer == null && editor.WeightRow == Row() && Geometry().RowHeight(Row()) == 30 &&
              Hit(30, .25f) is { Part: TimelinePart.WeightLane, Layer: null, Weight: .25f } lane && lane.Key == key,
            "while their weight is edited the lips' row is as tall as a layer's and the bar takes the weight at the pointer's height");

        var steps = editor.History.UndoCount;
        editor.Press(Hit(30, .25f));
        check(Points() is [{ Frame: 30, Value: .25f }] && editor.Primary == key, "a press on the bar adds a point there and selects the lips");
        editor.Drag(start + 34, weight: .5f);
        editor.Release();
        check(Points() is [{ Frame: 34, Value: .5f }] && editor.History.UndoCount == steps + 1, "the drag after it moves the new point, one undo step");
        editor.Undo();
        check(Points() == null, "undo takes the added point out");
        editor.Redo();
        check(Hit(34, .5f) is { Part: TimelinePart.WeightPoint, KeyFrame: 34 } point && point.Key == key && editor.DeleteWeight(point) && Points() == null,
            "a point's diamond grabs it, and a right-click deletes it");
        editor.Press(Hit(30, .25f));
        editor.Release();
        check(editor.SelectedWeightPoint == 30 && editor.Key(TimelineKey.Delete) && editor.Document.Events.Any(ev => ev.Key == key) && Points() == null,
            "Delete takes the point pressed last, not the lips");
        check(!editor.Key(TimelineKey.Delete) && editor.Document.Events.Any(ev => ev.Key == key) && editor.LastNotice != null,
            "with no point pressed Delete leaves the lips, and a notice says how to delete one");

        editor.ClearSelection();
        var onBar = Hit(20, .5f);
        editor.ContextMenu(onBar);
        check(onBar.OnEvent && editor.Primary == key, "a right-click on the bar while its weight is edited opens the lips' own menu, selecting them");

        // Lips read back longer than they last (not settled onto their sound yet) are drawn to their sound's end: the bar past their
        // length still edits the weight instead of moving them.
        var unsettled = Doc(Sound(), Lips(doc, key) with { Duration = 40 });
        var drawn = TimelineLayout.Build(unsettled, visibleLength: ev => ev.LipsOf != null ? SoundLength : 0, tallEvent: key);
        var shown = new TimelineGeometry(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9, Layout: drawn);
        var lipsRow = drawn.RowOf(drawn.IndexOf(key));
        var drawnEnd = drawn.EndOf(drawn.IndexOf(key));
        var past = shown.HitTest(unsettled, drawn, editor.View, new Vector2(100 + editor.View.X((start + 40 + drawnEnd) / 2f), shown.WeightY(lipsRow, .5f)),
            weightLips: key);
        check(drawnEnd > start + 40 && past.Part is TimelinePart.WeightLane, $"the whole drawn bar edits the weight (drawn to {drawnEnd}, hit {past.Part})");

        editor.SetWeightEditing("m1", true);
        check(editor.WeightLips == null && editor.WeightLayer == "m1" && Geometry().RowHeight(Row()) == 20, "editing a layer's weight stops editing the lips'");
        editor.SetLipWeightEditing(key, true);
        check(editor.WeightLayer == null && editor.WeightLips == key, "and the other way round");
        editor.Select("t1");
        editor.DeleteSelection();
        check(editor.WeightLips == null && editor.WeightRow == null, "deleting the sound, and its lips with it, stops editing their weight");
    }

    private static void Curve(Action<bool, string> check)
    {
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Weights: [new(10, .2f), new(30, 1)]);
        check(new[] { 0f, 5, 10, 20, 50 }.All(f => MotionEvaluator.WeightAt(layer, f) == MotionEvaluator.WeightAt(layer.Weights, 0, 60, f)),
            "the shared curve matches a layer's");

        var lips = Lips(WithLips(out var key), key);
        check(LipWeights.At(lips, 20) == 1, "lips without points are at full weight");
        var lone = lips with { Weights = [new(30, .22f)] };
        check(LipWeights.At(lone, 0) == 1 && LipWeights.At(lone, SoundLength) == 1 && MathF.Abs(LipWeights.At(lone, 30) - .22f) < 1e-6f,
            "a lone point dips around itself only");
        var shorter = lips with { Duration = 40, Weights = [new(20, .5f), new(60, 0)] };
        check(LipWeights.At(shorter, 40) == 1 && LipWeights.At(shorter, 20) == .5f, "points past the end are ignored");
    }

    private static void Edits(Action<bool, string> check)
    {
        var doc = WithLips(out var key);
        static int[] Frames(TimelineDocument doc, string key) => [.. Lips(doc, key).Weights?.Select(p => p.Frame) ?? []];

        var added = LipWeights.Set(doc, key, 20, .25f);
        added = LipWeights.Set(added, key, 10, 1.5f);
        check(Frames(added, key).SequenceEqual([10, 20]) && Lips(added, key).Weights!.Value[0].Value == 1 && Lips(added, key).Weights!.Value[1].Value == .25f,
            "points go in by frame, values within 0 to 1");
        check(Frames(LipWeights.Set(doc, key, 99, .5f), key).SequenceEqual([SoundLength]) && Frames(LipWeights.Set(doc, key, -4, .5f), key).SequenceEqual([0]),
            "a point stays on the lips");
        check(ReferenceEquals(LipWeights.Set(added, key, 20, .25f), added), "setting a point as it is changes nothing");
        var full = Doc(Sound(), Lips(doc, key) with { Duration = 300 });
        for (var f = 0; f < MotionEvaluator.MaxWeights; f++)
            full = LipWeights.Set(full, key, f, 1);
        check(Lips(full, key).Weights!.Value.Length == MotionEvaluator.MaxWeights && ReferenceEquals(LipWeights.Set(full, key, 290, 1), full),
            "lips take at most 256 points");

        var moved = LipWeights.Move(added, key, 20, -30, .75f, out var landed);
        check(landed == 11 && Lips(moved, key).Weights!.Value[1] == new MotionWeight(11, .75f), "a dragged point stops before its neighbour and takes the new value");
        var past = Doc(Sound(), Lips(doc, key) with { Duration = 40, Weights = [new(20, .5f), new(60, 0)] });
        LipWeights.Move(past, key, 20, 50, null, out landed);
        check(landed == 40, "a point kept past the end never lets a drag leave the lips");
        check(Frames(LipWeights.Delete(added, key, 10), key).SequenceEqual([20]), "a point can be deleted");
        var cleared = LipWeights.Clear(added, key);
        check(Lips(cleared, key).Weights == null && ReferenceEquals(LipWeights.Clear(cleared, key), cleared) &&
              Lips(LipWeights.Delete(LipWeights.Delete(added, key, 10), key, 20), key).Weights == null,
            "Clear weight deletes them all, and the last point gone stores none");
        check(ReferenceEquals(LipWeights.Set(doc, "t1", 10, .5f), doc) && ReferenceEquals(LipWeights.Clear(doc, "t1"), doc) && LipWeights.Index(Lips(added, key), 20) == 1 &&
              LipWeights.Index(Lips(added, key), 21) == -1, "only lips take points");

        check(!TimelineEdits.Same(Lips(doc, key), Lips(doc, key) with { Weights = [new(10, .5f)] }) &&
              TimelineEdits.Same(Lips(doc, key) with { Weights = [new(10, .5f)] }, Lips(doc, key) with { Weights = [new(10, .5f)] }),
            "lips differ by their points");
        var replaced = TimelineEdits.Replace(doc, Lips(doc, key) with { Weights = [new(10, .5f)] });
        check(Lips(replaced, key).Weights is [{ Frame: 10 }] && TimelineEdits.Replace(doc, Sound() with { Weights = [new(1, .5f)] }).Events[0].Weights == null,
            "an edit keeps the lips' points and gives none to other events");
    }

    private static void Encoding(Action<bool, string> check)
    {
        ImmutableArray<MotionWeight> points = [new(0, .25f), new(12, 1), new(40, .5f)];
        check(LipWeights.Decode(LipWeights.Encode(points)) is { } back && back.SequenceEqual(points), "points read back as written");
        check(LipWeights.Encode(null) == "" && LipWeights.Decode("") == null && LipWeights.Decode(null) == null, "no points write nothing");
        check(LipWeights.Decode("x;3:2") is [{ Frame: 3, Value: 1 }], "text that can't be read is left out, values stay within 0 to 1");

        var lips = Lips(WithLips(out var key), key);
        check(LipWeights.BakeText(lips) == "" && LipWeights.BakeText(lips with { Duration = 40, Weights = [new(50, .5f)] }) == "",
            "lips without points on them bake as before");
        var weighted = lips with { Duration = 40, Weights = [new(20, .5f)] };
        check(LipWeights.BakeText(weighted) != "" && LipWeights.BakeText(weighted) != LipWeights.BakeText(weighted with { Duration = 41 }),
            "the bake depends on the points and the end they ease back to");
    }

    private static void Follow(Action<bool, string> check)
    {
        var doc = WithLips(out var key);
        doc = LipWeights.Set(doc, key, 20, .5f);
        var moved = LipSyncLinks.Settle(doc, TimelineEdits.Move(doc, ["t1"], 5), _ => SoundLength);
        check(Lips(moved, key).Start == Lips(doc, key).Start + 5 && Lips(moved, key).Weights is [{ Frame: 20, Value: .5f }], "moving the sound keeps the points");
    }

    internal static TimelineEvent Sound(string key = "t1", int start = 30) =>
        new(key, "C063", TimelineLane.Sound, start, 0, false, "sound/test/ring.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("SoundIndex", 0).Add("Loop", 1));

    internal static TimelineDocument Doc(params TimelineEvent[] events) => new(300, 300, null, [.. events], 1);

    internal static TimelineDocument WithLips(out string lips)
    {
        var doc = LipSyncLinks.Add(Doc(Sound()), Sound(), SoundLength, out var key);
        lips = key!;
        return doc;
    }

    internal static TimelineEvent Lips(TimelineDocument doc, string key) => doc.Events.Single(ev => ev.Key == key);
}
