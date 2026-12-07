using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The Motion keys layer: a managed offset layer whose keys mark the motion's own key poses. Its data, validation,
/// journal and the edits that add, copy and paste it.
/// </summary>
internal static class MotionKeyMarkersFixture
{
    internal const string B1 = "j_b1", B2 = "j_b2";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Data(check, reject);
        Guards(check);
        Detection(check);
        Poses(check);
        Search(check);
        Editor(check);
        Layout(check);
    }

    /// <summary>The Motion keys layer always covers the whole clip at full weight: span, fade, weight and bone edits leave it as it is.</summary>
    private static void Guards(Action<bool, string> check)
    {
        bool Valid(TimelineDocument doc)
        {
            try { MotionEvaluator.Validate(doc.Motion); return true; }
            catch (InvalidDataException) { return false; }
        }

        // Frames brought back before the first part ripple in at frame 0: the layer still starts there and reaches the new end.
        var trimmed = CutEdits.TrimPart(CutEditsFixture.Doc(100) with { Motion = [] }, 0, true, 10, out _);
        var keyed = MotionEdits.AddMotionKeys(trimmed, out var trimmedKey, out _);
        var restored = CutEdits.TrimPart(keyed, 0, true, -10, out _);
        check(trimmed.Length == 90 && restored.Length == 100 && MotionEdits.Find(restored, trimmedKey) is { Start: 0, End: 100 } && Valid(restored),
            "motion keys: frames brought back at the clip's start keep the layer on frame 0 to the end");

        // Frames added at the clip's end: the layer reaches the new end whichever way they come.
        bool Covers(TimelineDocument doc, string layerKey, int length) =>
            doc.Length == length && MotionEdits.Find(doc, layerKey) is { Start: 0 } covering && covering.End == length && Valid(doc);
        var sixty = MotionEdits.AddMotionKeys(CutEditsFixture.Doc(60) with { Motion = [] }, out var sixtyKey, out _);
        check(Covers(CutEdits.PlayOn(sixty, 80, out _), sixtyKey, 80), "motion keys: playing the clip on to 80 frames reaches the new end");
        var cutEnd = MotionEdits.AddMotionKeys(CutEdits.RemoveRange(CutEditsFixture.Doc(100) with { Motion = [] }, 90, 100, out _), out var cutEndKey, out _);
        check(MotionEdits.Find(cutEnd, cutEndKey) is { Start: 0, End: 90 } && Covers(CutEdits.TrimPart(cutEnd, 0, false, 10, out _), cutEndKey, 100),
            "motion keys: the last part dragged back out after an end trim reaches the new end");
        var whole = MotionEdits.AddMotionKeys(CutEditsFixture.Doc(100) with { Motion = [] }, out var wholeKey, out _);
        check(Covers(CutEdits.Repeat(whole, 0, 50, 100, false, out _), wholeKey, 150) && Covers(CutEdits.RepeatPart(whole, 0, out _, out _), wholeKey, 200),
            "motion keys: a repeat at the clip's end reaches the new end");

        var doc = MotionEdits.AddMotionKeys(Empty(60), out var key, out _);
        var layer = MotionEdits.Find(doc, key)!;
        check(!MotionEdits.TakesWeights(layer), "motion keys: takes no weight points");
        check(ReferenceEquals(MotionEdits.Move(doc, key, 5), doc) && ReferenceEquals(MotionEdits.Move(doc, key, -5), doc), "motion keys: the layer can't be moved");
        check(ReferenceEquals(MotionEdits.Resize(doc, key, true, 5), doc) && ReferenceEquals(MotionEdits.Resize(doc, key, false, -5), doc) &&
              ReferenceEquals(MotionEdits.Resize(doc, key, false, 5), doc), "motion keys: neither edge resizes");
        check(ReferenceEquals(MotionEdits.Fade(doc, key, true, 5), doc) && ReferenceEquals(MotionEdits.Fade(doc, key, false, -5), doc), "motion keys: no fade handles");
        check(ReferenceEquals(MotionEdits.SetWeight(doc, key, 10, .5f), doc), "motion keys: no weight point is added");
        check(ReferenceEquals(MotionEdits.SetBones(doc, key, [B1]), doc), "motion keys: no bone limit");
        check(ReferenceEquals(MotionEdits.Replace(doc, layer with { Start = 5 }), doc) && ReferenceEquals(MotionEdits.Replace(doc, layer with { End = 40 }), doc) &&
              ReferenceEquals(MotionEdits.Replace(doc, layer with { FadeIn = 3 }), doc) && ReferenceEquals(MotionEdits.Replace(doc, layer with { FadeOut = 3 }), doc) &&
              ReferenceEquals(MotionEdits.Replace(doc, layer with { Weights = [new MotionWeight(10, .5f)] }), doc) &&
              ReferenceEquals(MotionEdits.Replace(doc, layer with { Bones = [B1] }), doc), "motion keys: the panel's span, fade, weight and bone fields change nothing");
        var amount = MotionEdits.Replace(doc, layer with { Amount = .5f, Start = 5, FadeIn = 3 });
        check(MotionEdits.Find(amount, key) is { Amount: .5f, Start: 0, End: 60, FadeIn: 0 } && Valid(amount), "motion keys: other fields still change, the span stays");
        foreach (var scale in new[] { false, true })
        {
            var longer = TimelineEdits.SetLength(doc, 80, scale);
            var shorter = TimelineEdits.SetLength(doc, 40, scale);
            check(MotionEdits.Find(longer, key) is { Start: 0, End: 80 } && MotionEdits.Find(shorter, key) is { Start: 0, End: 40 } && Valid(longer) && Valid(shorter),
                $"motion keys: a new length (scaled {scale}) still covers the clip");
        }
    }

    private static void Layout(Action<bool, string> check)
    {
        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));
        var order = new Dictionary<string, int> { [B1] = 0, [B2] = 1 };
        var empty = MotionEdits.AddMotionKeys(Empty(60), out var key, out _);
        var one = MotionEdits.SetKey(empty, key, 10, B1, turn);
        var open = new HashSet<string> { key };
        string[] Rows(TimelineLayout layout) =>
            [.. Enumerable.Range(1, layout.BoneRows(0)).Select(at => layout.BoneAt(layout.LayerRow(0) + at)!.Value.Bone)];

        var rows = TimelineLayout.Build(one, null, null, open, order, [B2, B1]);
        check(Rows(rows).SequenceEqual([B1, B2]), "layout: the key bones and the marker bones in the bone order");
        var late = TimelineLayout.Build(one, null, null, open, new Dictionary<string, int> { [B2] = 0, [B1] = 1 }, [B2, B1]);
        check(Rows(late).SequenceEqual([B2, B1]), "layout: a keyed bone keeps its place in the bone order");
        var unknown = TimelineLayout.Build(empty, null, null, open, order, ["x", B2, "a", B1]);
        check(Rows(unknown).SequenceEqual([B1, B2, "x", "a"]), "layout: marker bones the order doesn't know go last, as given");
        var none = TimelineLayout.Build(empty, null, null, open, order, [B2, B1]);
        check(TimelineLayout.Unfolds(empty.Motion[0]) && Rows(none).SequenceEqual([B1, B2]), "layout: with no keys the layer still unfolds into the marker bones");
        check(Rows(TimelineLayout.Build(empty, null, null, open, order)).Length == 0 && Rows(TimelineLayout.Build(empty, null, null, new HashSet<string>(), order, [B1])).Length == 0,
            "layout: no marker bones or a folded layer show no rows");

        var plain = MotionEdits.Add(Empty(60), MotionLayerKind.Offset, 0, 60, out var plainKey, out _);
        plain = MotionEdits.SetKey(plain, plainKey, 10, B1, turn);
        var ordinary = TimelineLayout.Build(plain, null, null, new HashSet<string> { plainKey }, order, [B2, B1]);
        check(Rows(ordinary).SequenceEqual([B1]) && !TimelineLayout.Unfolds(MotionEdits.Add(Empty(60), MotionLayerKind.Offset, 0, 60, out _, out _).Motion[0]),
            "layout: an ordinary offset layer ignores the marker bones");

        var set = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B2] = [0, 30, 60] }, [], 60, false, MarkerDetail.Normal);
        check(set.Moving.SequenceEqual([B2]), "layout: the rows' bones are every bone with markers");
        // The rows' keys and how they are hit: EditableMotionKeysFixture.Rows.

        check(TimelineClipBand.KeyPoseText(new KeyPose(12, 5), false) == "Frame 12: 5 bones keyed. Click to edit motion keys." &&
              TimelineClipBand.KeyPoseText(new KeyPose(12, 1), false) == "Frame 12: 1 bone keyed. Click to edit motion keys." &&
              TimelineClipBand.KeyPoseText(new KeyPose(0, 0), false) == "Frame 0. Click to edit motion keys." &&
              TimelineClipBand.KeyPoseText(new KeyPose(12, 5), true) == "Frame 12: 5 bones keyed. Click to go there.",
            "key pose tooltip: one bone, no bones, read-only");
    }

    private static void Search(Action<bool, string> check)
    {
        var clip = Clip(61, 60, Swing);
        var doc = Empty(60);
        var starts = 0;
        var inline = new MarkerSearch { Start = action => { starts++; action(); return Task.CompletedTask; } };
        var first = inline.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false);
        check(first is { Detail: MarkerDetail.Normal, Length: 60 } && first.Of(B1).Length > 2 && starts == 1, "search: finds the markers once");
        check(ReferenceEquals(inline.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false), first) && starts == 1, "search: the same key starts nothing");
        var layered = MotionEdits.AddMotionKeys(doc, out _, out _);
        check(ReferenceEquals(inline.Find("decode", clip, layered, MarkerDetail.Normal, gesture: false), first) && starts == 1, "search: layers don't change the key");
        check(inline.Find("decode", clip, doc, MarkerDetail.More, gesture: true) == null && ReferenceEquals(inline.Last("decode"), first) && starts == 1,
            "search: a gesture starts nothing, the last set is only shown");
        check(inline.Find("other", clip, doc, MarkerDetail.More, gesture: true) == null && inline.Last("other") == null, "search: the last set stands only for its decode");

        var queued = new List<Action>();
        var held = new MarkerSearch { Start = action => { queued.Add(action); return Task.CompletedTask; } };
        check(held.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false) == null && queued.Count == 1, "search: none while the first search runs");
        var seen = held.Token;
        check(held.Find("decode", clip, doc, MarkerDetail.More, gesture: false) == null && queued.Count == 2 && seen.IsCancellationRequested,
            "search: a changed detail starts again and cancels the old search");
        queued[0]();
        queued[1]();
        var more = held.Find("decode", clip, doc, MarkerDetail.More, gesture: false);
        check(more is { Detail: MarkerDetail.More } && queued.Count == 2, "search: the cancelled search publishes nothing, the new one its set");
        check(held.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false) == null && queued.Count == 3 && held.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false) == null &&
              ReferenceEquals(held.Last("decode"), more), "search: a changed detail has no markers until its search finishes, the last set is only shown");
        queued[2]();
        var normal = held.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false);
        var cut = doc with { Cuts = MotionCuts.WholeOf(60) };
        // Changed cuts play other motion.
        var recutClip = Clip(61, 60, (i, frame) => Swing(i, frame * .5f));
        check(normal is { Detail: MarkerDetail.Normal } && held.Find("decode", recutClip, cut, MarkerDetail.Normal, gesture: false) == null && queued.Count == 4 &&
              ReferenceEquals(held.Last("decode"), normal), "search: changed cuts at the same length have no markers until their search finishes, the last set is only shown");
        queued[3]();
        check(held.Find("decode", recutClip, cut, MarkerDetail.Normal, gesture: false) is { } recut && !ReferenceEquals(recut, normal) && ReferenceEquals(held.Last("decode"), recut),
            "search: the changed cuts' own set once found");
        check(ReferenceEquals(first, MotionKeyMarkers.FindCached(clip, 60, MarkerDetail.Normal)) &&
              inline.Find("decode", clip, doc, MarkerDetail.Normal, gesture: false, length: 59) is { Length: 59 } shorter &&
              ReferenceEquals(shorter, MotionKeyMarkers.FindCached(clip, 59, MarkerDetail.Normal)),
            "search: finds through the bake's cache, for the length asked");

        check(MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal) != MarkerSearch.KeyOf("decode", cut, MarkerDetail.Normal) &&
              MarkerSearch.KeyOf("decode", cut, MarkerDetail.Normal) != MarkerSearch.KeyOf("decode", cut with { Cuts = MotionCuts.WholeOf(60) }, MarkerDetail.Normal) &&
              MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal) != MarkerSearch.KeyOf("decode", doc with { Length = 61 }, MarkerDetail.Normal) &&
              MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal) != MarkerSearch.KeyOf("other", doc, MarkerDetail.Normal) &&
              MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal) != MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal, 59) &&
              MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal) == MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal, 60) &&
              MarkerSearch.KeyOf("decode", doc, MarkerDetail.Normal) == MarkerSearch.KeyOf("decode", layered, MarkerDetail.Normal),
            "search: the key is the decode, the cuts, the length and the detail");
    }

    private static void Editor(Action<bool, string> check)
    {
        var set = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 10, 20, 30, 40, 60] }, [], 60, false, MarkerDetail.Normal);
        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));

        var editor = new TimelineEditor(Empty(60)) { Markers = set };
        check(ReferenceEquals(editor.History.Base, editor.Document), "history base: the current document outside a gesture");
        check(editor.EditMotionKeys(25) && editor.SelectedLayer == MotionEdits.MotionKeysLayer(editor.Document)!.Key && editor.Playhead == 25 &&
              editor.IsUnfolded(editor.SelectedLayer!) && editor.History.UndoCount == 1, "edit motion keys: adds, selects, moves the playhead");
        var count = editor.Document.Motion.Length;
        check(editor.EditMotionKeys(40) && editor.Document.Motion.Length == count && editor.Playhead == 40 && editor.History.UndoCount == 1, "edit motion keys: reuses the layer, no undo step");
        var key = editor.SelectedLayer!;
        editor.Change(MotionEdits.SetEnabled(editor.Document, key, false));
        check(editor.EditMotionKeys(10) && !MotionEdits.Find(editor.Document, key)!.Enabled, "edit motion keys: a muted layer stays muted");

        var start = editor.Document;
        editor.BeginFieldEdit();
        editor.Change(editor.WithMotionKeys(MotionEdits.SetKey(editor.Document, key, 25, B1, turn)));
        check(ReferenceEquals(editor.History.Base, start), "history base: the document the gesture began from");
        editor.EndFieldEdit();

        editor.MarkerBones = ["a"];
        var stamp = editor.Layout;
        editor.MarkerBones = new List<string> { "a" };
        check(ReferenceEquals(stamp, editor.Layout), "marker bones: same bones keep the layout");
        editor.MarkerBones = ["a", "b"];
        check(!ReferenceEquals(stamp, editor.Layout) && editor.MarkerBones.SequenceEqual(["a", "b"]), "marker bones: other bones rebuild the layout");
        var live = new List<string> { "c" };
        editor.MarkerBones = live;
        live.Add("d");
        check(editor.MarkerBones.SequenceEqual(["c"]), "marker bones: a copy is kept");

        var expression = new TimelineEditor(Empty(60) with { Expression = true });
        check(!expression.EditMotionKeys(5) && expression.LastError != null && expression.Document.Motion.IsEmpty, "edit motion keys: refused on an expression timeline");
    }

    private static void Detection(Action<bool, string> check)
    {
        var clip = Clip(61, 60, Swing);
        check(MotionKeyMarkers.Tolerance(MarkerDetail.Normal) == (0.5f, 0.001f, 0.005f) && MotionKeyMarkers.Tolerance(MarkerDetail.Fewer) == (2f, 0.005f, 0.02f) &&
            MotionKeyMarkers.Tolerance(MarkerDetail.More) == (0.1f, 0.0002f, 0.001f), "markers: tolerances");
        var normal = MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal);
        check(!normal.Bones.ContainsKey("n_root") && normal.Of("n_root").IsEmpty, "markers: a still bone has none");
        check(normal.Of(B2).SequenceEqual([0, 60]), "markers: a steady turn keeps only its ends");
        check(Near(normal.Of(B1), 15) && Near(normal.Of(B1), 45) && normal.Of(B1)[0] == 0 && normal.Of(B1)[^1] == 60, "markers: a swing's turning points");
        var fewer = MotionKeyMarkers.Find(clip, 60, MarkerDetail.Fewer);
        var more = MotionKeyMarkers.Find(clip, 60, MarkerDetail.More);
        check(fewer.Of(B1).All(normal.Of(B1).Contains) && normal.Of(B1).All(more.Of(B1).Contains) && more.Of(B1).Length > fewer.Of(B1).Length, "markers: finer keeps coarser");
        // b1 turns and moves together along one line, but its sample 9 turns 2.4 degrees (the worst at Fewer) and its sample 10 moves 5.5 mm
        // (the worst at Normal): picking each level's worst alone would leave Normal without Fewer's marker 9.
        var mixed = Clip(12, 11, (i, _) => [T(Vector3.Zero), T(Vector3.UnitX + new Vector3(.00055f * i, 0, 0), Q(Vector3.UnitZ, i switch { 9 => 2.4f, 11 => 0, _ => .22f * i })), T(Vector3.UnitY)]);
        mixed.Set(11, 1, MotionTransform.From(T(Vector3.UnitX)));
        var (mixedFewer, mixedNormal, mixedMore) = (MotionKeyMarkers.Find(mixed, 11, MarkerDetail.Fewer).Of(B1), MotionKeyMarkers.Find(mixed, 11, MarkerDetail.Normal).Of(B1),
            MotionKeyMarkers.Find(mixed, 11, MarkerDetail.More).Of(B1));
        check(mixedFewer.Contains(9) && mixedFewer.All(mixedNormal.Contains) && mixedNormal.All(mixedMore.Contains), "markers: finer keeps coarser for a bone that turns and moves");
        var stretched =MotionKeyMarkers.Find(Clip(31, 60, Swing), 60, MarkerDetail.More);
        check(stretched.Of(B1).SequenceEqual(stretched.Of(B1).Distinct().Order()) && stretched.Of(B1).All(f => f is >= 0 and <= 60), "markers: whole frames on a stretched clip");
        var cancelled = false;
        try { MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal, new CancellationToken(true)); } catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "markers: a cancelled search stops");
        // b2 turns steadily by only 0.15 degrees: the straight line between its ends matches it, so rounding near no turn must not split it.
        var tiny = MotionKeyMarkers.Find(Clip(61, 60, (_, frame) => [T(Vector3.Zero), T(Vector3.UnitX), T(Vector3.UnitY, Q(Vector3.UnitX, .15f * frame / 60))]), 60, MarkerDetail.More);
        check(tiny.Of(B2).SequenceEqual([0, 60]), "markers: a tiny steady turn keeps only its ends at More");
        // The same turn with its stored rotations a few float steps off unit length, as a decode can leave them.
        var drift = MotionKeyMarkers.Find(Clip(61, 60, (_, frame) => [T(Vector3.Zero), T(Vector3.UnitX),
            T(Vector3.UnitY, Q(Vector3.UnitX, .15f * frame / 60) * .999998f)]), 60, MarkerDetail.More);
        check(drift.Of(B2).SequenceEqual([0, 60]), "markers: rotations a hair off unit length don't read as a turn");
        check(normal.Poses.Select(p => p.Frame).First() == 0 && normal.Poses[^1].Frame == 60 && normal.Loops == clip.Loops && normal.Length == 60, "markers: the set's ends, loop and length");
        // b1's swing with a 0.3 degree shake every frame: More marks nearly every frame, which merged into one run touching
        // frame 0 and left key poses only at the ends. The key poses come from Fewer's markers at every detail.
        var shaky = Clip(61, 60, (i, frame) => [T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitZ, 30 * MathF.Sin(2 * MathF.PI * frame / 60) + (i % 2 == 0 ? .3f : -.3f))),
            T(Vector3.UnitY, Q(Vector3.UnitX, 90 * frame / 60))]);
        var (shakyFewer, shakyNormal, shakyMore) = (MotionKeyMarkers.Find(shaky, 60, MarkerDetail.Fewer), MotionKeyMarkers.Find(shaky, 60, MarkerDetail.Normal),
            MotionKeyMarkers.Find(shaky, 60, MarkerDetail.More));
        check(shakyMore.Of(B1).Length > 40 && shakyMore.Of(B1).Length > shakyFewer.Of(B1).Length, "key poses: the shaky swing's markers are dense at More");
        check(shakyFewer.Poses.SequenceEqual(shakyNormal.Poses) && shakyFewer.Poses.SequenceEqual(shakyMore.Poses), "key poses: the same at Fewer, Normal and More");
        check(MotionKeyMarkers.Poses(shakyMore.Bones, 60).Select(p => p.Frame).SequenceEqual([0, 60]) && shakyMore.Poses.Length > 2 &&
              shakyMore.Poses.Skip(1).SkipLast(1).All(p => p.Frame is > 0 and < 60),
            "key poses: a busy run doesn't collapse to the ends");
    }

    private static void Poses(Action<bool, string> check)
    {
        var bones = new Dictionary<string, ImmutableArray<int>>
        {
            ["A"] = [0, 10, 30], ["B"] = [0, 10, 30], ["C"] = [0, 10, 30], ["D"] = [0, 11, 30],
            ["E"] = [0, 20, 30], ["F"] = [0, 30], ["G"] = [0, 30], ["H"] = [0, 30],
        };
        var poses = MotionKeyMarkers.Poses(bones, 30);
        check(poses.Select(p => p.Frame).SequenceEqual([0, 10, 30]) && poses[1].Bones == 4, "key poses: quarter threshold, merged within two frames");
        check(MotionKeyMarkers.Poses(new Dictionary<string, ImmutableArray<int>>(), 30).SequenceEqual([new KeyPose(0, 0), new KeyPose(30, 0)]), "key poses: ends only for a still clip");
    }

    /// <summary>n_root stays still, b1 swings 30 degrees about Z once over 60 frames, b2 turns steadily to 90 degrees about X.</summary>
    internal static BoneTransform[] Swing(int sample, float frame) =>
    [
        T(Vector3.Zero),
        T(Vector3.UnitX, Q(Vector3.UnitZ, 30 * MathF.Sin(2 * MathF.PI * frame / 60))),
        T(Vector3.UnitY, Q(Vector3.UnitX, 90 * frame / 60)),
    ];

    private static bool Near(ImmutableArray<int> frames, int frame) => frames.Any(f => Math.Abs(f - frame) <= 1);

    internal static SkeletonDescription Rig() => new("marker-rig", "marker-rig-fingerprint",
        [new("n_root", -1, 0, T(Vector3.Zero)), new(B1, 0, 0, T(Vector3.UnitX)), new(B2, 0, 0, T(Vector3.UnitY))], [], [], []);

    internal static MotionClip Clip(int samples, float frames, Func<int, float, BoneTransform[]> pose, bool loops = false)
    {
        var poses = Enumerable.Range(0, samples).Select(i => pose(i, frames * i / (samples - 1))).ToArray();
        var made = MotionClip.FromPoses(Rig(), frames / TimelineDocument.Fps, poses);
        var clip = new MotionClip(Rig(), made.Duration, made.Samples) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    internal static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    internal static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static void Data(Action<bool, string> check, Action<Action, string> reject)
    {
        var doc = MotionEdits.Add(Empty(60), MotionLayerKind.Offset, 0, 60, out var other, out _);
        var added = MotionEdits.AddMotionKeys(doc, out var key, out var error);
        var layer = MotionEdits.MotionKeysLayer(added)!;
        check(error == null && added.Motion[0].Key == key && layer.Key == key, "motion keys: added as the first layer");
        check(layer is { Kind: MotionLayerKind.Offset, Start: 0, End: 60, FadeIn: 0, FadeOut: 0, Amount: 1f, Components: PoseComponents.All,
            Interpolation: MotionInterpolation.Smooth, Name: "Motion keys", Weights.IsEmpty: true } && layer.Timing == new MotionKeyTiming() && MotionEdits.IsMotionKeys(layer),
            "motion keys: its settings");
        var again = MotionEdits.AddMotionKeys(added, out var key2, out var error2);
        check(ReferenceEquals(again, added) && key2 == key && error2 == null, "motion keys: an existing layer is reused");
        var muted = MotionEdits.SetEnabled(added, key, false);
        check(ReferenceEquals(MotionEdits.AddMotionKeys(muted, out var key3, out _), muted) && key3 == key, "motion keys: a muted layer is reused, still muted");
        MotionEdits.AddMotionKeys(Empty(60) with { Expression = true }, out _, out var exprError);
        check(exprError != null, "motion keys: refused on an expression timeline");
        var dup = MotionEdits.Duplicate(added, key, out var copy);
        check(MotionEdits.Find(dup, copy)!.Timing == null && MotionEdits.MotionKeysLayer(dup)!.Key == key, "motion keys: a duplicate is an ordinary offset");
        var pasted = MotionEdits.Paste(Empty(60), [layer], 60, out var created, out _);
        check(MotionEdits.Find(pasted, created[0])!.Timing == null && MotionEdits.MotionKeysLayer(pasted) == null, "motion keys: a pasted copy is an ordinary offset");
        check(!MotionEdits.IsMotionKeys(MotionEdits.Find(doc, other)!) && !MotionEdits.IsMotionKeys(layer with { Kind = MotionLayerKind.Pose }),
            "motion keys: only an offset with timing is the Motion keys layer");

        var moves = ImmutableArray.Create(new MotionKeyMove(null, 20, 25, MotionKeyChange.Moved), new MotionKeyMove(B1, 30.5f, 31, MotionKeyChange.Added),
            new MotionKeyMove(B2, 40, 0, MotionKeyChange.Deleted), new MotionKeyMove(B1, 45, 47, MotionKeyChange.Pinned));
        var detailed = MotionEdits.SetDetail(added, key, MarkerDetail.More);
        check(MotionEdits.MotionKeysLayer(detailed)!.Timing is { Detail: MarkerDetail.More, Moves.IsEmpty: true }, "motion keys: SetDetail sets the detail");
        check(MotionEdits.MotionKeysLayer(MotionEdits.SetDetail(detailed, key, MarkerDetail.Normal))!.Timing is { Detail: MarkerDetail.Normal, Moves.IsEmpty: true },
            "motion keys: SetDetail round trip");
        check(ReferenceEquals(MotionEdits.SetDetail(added, other, MarkerDetail.More), added), "motion keys: SetDetail ignores other layers");
        check(ReferenceEquals(MotionEdits.SetDetail(added, key, MarkerDetail.Normal), added), "motion keys: SetDetail with the same detail is unchanged");
        var timed = MotionEdits.Replace(added, layer with { Timing = new MotionKeyTiming(MarkerDetail.Normal, moves) });
        check(MotionEdits.MotionKeysLayer(MotionEdits.SetDetail(timed, key, MarkerDetail.Fewer))!.Timing is { Detail: MarkerDetail.Fewer } kept && kept.Moves.SequenceEqual(moves),
            "motion keys: SetDetail keeps the moves");

        var withMoves = layer with { Timing = new MotionKeyTiming(MarkerDetail.More, moves) };
        check(!MotionEdits.Same(layer, layer with { Timing = new MotionKeyTiming(MarkerDetail.More) }) && !MotionEdits.Same(layer, layer with { Timing = null }) &&
              MotionEdits.Same(layer, layer with { Timing = new MotionKeyTiming() }), "motion keys: layers differ by their detail");
        check(MotionEdits.Same(layer, layer with { Timing = new MotionKeyTiming() with { Moves = default } }), "motion keys: unset moves are no moves");
        check(MotionEdits.Same(withMoves, withMoves with { Timing = new MotionKeyTiming(MarkerDetail.More, [.. moves]) }) &&
              !MotionEdits.Same(withMoves, withMoves with { Timing = new MotionKeyTiming(MarkerDetail.More, moves.SetItem(1, moves[1] with { Frame = 32 })) }) &&
              !MotionEdits.Same(withMoves, withMoves with { Timing = new MotionKeyTiming(MarkerDetail.More, moves.RemoveAt(2)) }) &&
              !MotionEdits.Same(withMoves, layer), "motion keys: layers differ by their moves, compared by content");

        // Each reject is valid but for the timing: the same layer without it validates.
        void Refused(MotionLayer wrong, string what)
        {
            reject(() => MotionEvaluator.Validate(wrong), what);
            MotionEvaluator.Validate(wrong with { Timing = null });
        }
        Refused(layer with { Kind = MotionLayerKind.Pose }, "motion keys: timing only on an offset");
        Refused(layer with { Start = 1 }, "motion keys: starts at frame 0");
        Refused(layer with { FadeIn = 1 }, "motion keys: no fades");
        Refused(layer with { FadeOut = 1 }, "motion keys: no fade out");
        Refused(layer with { Weights = [new MotionWeight(10, .5f)] }, "motion keys: no weight points");
        Refused(layer with { Bones = [B1] }, "motion keys: no bone limit");
        Refused(layer with { Timing = new MotionKeyTiming((MarkerDetail)7) }, "motion keys: unknown detail");
        MotionKeyTiming Moving(MotionKeyMove move) => new(MarkerDetail.Normal, [move]);
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, 10, 10, (MotionKeyChange)7)) }, "motion keys: unknown change");
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, float.NaN, 10, MotionKeyChange.Moved)) }, "motion keys: a source that isn't a number");
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, float.PositiveInfinity, 10, MotionKeyChange.Moved)) }, "motion keys: an endless source");
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, -1, 10, MotionKeyChange.Moved)) }, "motion keys: a source before frame 0");
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, TimelineDocument.MaxFrames + 1, 10, MotionKeyChange.Moved)) }, "motion keys: a source past the last frame");
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, 10, -1, MotionKeyChange.Moved)) }, "motion keys: a frame before frame 0");
        Refused(layer with { Timing = Moving(new MotionKeyMove(B1, 10, TimelineDocument.MaxFrames + 1, MotionKeyChange.Moved)) }, "motion keys: a frame past the last frame");
        Refused(layer with { Timing = Moving(new MotionKeyMove("", 10, 10, MotionKeyChange.Moved)) }, "motion keys: a bone without a name");
        Refused(layer with { Timing = Moving(null!) }, "motion keys: a missing move");
        var many = Enumerable.Range(0, MotionKeyTiming.MaxMoves + 1).Select(i => new MotionKeyMove(B1, i % 60, i % 60, MotionKeyChange.Moved)).ToImmutableArray();
        Refused(layer with { Timing = new MotionKeyTiming(MarkerDetail.Normal, many) }, "motion keys: too many moves");
        MotionEvaluator.Validate(withMoves);
        MotionEvaluator.Validate(layer with { Timing = new MotionKeyTiming(MarkerDetail.Normal, many.RemoveAt(0)) });
        MotionEvaluator.Validate(layer with { Timing = new MotionKeyTiming() with { Moves = default } });
        MotionEvaluator.Validate(layer with { Timing = Moving(new MotionKeyMove(null, TimelineDocument.MaxFrames, TimelineDocument.MaxFrames, MotionKeyChange.Added)) });

        Journal(check, layer, moves);
    }

    private static void Journal(Action<bool, string> check, MotionLayer motionKeys, ImmutableArray<MotionKeyMove> moves)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-motion-keys-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose06_start.pap", "pose06_start.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "start", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var zero = MotionTransform.Identity.ToBone();
            var marked = motionKeys with
            {
                Timing = new MotionKeyTiming(MarkerDetail.More, moves),
                Keys =
                [
                    new MotionKey(10, ImmutableDictionary<string, BoneTransform>.Empty.Add(B1,
                        new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .2f), Vector3.One))),
                    new MotionKey(30, ImmutableDictionary<string, BoneTransform>.Empty.Add(B1, zero).Add(B2, zero)),
                ],
            };
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(true, 0, null, [marked]));
            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 1 && MotionEdits.Same(loaded[0], marked) && loaded[0].Timing is { Detail: MarkerDetail.More } timing && timing.Moves.SequenceEqual(moves),
                "motion keys: a journal keeps the layer, its keys, its detail and its moves");

            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json["Request"]!["Timeline"]!["Motion"]![0]!["Timing"]!.AsObject().Remove("Detail"), "motion keys: a journal stores the detail as Detail");
            File.WriteAllText(path, json.ToJsonString());
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0].Timing is { Detail: MarkerDetail.Normal } normal && normal.Moves.SequenceEqual(moves),
                "motion keys: a journal without Detail loads as Normal");

            // A journal from before editable keys: the layer's settings were Markers, with a reach.
            json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var stored = json["Request"]!["Timeline"]!["Motion"]![0]!.AsObject();
            check(stored.Remove("Timing"), "motion keys: a journal stores the timing as Timing");
            stored["Markers"] = JsonNode.Parse("""{"Detail": 1, "Reach": 2}""");
            File.WriteAllText(path, json.ToJsonString());
            var old = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single();
            check(old is { Kind: MotionLayerKind.Offset, Timing: null, Name: "Motion keys" } && MotionEdits.Same(old, marked with { Timing = null }) && !MotionEdits.IsMotionKeys(old),
                "motion keys: an old journal's layer loads as an ordinary offset with its keys");
            // Old builds played the layer as an offset: its zero keys hold the motion where they did.
            var before = Clip(61, 60, Swing);
            MotionEvaluator.Apply(before, [marked with { Timing = null }]);
            var after = Clip(61, 60, Swing);
            MotionEvaluator.Apply(after, [old]);
            var untouched = Clip(61, 60, Swing);
            check(Enumerable.Range(0, before.Samples).All(sample => Enumerable.Range(0, 3).All(bone => before.Get(sample, bone) == after.Get(sample, bone))) &&
                  Enumerable.Range(0, before.Samples).Any(sample => before.Get(sample, 1) != untouched.Get(sample, 1)),
                "motion keys: an old journal's layer plays as it did");

            // The moves stay small however long the clip: 300 of them, the most a layer would plausibly hold, at any frame.
            var compact = new System.Text.Json.JsonSerializerOptions { IncludeFields = true };
            foreach (var length in new[] { 60, TimelineDocument.MaxFrames })
            {
                var many = Enumerable.Range(0, 300).Select(i => new MotionKeyMove(i % 3 == 0 ? null : "j_sebo_c", length * (i + .37f) / 300, length * (i + 1) / 300,
                    (MotionKeyChange)(i % 3))).ToImmutableArray();
                var big = marked with { End = length, Timing = new MotionKeyTiming(MarkerDetail.More, many) };
                MotionEvaluator.Validate(big);
                var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(big, compact).Length;
                check(size < 64 * 1024, $"motion keys: 300 moves on a {length} frame clip serialise in {size} bytes, under 64 KiB");
            }
        }
        finally { Directory.Delete(temp, true); }
    }

    private static TimelineDocument Empty(int length = 100) => new(length, length, null, [], 1);
}
