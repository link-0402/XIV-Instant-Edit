using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;
using static MotionKeyMarkersFixture;

/// <summary>
/// Editable motion keys: the keys a Motion keys layer plays, resolved from the found markers and the user's moves,
/// deletes and added keys.
/// </summary>
internal static class EditableMotionKeysFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Resolve(check);
        Edits(check);
        KeyEdits(check);
        Identity(check);
        Evaluate(check);
        DrawnBake(check);
        Cuts(check);
        CutEdges(check);
        Editor(check);
        Gestures(check);
        Rows(check);
    }

    /// <summary>
    /// The Motion keys layer's rows: a diamond per key pose on its own row and per planned key on a bone's, each grabbed as a key with a
    /// value or without; while its keys are found, its value keys as an offset's. The curve view's strip and the panel's bone line.
    /// </summary>
    private static void Rows(Action<bool, string> check)
    {
        var markers = Markers(80);
        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));
        var geometry = new TimelineGeometry(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9);
        TimelineEditor Shown(MotionMarkerSet? found)
        {
            var made = new TimelineEditor(Empty(100)) { Markers = found, Snap = false };
            made.EditMotionKeys(0);
            made.MarkerBones = markers.Moving;
            made.SetWidth(400);
            return made;
        }
        // The middle of a row as the editor lays it out, at a frame's x.
        Vector2 At(TimelineEditor e, float frame, int row)
        {
            var laid = geometry with { Layout = e.Layout };
            return new Vector2(laid.Legend + e.View.X(frame), laid.RowTop(row) + laid.RowHeight(row) / 2);
        }
        static int BoneRow(TimelineEditor e, string bone) =>
            Enumerable.Range(e.Layout.MotionFirstRow, e.Layout.MotionRows).First(row => e.Layout.BoneAt(row) is { Bone: var name } && name == bone);
        TimelineHit Hit(TimelineEditor e, float frame, int row) => e.HitTest(geometry, At(e, frame, row));

        var editor = Shown(markers);
        var layer = MotionEdits.MotionKeysLayer(editor.Document)!;
        var layerRow = editor.Layout.LayerRow(0);
        check(layer.Keys.IsEmpty && TimelineLayout.Unfolds(layer) && editor.IsUnfolded(layer.Key) && editor.Layout.BoneRows(0) == 2,
            "rows: with no keys the layer unfolds into its bones' rows");
        check(Hit(editor, 50, layerRow) is { Part: TimelinePart.LayerKey, KeyFrame: 50, Layer: var poseLayer } && poseLayer == layer.Key &&
              Hit(editor, 100, layerRow) is { Part: TimelinePart.LayerKey, KeyFrame: 100 }, "rows: a key pose without a value is a key on the layer's row");
        check(Hit(editor, 20, BoneRow(editor, B1)) is { Part: TimelinePart.BoneKey, KeyFrame: 20, Bone: B1 } &&
              Hit(editor, 80, BoneRow(editor, B1)) is { Part: TimelinePart.BoneKey, KeyFrame: 80, Bone: B1 } &&
              Hit(editor, 50, BoneRow(editor, B2)) is { Part: TimelinePart.BoneKey, KeyFrame: 50, Bone: B2 },
            "rows: a bone's planned keys without a value are keys on its row");
        check(Hit(editor, 20, layerRow) is not { Part: TimelinePart.LayerKey } && Hit(editor, 35, BoneRow(editor, B1)) is { Part: TimelinePart.BoneLane, Bone: B1 },
            "rows: a bone's own key is not on the layer's row, and between keys is the empty row");

        // A value between the key poses keys that bone alone: its row has the key, the layer's row doesn't.
        editor.Commit(editor.WithMotionKeys(MotionEdits.SetKey(editor.Document, layer.Key, 30, B2, turn)));
        check(editor.KeyPlan!.KeyAt(B2, 30) != null && Hit(editor, 30, layerRow) is not { Part: TimelinePart.LayerKey } &&
              Hit(editor, 30, BoneRow(editor, B2)) is { Part: TimelinePart.BoneKey, KeyFrame: 30, Bone: B2 },
            "rows: a bone key with a value is on its row, not the layer's");

        // While the keys are found the layer is an offset: its value keys are its keys.
        var waiting = Shown(null);
        var waitingKey = MotionEdits.MotionKeysLayer(waiting.Document)!.Key;
        waiting.Commit(MotionEdits.SetKey(waiting.Document, waitingKey, 30, B2, turn));
        check(waiting.KeyPlan == null && Hit(waiting, 30, waiting.Layout.LayerRow(0)) is { Part: TimelinePart.LayerKey, KeyFrame: 30 } &&
              Hit(waiting, 50, waiting.Layout.LayerRow(0)) is not { Part: TimelinePart.LayerKey },
            "rows: while the keys are found the layer's value keys are its keys");

        // The curve view's strip: the value changes as an offset, with a dot at every key of the bone, unedited ones at no change.
        var plan = editor.KeyPlan!;
        var keyed = MotionEdits.MotionKeysLayer(editor.Document)!;
        var strip = MotionKeyPlans.AsOffset(keyed, plan, B1);
        check(strip.Timing == null && strip.Keys.Where(key => key.Bones.ContainsKey(B1)).Select(key => key.Frame).SequenceEqual(Frames(plan, B1)) &&
              strip.Keys.All(key => !key.Bones.TryGetValue(B1, out var value) || MotionKeyPlans.IsIdentity(value)) &&
              MotionCurves.OfKeys(strip, B1, 0, 100) is { } curve && curve.Keys.Select(key => key.Frame).SequenceEqual(Frames(plan, B1)),
            "curve view: the strip has a dot at every key of the bone, unedited ones at no change");
        static bool SameCurve(KeyCurve? a, KeyCurve? b) => a != null && b != null && a.Keys.SequenceEqual(b.Keys) && a.Samples.Frames.SequenceEqual(b.Samples.Frames) &&
            Enumerable.Range(0, MotionCurves.Channels).All(c => a.Samples.Values[c] is { } va ? b.Samples.Values[c] is { } vb && va.SequenceEqual(vb) : b.Samples.Values[c] == null);
        check(MotionKeyPlans.AsOffset(keyed, plan, B2).Keys.Where(key => key.Bones.TryGetValue(B2, out var value) && !MotionKeyPlans.IsIdentity(value))
                  .Select(key => key.Frame).SequenceEqual([30]) &&
              SameCurve(MotionCurves.OfKeys(MotionKeyPlans.AsOffset(keyed, plan, B2), B2, 0, 100), MotionCurves.OfKeys(MotionKeyPlans.AsOffset(keyed, plan), B2, 0, 100)),
            "curve view: an edited bone's strip curve is the evaluator's offset curve");

        // A value set on a found key (not between keys) through the editor: no timing change, and the strip shows it at that key alone.
        var movesBefore = MotionEdits.MotionKeysLayer(editor.Document)!.Timing!.Moves;
        editor.Commit(editor.WithMotionKeys(MotionEdits.SetKey(editor.Document, layer.Key, 80, B1, turn)));
        var posedPlan = editor.KeyPlan!;
        var posedStrip = MotionKeyPlans.AsOffset(MotionEdits.MotionKeysLayer(editor.Document)!, posedPlan, B1);
        var posedCurve = MotionCurves.OfKeys(posedStrip, B1, 0, 100);
        float TurnAt(int frame) => posedCurve!.Samples.Values[2]![posedCurve.Keys.Single(k => k.Frame == frame).Sample];
        check(MotionEdits.MotionKeysLayer(editor.Document)!.Timing!.Moves.SequenceEqual(movesBefore) && posedPlan.KeyAt(B1, 80) is { Found: true } &&
              Frames(posedPlan, B1).SequenceEqual(Frames(plan, B1)) && posedCurve != null && posedCurve.Keys.Select(k => k.Frame).SequenceEqual(Frames(plan, B1)) &&
              MathF.Abs(TurnAt(80)) > 1 && Frames(plan, B1).Where(f => f != 80).All(f => MathF.Abs(TurnAt(f)) < 1e-3f),
            "curve view: a value set on a found key shows at that key alone, the others at no change");

        var ordinary = MotionEdits.SetKey(MotionEdits.Add(Empty(100), MotionLayerKind.Offset, 0, 100, out var ordinaryKey, out _), ordinaryKey, 20, B1, turn);
        var plainLayer = MotionEdits.Find(ordinary, ordinaryKey)!;
        check(TimelineGeometry.KeyFrames(plainLayer, null, plan).SequenceEqual([20]) && TimelineGeometry.KeyFrames(plainLayer, B1, plan).SequenceEqual([20]) &&
              !TimelineGeometry.KeyFrames(plainLayer, B2, plan).Any(), "rows: an ordinary layer's rows keep its own keys");

        // The layer covers the whole clip: its bar has no fade handles or edges to grab, only keys and the bar.
        var top = (TimelineEditor e, float frame) =>
        {
            var laid = geometry with { Layout = e.Layout };
            return e.HitTest(geometry, new Vector2(laid.Legend + e.View.X(frame), laid.RowTop(e.Layout.LayerRow(0)) + 2));
        };
        check(top(editor, 0) is { Part: TimelinePart.LayerBody } && top(editor, 1) is { Part: TimelinePart.LayerBody } &&
              top(editor, 99) is { Part: TimelinePart.LayerBody } && top(editor, 100) is { Part: TimelinePart.LayerBody },
            "rows: the Motion keys layer's bar has no fade handles or edges");
        var plainEditor = new TimelineEditor(ordinary);
        plainEditor.SetWidth(400);
        check(top(plainEditor, 0) is { Part: TimelinePart.LayerFadeIn }, "rows: an ordinary layer keeps its fade handles");
    }

    private const int R1 = 1, R2 = 2;

    private static void Evaluate(Action<bool, string> check)
    {
        var clip = Clip(61, 60, Swing);
        var (prev, p, next) = Room(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal));

        // A key pose's source a thousandth of a frame off its frame: every bone retimes, by too little to see.
        var near = true;
        foreach (var loops in new[] { false, true })
            foreach (var detail in new[] { MarkerDetail.Fewer, MarkerDetail.Normal, MarkerDetail.More })
                foreach (var ease in new[] { MotionInterpolation.Smooth, MotionInterpolation.Linear })
                {
                    var looped = Clip(61, 60, Swing, loops);
                    var markers = MotionKeyMarkers.Find(looped, 60, detail);
                    var inner = markers.Poses.First(pose => pose.Frame is > 0 and < 60).Frame;
                    var layer = KeysLayer(ease, detail, [new MotionKeyMove(null, inner + .001f, inner, MotionKeyChange.Moved)],
                        [Value(inner, B1, T(Vector3.Zero)), Value(10, B2, T(Vector3.Zero))]);
                    var plan = MotionKeyPlans.Resolve(markers, layer.Timing!, layer.Keys);
                    var baked = Baked(looped, layer);
                    near &= plan.Retimes(B1) && plan.Retimes(B2) && MotionEvaluator.Active(layer) &&
                            Enumerable.Range(0, 61).All(i => Enumerable.Range(0, 3).All(b => Near(baked.Get(i, b), looped.Get(i, b))));
                }
        check(near, "evaluate: a retime by a hair with zero keys plays the clip, looping or not, at every detail and ease");

        check(!MotionEvaluator.Active(KeysLayer()) && Baked(clip, KeysLayer()).Values.SequenceEqual(clip.Values) &&
              Baked(clip, KeysLayer(keys: [Value(p, B1, T(Vector3.Zero)), Value(3, B2, T(Vector3.Zero))])).Values.SequenceEqual(clip.Values),
            "evaluate: an unedited layer, with or without zero keys, leaves the clip as it was");

        var retime = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)]);
        var retimePlan = MotionKeyPlans.Resolve(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), retime.Timing!, []);
        var retimed = Baked(clip, retime);
        check(Near(retimed.Get(p + 10, R1), clip.Get(p, R1)) && Near(retimed.Get(p + 10, R2), clip.Get(p, R2)) &&
              !Near(retimed.Get(p + 10, R1), clip.Get(p + 10, R1)), "pose retime: at its new frame every moving bone plays the key pose");
        check(Enumerable.Range(0, 61).Where(i => i <= prev || i >= next).All(i => Same(retimed, clip, i)), "pose retime: up to the key pose before and from the next one on, the clip");
        check(Near(retimed.Get(p + 5, R1), clip.Pose(retimePlan.SourceAt(B1, p + 5))[R1], 1e-6f) && retimePlan.SourceAt(B1, p + 5) is var s && MathF.Abs(s - p - 5) > .5f,
            "pose retime: between keys a bone plays its motion where the time map says");

        var boneRetimed = Baked(clip, KeysLayer(moves: [new MotionKeyMove(B1, p, p + 5, MotionKeyChange.Moved)]));
        check(Enumerable.Range(0, 61).All(i => boneRetimed.Get(i, R2) == clip.Get(i, R2)) && Near(boneRetimed.Get(p + 5, R1), clip.Get(p, R1)),
            "bone retime: only that bone plays at other times");

        var custom = new MotionCurve(.2f, .9f, .4f, 1.3f);
        foreach (var (name, ease, own) in new[] { ("step", MotionInterpolation.Step, (MotionInterpolation?)null), ("linear", MotionInterpolation.Linear, null), ("flow", MotionInterpolation.Flow, null),
                     ("custom", MotionInterpolation.Smooth, MotionInterpolation.Custom) })
        {
            var deleted = KeysLayer(ease, moves: [new MotionKeyMove(null, p, 0, MotionKeyChange.Deleted)]);
            var plan = MotionKeyPlans.Resolve(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), deleted.Timing!, []);
            var (from, to) = plan.Smoothed(B1).Single();
            if (own != null)
                deleted = deleted with { Keys = [new MotionKey((int)from, ImmutableDictionary<string, BoneTransform>.Empty.Add(B1, T(Vector3.Zero)), Ease: own, Curve: custom)] };
            var kept = plan.Of(B1);
            var curves = kept.Select(k => k.Frame == (int)from && own != null ? custom : MotionEvaluator.CurveOf(ease, null)).ToArray();
            var values = kept.Select(k => clip.Pose(k.Source)[R1]).ToArray();
            var smoothed = Baked(clip, deleted);
            check(from < p && to > p && Enumerable.Range(0, 61).Where(i => i > from && i < to).All(i =>
                      Near(smoothed.Get(i, R1), MotionEvaluator.Sample([.. kept.Select(k => k.Frame)], values, curves, i), 1e-6f)) &&
                  smoothed.Get((int)from, R1) == clip.Get((int)from, R1) && smoothed.Get((int)to, R1) == clip.Get((int)to, R1) &&
                  !Near(smoothed.Get(p, R1), clip.Get(p, R1), 1e-6f), $"pose delete ({name}): the bone's clean curve between its kept neighbours");
        }

        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));
        var valued = KeysLayer(keys: [Value(p, B1, turn)]);
        var valuePlan = MotionKeyPlans.Resolve(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), valued.Timing!, valued.Keys);
        var b1Keys = valuePlan.Of(B1).Select(k => k.Frame).ToArray();
        var (before, after) = (b1Keys.Last(f => f < p), b1Keys.First(f => f > p));
        var turned = Baked(clip, valued);
        check(Near(turned.Get(p, R1), clip.Get(p, R1) with { Rotation = clip.Get(p, R1).Rotation * turn.Rotation }, 1e-6f), "value: the turn at its key");
        check(Near(turned.Get(before, R1), clip.Get(before, R1), 1e-6f) && Near(turned.Get(after, R1), clip.Get(after, R1), 1e-6f) &&
              !Near(turned.Get((before + p) / 2, R1), clip.Get((before + p) / 2, R1)), "value: the bone's keys either side keep the clip's value");
        check(Enumerable.Range(0, 61).Where(i => i <= before || i >= after).All(i => Near(turned.Get(i, R1), clip.Get(i, R1), 1e-6f)) &&
              Enumerable.Range(0, 61).All(i => turned.Get(i, R2) == clip.Get(i, R2)), "value: outside those keys and on other bones, the clip");
        // A key pose added inside a turn's ease takes the eased turn there: the output at its frame stays as it was. Next to the
        // key pose p it would take that one's place, so it is refused there.
        var mid = (before + p) / 2;
        MotionKeyEdits.AddKeyPose(new TimelineDocument(60, 60, null, [], 1) with { Motion = [valued] }, valued.Key, valuePlan, mid, out var midError);
        check(mid > before && mid < p && p - mid <= 2 && midError != null, "add key pose: refused next to a found key pose");
        var (keyAt, addAt) = b1Keys.Zip(b1Keys.Skip(1)).SelectMany(pair => Enumerable.Range(pair.First + 1, Math.Max(0, pair.Second - pair.First - 1)).Select(f => (pair.First, f)))
            .First(c => valuePlan.PoseAt(c.First) == null && valuePlan.Poses.All(pose => MathF.Abs(pose.Source - c.f) > 2));
        var easing = KeysLayer(keys: [Value(keyAt, B1, turn)]);
        var easingPlan = MotionKeyPlans.Resolve(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), easing.Timing!, easing.Keys);
        var addedPose = MotionKeyEdits.AddKeyPose(new TimelineDocument(60, 60, null, [], 1) with { Motion = [easing] }, easing.Key, easingPlan, addAt, out var addAtError);
        var (easedBake, poseBake) = (Baked(clip, easing), Baked(clip, MotionEdits.Find(addedPose, easing.Key)!));
        check(addAtError == null && MotionEdits.Find(addedPose, easing.Key)!.Timing!.Moves.Any(m => m is { Bone: null, Frame: var f } && f == addAt) &&
              !Near(easedBake.Get(addAt, R1), clip.Get(addAt, R1), 1e-6f) && Near(poseBake.Get(addAt, R1), easedBake.Get(addAt, R1), 1e-5f),
            $"add key pose: inside a value change (key {keyAt}, added at {addAt}), the output at its frame as before");

        var eased = KeysLayer(keys: [new MotionKey(p, ImmutableDictionary<string, BoneTransform>.Empty.Add(B1, turn), Ease: MotionInterpolation.Step), Value(3, B2, T(Vector3.Zero))]);
        var easedPlan = MotionKeyPlans.Resolve(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), eased.Timing!, eased.Keys);
        var plain = MotionKeyPlans.AsOffset(eased, easedPlan);
        check(plain.Timing == null && plain.Keys.Select(k => k.Frame).SequenceEqual(easedPlan.Of(B1).Select(k => k.Frame)) && plain.Keys.All(k => k.Bones.Keys.SequenceEqual([B1])) &&
              plain.Keys.Single(k => k.Frame == p) is { Ease: MotionInterpolation.Step } atP && atP.Bones[B1] == turn &&
              plain.Keys.Where(k => k.Frame != p).All(k => MotionKeyPlans.IsIdentity(k.Bones[B1])),
            "as offset: the changed values, no change at the bone's other keys, zero values elsewhere gone, own eases kept");

        // A smoothed span plays the curve between its ends only: a key inside it doesn't shape it.
        MotionKeyPlan Spanned(params float[] keys) => new([new PlannedPose(0, 0), new PlannedPose(60, 60)], 60, false, [B1],
            new Dictionary<string, ImmutableArray<PlannedKey>>(StringComparer.Ordinal) { [B1] = [.. keys.Select(k => new PlannedKey(k, (int)k, k is 0 or 60))] },
            new Dictionary<string, ImmutableArray<(float From, float To)>>(StringComparer.Ordinal) { [B1] = [(20f, 45f)] });
        var (with, without) = (clip.Clone(), clip.Clone());
        MotionKeyWarp.Apply(with, KeysLayer(), Spanned(0, 20, 30, 45, 60), MotionEvaluator.Index(clip.Skeleton), default);
        MotionKeyWarp.Apply(without, KeysLayer(), Spanned(0, 20, 45, 60), MotionEvaluator.Index(clip.Skeleton), default);
        check(Enumerable.Range(0, 61).All(i => with.Get(i, R1) == without.Get(i, R1)) && !Near(with.Get(30, R1), clip.Get(30, R1)),
            "smoothed: a key inside the span doesn't shape its curve");

        // Deleting key pose p, then adding a key between it and the next key pose, changes nothing; the key's value goes on the clean curve.
        var deletePose = new MotionKeyMove(null, p, 0, MotionKeyChange.Deleted);
        var inside = (p + next) / 2;
        var addInside = new MotionKeyMove(B2, inside, inside, MotionKeyChange.Added);
        var deleteOnly = Baked(clip, KeysLayer(moves: [deletePose]));
        var addedInside = Baked(clip, KeysLayer(moves: [deletePose, addInside]));
        check(inside - p > 2 && Enumerable.Range(0, 61).All(i => Enumerable.Range(0, 3).All(b => Near(addedInside.Get(i, b), deleteOnly.Get(i, b), 1e-5f))) &&
              !Near(deleteOnly.Get(inside, R2), clip.Get(inside, R2), 1e-6f), "pose delete, then a key added inside its span: the output stays as it was");
        var turnedInside = Baked(clip, KeysLayer(moves: [deletePose, addInside], keys: [Value(inside, B2, turn)]));
        check(Near(turnedInside.Get(inside, R2), deleteOnly.Get(inside, R2) with { Rotation = deleteOnly.Get(inside, R2).Rotation * turn.Rotation }, 1e-5f),
            "pose delete, then a key added inside its span: its value change goes on the clean curve");
        // A value edit inside the span keys the bone there without ending the span: only its value change goes on top.
        var valuedInside = KeysLayer(moves: [deletePose], keys: [Value(inside, B2, turn)]);
        var valuedPlan = MotionKeyPlans.Resolve(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), valuedInside.Timing!, valuedInside.Keys);
        var b2Keys = valuedPlan.Of(B2).Select(k => k.Frame).ToArray();
        var (b2Before, b2After) = (b2Keys.Last(k => k < inside), b2Keys.First(k => k > inside));
        var valuedOut = Baked(clip, valuedInside);
        var onTop = deleteOnly.Clone();
        MotionEvaluator.Apply(onTop, [MotionKeyPlans.AsOffset(valuedInside, valuedPlan)]);
        check(valuedPlan.KeyAt(B2, inside) is { Source: var s15 } && s15 == inside && valuedPlan.Smoothed(B2).SequenceEqual(MotionKeyPlans.Resolve(
                  MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal), new MotionKeyTiming(MarkerDetail.Normal, [deletePose]), []).Smoothed(B2)) &&
              Enumerable.Range(0, 61).All(i => Enumerable.Range(0, 3).All(b => b == R2 && i > b2Before && i < b2After || Near(valuedOut.Get(i, b), deleteOnly.Get(i, b), 1e-5f))) &&
              Enumerable.Range(0, 61).All(i => Near(valuedOut.Get(i, R2), onTop.Get(i, R2), 1e-5f)),
            "pose delete, then a value edit inside its span: outside the bone's value change, the output stays as it was");

        var still = Baked(clip, KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)], keys: [Value(p + 10, B1, turn)], amount: 0));
        check(Near(still.Get(p + 10, R1), clip.Get(p, R1)), "strength 0: still retimed, no value change");

        var parity = true;
        foreach (var layer in new[] { retime, KeysLayer(MotionInterpolation.Linear, moves: [new MotionKeyMove(null, p, 0, MotionKeyChange.Deleted)]), valued })
        {
            var baked = Baked(clip, layer);
            for (var i = 0; i < 61; i++)
            {
                var frame = clip.Frame(i);
                var pose = MotionEvaluator.ApplyAt(clip.Skeleton, clip.Pose(frame), [layer], frame, 0, 60, source: clip);
                parity &= Enumerable.Range(0, 3).All(b => Near(pose[b], baked.Get(i, b), 1e-5f));
            }
        }
        check(parity, "one pose: with the clip, the same as the bake at every sample");
        var alone = MotionEvaluator.ApplyAt(clip.Skeleton, clip.Pose(p + 10), [retime], p + 10, 0, 60);
        check(Near(alone[R1], clip.Pose(p + 10)[R1], 1e-6f), "one pose: without the clip, no retime");

        var tilt = new MotionLayer("m0", MotionLayerKind.Offset, "Tilt", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Keys: [Value(0, B1, T(Vector3.Zero, Q(Vector3.UnitX, 10))), Value(60, B1, T(Vector3.Zero, Q(Vector3.UnitX, 40)))]);
        var tilted = Baked(clip, tilt);
        check(Baked(clip, tilt, KeysLayer(keys: [Value(p, B2, T(Vector3.Zero))])).Values.SequenceEqual(tilted.Values),
            "under an offset: an unedited Motion keys layer changes nothing");
        var under = Baked(clip, tilt, retime);
        check(Near(under.Get(p + 10, R1), tilted.Get(p, R1)) && !Near(under.Get(p + 10, R1), tilted.Get(p + 10, R1)),
            "under an offset: a retime reads the motion the layer before left");
        check(Enumerable.Range(0, 61).All(i => MotionEvaluator.ApplyAt(clip.Skeleton, clip.Pose(clip.Frame(i)), [tilt, retime], clip.Frame(i), 0, 60, source: clip) is var pose &&
                                               Enumerable.Range(0, 3).All(b => Near(pose[b], under.Get(i, b), 1e-5f))),
            "under an offset: one pose with the clip, the same as the bake");

        var rebuilt = MotionClip.FromPoses(clip.Skeleton, clip.Duration,
            [.. Enumerable.Range(0, clip.Samples).Select(i => Enumerable.Range(0, clip.Bones).Select(b => clip.Get(i, b).ToBone()).ToArray())]);
        check(ReferenceEquals(MotionKeyMarkers.FindCached(rebuilt, 60, MarkerDetail.Normal), MotionKeyMarkers.FindCached(clip, 60, MarkerDetail.Normal)) &&
              Baked(rebuilt, retime).Values.SequenceEqual(retimed.Values), "bake parity: a clip rebuilt from its transforms finds the same markers and bakes the same");

        Hara(check);
        Root(check);

        var cached = MotionKeyMarkers.FindCached(clip, 60, MarkerDetail.Normal);
        check(ReferenceEquals(MotionKeyMarkers.FindCached(clip, 60, MarkerDetail.Normal), cached) &&
              ReferenceEquals(MotionKeyMarkers.FindCached(clip.Clone(), 60, MarkerDetail.Normal), cached), "find cached: the same set for the clip and a clone");
        var changed = clip.Clone();
        changed.Set(30, R1, MotionTransform.From(T(Vector3.UnitX, Q(Vector3.UnitZ, 5))));
        var other = MotionKeyMarkers.FindCached(changed, 60, MarkerDetail.Normal);
        changed.Set(31, R1, MotionTransform.From(T(Vector3.UnitX, Q(Vector3.UnitZ, 5))));
        check(!ReferenceEquals(other, cached) && !ReferenceEquals(MotionKeyMarkers.FindCached(changed, 60, MarkerDetail.Normal), other),
            "find cached: a new set after a sample changes, on a copy or the same clip");
        check(!ReferenceEquals(MotionKeyMarkers.FindCached(clip, 60, MarkerDetail.More), cached) && !ReferenceEquals(MotionKeyMarkers.FindCached(clip, 59, MarkerDetail.Normal), cached),
            "find cached: another detail or length is another set");

        // One pose never searches: before a search has found the keys, only the value changes apply.
        var fresh = Clip(61, 60, (i, frame) => Swing(i, frame * .75f));
        check(MotionKeyMarkers.TryCached(fresh, 60, MarkerDetail.Normal) == null &&
              Near(MotionEvaluator.ApplyAt(fresh.Skeleton, fresh.Pose(p + 10), [retime], p + 10, 0, 60, source: fresh)[R1], fresh.Pose(p + 10)[R1], 1e-6f) &&
              MotionKeyMarkers.TryCached(fresh, 60, MarkerDetail.Normal) == null, "one pose: never searches, and plays no retime until the keys are found");
        var freshSet = MotionKeyMarkers.FindCached(fresh, 60, MarkerDetail.Normal);
        check(ReferenceEquals(MotionKeyMarkers.TryCached(fresh, 60, MarkerDetail.Normal), freshSet) &&
              ReferenceEquals(MotionKeyMarkers.TryCached(fresh.Clone(), 60, MarkerDetail.Normal), freshSet) && MotionKeyMarkers.TryCached(fresh, 61, MarkerDetail.Normal) == null,
            "try cached: the set found, for the clip and a copy; none for another length");

        // The draw thread's bake never searches: before a search, it plays the value changes only and says so.
        var unsearched = Clip(61, 60, (i, frame) => Swing(i, frame * .7f));
        var valuedRetime = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)], keys: [Value(p + 10, B2, turn)]);
        var lookedUp = unsearched.Clone();
        var complete = MotionEvaluator.Apply(lookedUp, [valuedRetime], searchMarkers: false);
        var valueOnly = Baked(unsearched, valuedRetime with { Timing = null });
        check(!complete && MotionKeyMarkers.TryCached(unsearched, 60, MarkerDetail.Normal) == null && lookedUp.Values.SequenceEqual(valueOnly.Values),
            "bake without a search: the keys aren't searched, no retime, the value changes only");
        var searched = Baked(unsearched, valuedRetime);
        var lookedUpAgain = unsearched.Clone();
        check(MotionEvaluator.Apply(lookedUpAgain, [valuedRetime], searchMarkers: false) && lookedUpAgain.Values.SequenceEqual(searched.Values),
            "bake without a search: once found, the keys play as in a searching bake");
        var oneOff = Clip(61, 60, (i, frame) => Swing(i, frame * .72f));
        var oneOffBaked = oneOff.Clone();
        check(MotionEvaluator.Apply(oneOffBaked, [valuedRetime]) && MotionKeyMarkers.TryCached(oneOff, 60, MarkerDetail.Normal) != null,
            "a searching bake (a one-off ask) always has its keys");

        // The timeline's set, handed out every frame, is kept in the shared cache however many other clips bake.
        var timeline = Clip(61, 60, (i, frame) => Swing(i, frame * .9f));
        var search = new MarkerSearch { Start = action => { action(); return Task.CompletedTask; } };
        var timelineDoc = new TimelineDocument(60, 60, null, [], 1);
        var timelineSet = search.Find("timeline", timeline, timelineDoc, MarkerDetail.Normal, gesture: false)!;
        foreach (var speed in new[] { .91f, .92f, .93f, .94f })
            MotionKeyMarkers.FindCached(Clip(61, 60, (i, frame) => Swing(i, frame * speed)), 60, MarkerDetail.Normal);
        var pushedOut = MotionKeyMarkers.TryCached(timeline, 60, MarkerDetail.Normal) == null;
        check(pushedOut && ReferenceEquals(search.Find("timeline", timeline, timelineDoc, MarkerDetail.Normal, gesture: false), timelineSet) &&
              ReferenceEquals(MotionKeyMarkers.TryCached(timeline, 60, MarkerDetail.Normal), timelineSet),
            "keep: the timeline's search puts its set back once other clips pushed it out");
        foreach (var speed in new[] { .95f, .96f, .97f, .98f })
            MotionKeyMarkers.FindCached(Clip(61, 60, (i, frame) => Swing(i, frame * speed)), 60, MarkerDetail.Normal);
        MotionKeyMarkers.Keep(timeline, 60, MarkerDetail.Normal, timelineSet);
        check(ReferenceEquals(MotionKeyMarkers.TryCached(timeline, 60, MarkerDetail.Normal), timelineSet) &&
              ReferenceEquals(MotionKeyMarkers.TryCached(timeline.Clone(), 60, MarkerDetail.Normal), timelineSet),
            "keep: with four other clips cached, the kept set is found for the clip and a copy");

        // A set in use (seen on its clip) is made the newest on every look, so other clips' sets push it out last.
        var inUse = Clip(61, 60, (i, frame) => Swing(i, frame * .6f));
        var inUseSet = MotionKeyMarkers.FindCached(inUse, 60, MarkerDetail.Normal);
        var others = new[] { .62f, .64f, .66f, .68f }.Select(speed => Clip(61, 60, (i, frame) => Swing(i, frame * speed))).ToArray();
        foreach (var other3 in others.Take(3))
            MotionKeyMarkers.FindCached(other3, 60, MarkerDetail.Normal);
        var looked = MotionKeyMarkers.TryCached(inUse, 60, MarkerDetail.Normal);
        MotionKeyMarkers.FindCached(others[3], 60, MarkerDetail.Normal);
        check(ReferenceEquals(looked, inUseSet) && ReferenceEquals(MotionKeyMarkers.TryCached(inUse, 60, MarkerDetail.Normal), inUseSet) &&
              MotionKeyMarkers.TryCached(others[0], 60, MarkerDetail.Normal) == null, "find cached: a set looked up stays, the oldest unused one goes");

        // On a looping clip a retime, a delete and a value change play as on one that plays once, and one pose matches the bake.
        var looping = Clip(61, 60, Swing, loops: true);
        var loopMarkers = MotionKeyMarkers.Find(looping, 60, MarkerDetail.Normal);
        var (lPrev, lp, lNext) = Room(loopMarkers);
        var loopRetime = KeysLayer(moves: [new MotionKeyMove(null, lp, lp + 10, MotionKeyChange.Moved)]);
        var loopDelete = KeysLayer(MotionInterpolation.Linear, moves: [new MotionKeyMove(null, lp, 0, MotionKeyChange.Deleted)]);
        var loopValue = KeysLayer(keys: [Value(lp, B1, turn)]);
        var (lr, ld, lv) = (Baked(looping, loopRetime), Baked(looping, loopDelete), Baked(looping, loopValue));
        check(Near(lr.Get(lp + 10, R1), looping.Get(lp, R1)) && Enumerable.Range(0, 61).Where(i => i <= lPrev || i >= lNext).All(i => Same(lr, looping, i)),
            "looping: a pose retime plays the key pose at its new frame, the clip outside its neighbours");
        var (lFrom, lTo) = MotionKeyPlans.Resolve(loopMarkers, loopDelete.Timing!, []).Smoothed(B1).Single();
        check(Enumerable.Range(0, 61).Where(i => i > lFrom && i < lTo).All(i => Near(ld.Get(i, R1), MotionEvaluator.Sample([(int)lFrom, (int)lTo],
                  [looping.Pose(lFrom)[R1], looping.Pose(lTo)[R1]], [MotionCurve.Linear, MotionCurve.Linear], i), 1e-6f)) &&
              ld.Get((int)lFrom, R1) == looping.Get((int)lFrom, R1) && ld.Get((int)lTo, R1) == looping.Get((int)lTo, R1), "looping: a pose delete plays the clean curve");
        check(Near(lv.Get(lp, R1), looping.Get(lp, R1) with { Rotation = looping.Get(lp, R1).Rotation * turn.Rotation }, 1e-6f) &&
              Near(lv.Get(0, R1), looping.Get(0, R1), 1e-6f) && Near(lv.Get(60, R1), looping.Get(60, R1), 1e-6f), "looping: a value change at its key, the ends as they were");
        var loopParity = true;
        foreach (var (layer, baked) in new[] { (loopRetime, lr), (loopDelete, ld), (loopValue, lv) })
            for (var i = 0; i < 61; i++)
            {
                var frame = looping.Frame(i);
                var pose = MotionEvaluator.ApplyAt(looping.Skeleton, looping.Pose(frame), [layer], frame, 60, 60, source: looping);
                loopParity &= Enumerable.Range(0, 3).All(b => Near(pose[b], baked.Get(i, b), 1e-5f));
            }
        check(loopParity, "looping: one pose with the clip, the same as the bake at every sample");

        // Posing the Motion keys layer measures the change from the retimed motion, which is what shows.
        var f = p + 5;
        var posed = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)], keys: [Value(f, B1, turn)]);
        var warped = Baked(clip, posed with { Amount = 0 });
        Baked(clip, posed);
        var (shown, through) = BonePosing.MotionKeysFrames(clip.Skeleton, clip.Pose(f), [], posed, f, 0, 60, null, false, null, clip);
        check(Near(shown[R1], warped.Get(f, R1), 1e-5f) && !Near(shown[R1], clip.Get(f, R1), 1e-6f) &&
              Near(through[R1], warped.Get(f, R1) with { Rotation = warped.Get(f, R1).Rotation * turn.Rotation }, 1e-5f),
            "posing motion keys: before the layer is the retimed motion, through it the value change on top");
        var rekeyed = PoseEdits.KeyTurns(new TimelineDocument(60, 60, null, [], 1) with { Motion = [posed] }, posed, f, clip.Skeleton, shown, through,
            (MotionTransform[])shown.Clone(), [R1], 1, 0);
        check(MotionEdits.Find(rekeyed, posed.Key)!.Keys.Single(k => k.Frame == f).Bones[B1] is var stored &&
              MathF.Abs(Quaternion.Dot(Quaternion.Normalize(stored.Rotation), Quaternion.Identity)) >= 1 - 1e-6f,
            "posing motion keys: keying the retimed motion as shown stores no change");
    }

    /// <summary>The draw thread's bake (<see cref="LayerBake"/>) while a search for its motion keys runs: kept, not baked every frame, until keys are found.</summary>
    private static void DrawnBake(Action<bool, string> check)
    {
        // Each clip its own, by where its still root stands: no other case has found its keys, and all have the same ones.
        static MotionClip Own(float x) => Clip(61, 60, (i, frame) => [T(new Vector3(x, 0, 0)), .. Swing(i, frame).Skip(1)]);
        static bool Alike(MotionClip a, MotionClip b) => a.Values.SequenceEqual(b.Values);
        static bool Unfound(MotionClip clip) => MotionKeyMarkers.TryCached(clip, 60, MarkerDetail.Normal) == null;
        var p = Room(MotionKeyMarkers.Find(Own(1), 60, MarkerDetail.Normal)).Pose;
        var retime = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)], keys: [Value(p + 10, B2, T(Vector3.Zero, Q(Vector3.UnitZ, 20)))]);
        MotionLayer ValuesOnly(MotionLayer layer) => layer with { Timing = null };

        var clip = Own(2);
        var bake = new LayerBake();
        var unfound = Unfound(clip);
        var first = bake.Get(clip, [retime], null, false, false, out var firstComplete);
        var second = bake.Get(clip, [retime], null, false, false, out var secondComplete);
        check(unfound && !firstComplete && !secondComplete && ReferenceEquals(first, second) && Alike(first, Baked(clip, ValuesOnly(retime))),
            "drawn bake: one without its motion keys is kept, not baked every frame, and says so");
        // Found on a copy, as Live's bake finds them.
        MotionKeyMarkers.FindCached(clip.Clone(), 60, MarkerDetail.Normal);
        var third = bake.Get(clip, [retime], null, false, false, out var thirdComplete);
        check(thirdComplete && !Alike(first, third) && Alike(third, Baked(clip, retime)) &&
              ReferenceEquals(third, bake.Get(clip, [retime], null, false, false, out var stillComplete)) && stillComplete,
            "drawn bake: once its keys are found it is baked with them, and kept");

        var oneOff = Own(3);
        var asked = new LayerBake();
        unfound = Unfound(oneOff);
        var without = asked.Get(oneOff, [retime], null, false, false, out var withoutComplete);
        var searched = asked.Get(oneOff, [retime], null, false, false, out var searchedComplete, search: true);
        check(unfound && !withoutComplete && searchedComplete && !Unfound(oneOff) && !Alike(without, searched) && Alike(searched, Baked(oneOff, retime)) &&
              ReferenceEquals(searched, asked.Get(oneOff, [retime], null, false, false, out var afterComplete)) && afterComplete,
            "drawn bake: a one-off ask never takes one without its motion keys: it searches");

        // Found and pushed out again before the next frame: that frame waits on, until the timeline's search puts its set back.
        var pushed = Own(4);
        var waiting = new LayerBake();
        unfound = Unfound(pushed);
        waiting.Get(pushed, [retime], null, false, false, out var beforeComplete);
        var set = MotionKeyMarkers.FindCached(pushed, 60, MarkerDetail.Normal);
        foreach (var x in new[] { 5, 6, 7, 8 })
            MotionKeyMarkers.FindCached(Own(x), 60, MarkerDetail.Normal);
        var out1 = waiting.Get(pushed, [retime], null, false, false, out var outComplete);
        var out2 = waiting.Get(pushed, [retime], null, false, false, out _);
        MotionKeyMarkers.Keep(pushed, 60, MarkerDetail.Normal, set);
        var back = waiting.Get(pushed, [retime], null, false, false, out var backComplete);
        check(unfound && !beforeComplete && !outComplete && ReferenceEquals(out1, out2) && backComplete && Alike(back, Baked(pushed, retime)),
            "drawn bake: keys found but pushed out of the cache are taken once they are put back");

        // Through a drag the last bake that had its keys stands, also after one that waits for other keys.
        var finer = retime with { Timing = retime.Timing! with { Detail = MarkerDetail.More } };
        var finerBake = bake.Get(clip, [finer], null, false, false, out var finerComplete);
        var dragged = bake.Get(clip, [finer with { Amount = .5f }], null, false, true, out var draggedComplete);
        check(!finerComplete && draggedComplete && ReferenceEquals(dragged, third) && ReferenceEquals(finerBake, bake.Get(clip, [finer], null, false, false, out _)),
            "drawn bake: through a drag the last one with its keys stands, not one that waits for them");
        // With none to stand, a drag shows the layers as they are now, baked once per change.
        var dragging = new LayerBake();
        dragging.Get(clip, [finer], null, false, false, out _);
        var half = finer with { Amount = .5f };
        var halfBake = dragging.Get(clip, [half], null, false, true, out var halfComplete);
        check(!halfComplete && Alike(halfBake, Baked(clip, ValuesOnly(half))) && ReferenceEquals(halfBake, dragging.Get(clip, [half], null, false, true, out _)),
            "drawn bake: a drag with only waiting bakes shows the layers as they are now");
    }

    /// <summary>On a clip whose hips' move goes onto n_hara, a retime keeps the hips' own position.</summary>
    private static void Hara(Action<bool, string> check)
    {
        var rig = new SkeletonDescription("hara-rig", "hara-rig-fingerprint",
            [new(PinChains.Body, -1, 0, T(Vector3.Zero)), new(PinChains.Hips, 0, 0, T(Vector3.UnitY))], [], [], []);
        // n_hara swings as b1 does in Swing; the hips move and turn steadily.
        var poses = Enumerable.Range(0, 61).Select(i => new[]
        {
            T(Vector3.Zero, Q(Vector3.UnitZ, 30 * MathF.Sin(2 * MathF.PI * i / 60))),
            T(new Vector3(0, 1, .003f * i), Q(Vector3.UnitX, 90 * i / 60f)),
        }).ToArray();
        var made = MotionClip.FromPoses(rig, 60f / TimelineDocument.Fps, poses);
        var clip = new MotionClip(rig, made.Duration, made.Samples) { HipsOnHara = true };
        clip.CopyFrom(made);
        check(Baked(clip, KeysLayer(keys: [Value(20, PinChains.Hips, T(Vector3.Zero))])).Values.SequenceEqual(clip.Values), "hips on n_hara: unedited, the clip as it was");
        var (_, p, _) = Room(MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal));
        var layer = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)]);
        MotionClip? retimed = null;
        try { retimed = Baked(clip, layer); }
        catch (Exception) { }
        check(retimed != null && Enumerable.Range(0, 61).All(i => retimed.Get(i, 1).Position == clip.Get(i, 1).Position) &&
              !Near(retimed.Get(p + 10, 0), clip.Get(p + 10, 0)), "hips on n_hara: a retime keeps the hips' position, n_hara carries the move");
        var hipsNow = retimed == null ? default : MotionEvaluator.ModelSpace(rig, [retimed.Get(p + 10, 0), retimed.Get(p + 10, 1)])[1];
        var hipsThen = MotionEvaluator.ModelSpace(rig, [clip.Get(p, 0), clip.Get(p, 1)])[1];
        check(retimed != null && Vector3.Distance(hipsNow.Position, hipsThen.Position) <= 1e-5f &&
              MathF.Abs(Quaternion.Dot(Quaternion.Normalize(hipsNow.Rotation), Quaternion.Normalize(hipsThen.Rotation))) >= 1 - 1e-5f,
            "hips on n_hara: at the retimed frame the hips stand in the character where the key pose had them");
        check(retimed != null && Enumerable.Range(0, 61).All(i =>
                MotionEvaluator.ApplyAt(rig, clip.Pose(clip.Frame(i)), [layer], clip.Frame(i), 0, 60, hipsOnHara: true, source: clip) is var pose &&
                Near(pose[0], retimed.Get(i, 0), 1e-5f) && Near(pose[1], retimed.Get(i, 1), 1e-5f)),
            "hips on n_hara: one pose with the clip, the same as the bake");
    }

    /// <summary>
    /// The game mutes a played clip's n_root track, and the bake folds a root edit onto its children so it shows: a retime is no root
    /// edit, so n_root keeps the clip's timing and nothing folds; a value key on n_root still folds.
    /// </summary>
    private static void Root(Action<bool, string> check)
    {
        // As Swing, with n_root sliding and turning on its own beat.
        static BoneTransform[] RootSwing(int sample, float frame) =>
        [
            T(new Vector3(.2f * MathF.Sin(2 * MathF.PI * frame / 60), 0, 0), Q(Vector3.UnitY, 20 * MathF.Sin(2 * MathF.PI * frame / 60 + .7f))),
            .. Swing(sample, frame)[1..],
        ];
        var made = Clip(61, 60, RootSwing);
        var clip = new MotionClip(made.Skeleton, made.Duration, made.Samples) { SourceTracks = [0, 1, 2] };
        clip.CopyFrom(made);
        var markers = MotionKeyMarkers.Find(clip, 60, MarkerDetail.Normal);
        var (_, p, _) = Room(markers);
        var retime = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)]);
        var plan = MotionKeyPlans.Resolve(markers, retime.Timing!, []);
        var retimed = Baked(clip, retime);
        check(plan.Retimes("n_root") && Enumerable.Range(0, 61).All(i => retimed.Get(i, 0) == clip.Get(i, 0)) &&
              Near(retimed.Get(p + 10, R1), clip.Get(p, R1)) && !Near(retimed.Get(p + 10, R1), clip.Get(p + 10, R1)),
            "root: a key pose retime leaves n_root on the clip's timing and retimes the other bones");
        check(Enumerable.Range(0, 61).All(i => MotionEvaluator.ApplyAt(clip.Skeleton, clip.Pose(clip.Frame(i)), [retime], clip.Frame(i), 0, 60, source: clip) is var pose &&
                  Near(pose[0], clip.Get(i, 0), 1e-6f) && Near(pose[R1], retimed.Get(i, R1), 1e-5f)),
            "root: one pose with the clip keeps n_root as the bake does");
        var folded = retimed.Clone();
        MotionEvaluator.FoldRoot(clip, folded);
        check(folded.Values.SequenceEqual(retimed.Values), "root: the root fold finds no root edit in a retime, so the children get no offset");

        var lift = KeysLayer(moves: [new MotionKeyMove(null, p, p + 10, MotionKeyChange.Moved)], keys: [Value(p + 10, "n_root", T(new Vector3(0, .5f, 0)))]);
        var lifted = Baked(clip, lift);
        var liftFolded = lifted.Clone();
        MotionEvaluator.FoldRoot(clip, liftFolded);
        var before = MotionEvaluator.ModelSpace(clip.Skeleton, [lifted.Get(p + 10, 0), lifted.Get(p + 10, 1), lifted.Get(p + 10, 2)]);
        var after = MotionEvaluator.ModelSpace(clip.Skeleton, [liftFolded.Get(p + 10, 0), liftFolded.Get(p + 10, 1), liftFolded.Get(p + 10, 2)]);
        check(!Near(lifted.Get(p + 10, 0), clip.Get(p + 10, 0)) && liftFolded.Get(p + 10, 0) == clip.Get(p + 10, 0) &&
              !Near(liftFolded.Get(p + 10, R1), lifted.Get(p + 10, R1)) && Vector3.Distance(before[R1].Position, after[R1].Position) <= 1e-5f,
            "root: a value key on n_root still folds onto its children");
    }

    /// <summary>An inner key pose with more than ten frames to the next one, and the key poses either side.</summary>
    private static (int Prev, int Pose, int Next) Room(MotionMarkerSet markers)
    {
        var frames = markers.Poses.Select(pose => pose.Frame).ToArray();
        var at = Enumerable.Range(1, frames.Length - 2).First(i => frames[i + 1] - frames[i] > 11);
        return (frames[at - 1], frames[at], frames[at + 1]);
    }

    private static MotionLayer KeysLayer(MotionInterpolation ease = MotionInterpolation.Smooth, MarkerDetail detail = MarkerDetail.Normal,
        ImmutableArray<MotionKeyMove> moves = default, ImmutableArray<MotionKey> keys = default, float amount = 1) =>
        new("m1", MotionLayerKind.Offset, "Motion keys", 0, 60, 0, 0, amount, PoseComponents.All, ease, Keys: keys.IsDefault ? [] : [.. keys.OrderBy(key => key.Frame)], Timing: new MotionKeyTiming(detail, moves));

    private static MotionKey Value(int frame, string bone, BoneTransform value) => new(frame, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, value));

    private static MotionClip Baked(MotionClip clip, params MotionLayer[] layers)
    {
        var copy = clip.Clone();
        MotionEvaluator.Apply(copy, layers);
        return copy;
    }

    /// <summary>Every bone the same at sample <paramref name="i"/>, to the bit.</summary>
    private static bool Same(MotionClip a, MotionClip b, int i) => Enumerable.Range(0, a.Bones).All(bone => a.Get(i, bone) == b.Get(i, bone));

    /// <summary>Within <paramref name="tolerance"/> in position and scale, and in one minus the rotations' dot (1e-4 by default).</summary>
    private static bool Near(MotionTransform a, MotionTransform b, float tolerance = 1e-4f) =>
        Vector3.Distance(a.Position, b.Position) <= Math.Min(tolerance, 1e-5f) && Vector3.Distance(a.Scale, b.Scale) <= Math.Min(tolerance, 1e-5f) &&
        MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a.Rotation), Quaternion.Normalize(b.Rotation))) >= 1 - tolerance;

    private static void Resolve(Action<bool, string> check)
    {
        var markers = Markers(80);
        var plain = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(), []);
        check(Frames(plain, B1).SequenceEqual([0, 20, 50, 80, 100]) && plain.Of(B1).Where(k => k.Pose).Select(k => k.Frame).SequenceEqual([0, 50, 100]),
            "resolve: a bone's keys are its markers, flagged at the key poses");
        check(Frames(plain, B2).SequenceEqual([0, 50, 100]), "resolve: a marker within two frames of a key pose merges into it");
        check(!plain.Retimes(B1) && !plain.Retimes(B2) && plain.SourceAt(B1, 37) == 37 && plain.PoseSourceAt(37) == 37 && plain.PoseFrameOf(37) == 37,
            "resolve: unedited keys retime nothing");
        check(plain.Of("unknown").IsEmpty && plain.Smoothed("unknown").IsEmpty && !plain.Retimes("unknown") && plain.SourceAt("unknown", 12.5f) == 12.5f,
            "resolve: an unknown bone has no keys and plays as it was");
        check(plain.Length == 100 && !plain.Loops && plain.Bones.Count == 2 && plain.PoseAt(50) is { Source: 50, Frame: 50 } && plain.PoseAt(20) == null &&
              plain.KeyAt(B1, 20) is { Source: 20, Pose: false } && plain.KeyAt(B2, 49) == null, "resolve: the plan's length, bones and lookups");

        var posed = Plan(markers, new MotionKeyMove(null, 50, 70, MotionKeyChange.Moved));
        check(posed.Poses.Select(p => p.Frame).SequenceEqual([0, 70, 100]), "pose move: the key pose's frame");
        check(posed.KeyAt(B1, 28) is { Source: 20 } && posed.KeyAt(B1, 88) is { Source: 80 } && posed.KeyAt(B1, 70) is { Source: 50, Pose: true },
            "pose move: the bone keys around it move with the time map");
        check(posed.SourceAt(B1, 70) == 50 && posed.PoseSourceAt(70) == 50 && posed.PoseFrameOf(50) == 70 && posed.Retimes(B1) && posed.Retimes(B2),
            "pose move: every bone retimes");

        var boned = Plan(markers, new MotionKeyMove(B1, 80, 95, MotionKeyChange.Moved));
        check(Frames(boned, B1).SequenceEqual([0, 20, 50, 95, 100]) && boned.KeyAt(B1, 95) is { Source: 80 } && boned.Retimes(B1) && !boned.Retimes(B2) &&
              Frames(boned, B2).SequenceEqual([0, 50, 100]), "bone move: only that bone retimes");

        var past = Plan(markers, new MotionKeyMove(null, 50, 120, MotionKeyChange.Moved));
        check(past.Poses.Select(p => p.Frame).SequenceEqual([0, 99, 100]), "pose move: stops one frame short of its neighbour");
        var end = Plan(markers, new MotionKeyMove(null, 100, 90, MotionKeyChange.Moved));
        check(end.Poses.Select(p => (p.Source, p.Frame)).SequenceEqual([(0f, 0), (50f, 50), (100f, 100)]) && !end.Retimes(B1), "pose move: an end can't be moved");

        var deleted = Plan(markers, new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted));
        check(deleted.Poses.Select(p => p.Frame).SequenceEqual([0, 100]) && Frames(deleted, B1).SequenceEqual([0, 20, 80, 100]),
            "pose delete: removes the key pose and every bone's key there");
        check(deleted.Smoothed(B1).SequenceEqual([(20f, 80f)]) && deleted.Smoothed(B2).SequenceEqual([(0f, 100f)]) && deleted.Retimes(B2),
            "pose delete: each bone smooths between its own neighbouring keys");

        var added = Plan(markers, new MotionKeyMove(B2, 25.5f, 26, MotionKeyChange.Added));
        check(added.Of(B2).Contains(new PlannedKey(25.5f, 26, false)) && added.Retimes(B2) && !added.Retimes(B1), "added bone key: kept at its source and frame");

        var refound = Plan(Markers(81), new MotionKeyMove(B1, 80, 95, MotionKeyChange.Moved));
        check(refound.KeyAt(B1, 95) is { Source: 80 } && refound.Of(B1).All(k => k.Source != 81 && k.Frame != 81),
            "matching: a move finds its key within two frames");
        // A cut can leave a changed key a frame from an end, or two of them within the reach of one another.
        var early = Plan(markers, new MotionKeyMove(null, 1, 4, MotionKeyChange.Moved), new MotionKeyMove(null, 98.5f, 96, MotionKeyChange.Pinned));
        check(early.Poses.Select(p => (p.Source, p.Frame)).SequenceEqual([(0f, 0), (1f, 4), (50f, 50), (98.5f, 96), (100f, 100)]),
            "matching: a key pose moved next to an end keeps its move");
        var earlyKey = Plan(markers, new MotionKeyMove(B1, 2, 6, MotionKeyChange.Moved));
        check(earlyKey.KeyAt(B1, 6) is { Source: 2 } && Frames(earlyKey, B1).SequenceEqual([0, 6, 20, 50, 80, 100]), "matching: a bone's key moved next to an end keeps its move");
        var close = Plan(markers, new MotionKeyMove(null, 5, 3, MotionKeyChange.Moved), new MotionKeyMove(null, 7, 10, MotionKeyChange.Moved));
        check(close.Poses.Select(p => (p.Source, p.Frame)).SequenceEqual([(0f, 0), (5f, 3), (7f, 10), (50f, 50), (100f, 100)]),
            "matching: two moved key poses within two frames of each other both keep their moves");
        var closeKeys = Plan(markers, new MotionKeyMove(B1, 30, 28, MotionKeyChange.Moved), new MotionKeyMove(B1, 32, 40, MotionKeyChange.Moved), new MotionKeyMove(B1, 33.5f, 0, MotionKeyChange.Deleted));
        check(closeKeys.KeyAt(B1, 28) is { Source: 30 } && closeKeys.KeyAt(B1, 40) is { Source: 32 }, "matching: two moved keys within two frames of each other both keep their moves, a delete next to them too");
        var denser = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 15, 20, 30, 50, 60, 80, 100] }, markers.Poses, 100, false, MarkerDetail.More);
        var kept = MotionKeyPlans.Resolve(denser, new MotionKeyTiming(MarkerDetail.More, [new MotionKeyMove(B1, 20, 40, MotionKeyChange.Moved),
            new MotionKeyMove(B1, 80, 55, MotionKeyChange.Moved)]), []);
        check(Frames(kept, B1).SequenceEqual([0, 15, 40, 50, 55, 100]) && kept.KeyAt(B1, 40) is { Source: 20 } && kept.KeyAt(B1, 55) is { Source: 80 },
            "matching: a moved key stays where the user put it, new markers it passed merge into it");

        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));
        var valued = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(), [new MotionKey(30, ImmutableDictionary<string, BoneTransform>.Empty.Add(B2, turn))]);
        check(valued.KeyAt(B2, 30) is { Source: 30, Pose: false } && !valued.Retimes(B2), "value: an edited value away from the keys adds a key there");
        var still = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(), [new MotionKey(30, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_still", turn))]);
        check(still.Bones.Contains("j_still") && Frames(still, "j_still").SequenceEqual([0, 30, 50, 100]), "value: a still bone with an edit gets keys");
        var zero = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(), [new MotionKey(30, ImmutableDictionary<string, BoneTransform>.Empty.Add(B2, T(Vector3.Zero)))]);
        check(zero.KeyAt(B2, 30) == null, "value: an unchanged value adds no key");

        var timing = new MotionKeyTiming(MarkerDetail.Normal, [new MotionKeyMove(null, 50, 70, MotionKeyChange.Moved), new MotionKeyMove(B1, 20, 10, MotionKeyChange.Moved),
            new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted), new MotionKeyMove(B2, 25.5f, 26, MotionKeyChange.Added)]);
        var (a, b) = (MotionKeyPlans.Resolve(markers, timing, []), MotionKeyPlans.Resolve(Markers(80), timing with { }, []));
        check(a.Poses.SequenceEqual(b.Poses) && a.Bones.SequenceEqual(b.Bones) && a.Bones.All(bone => a.Of(bone).SequenceEqual(b.Of(bone)) && a.Smoothed(bone).SequenceEqual(b.Smoothed(bone))),
            "resolve: the same inputs give the same plan");

        var cachedLayer = KeysLayer(moves: timing.Moves) with { Timing = timing };
        var first = MotionKeyPlans.For(markers, cachedLayer);
        check(ReferenceEquals(MotionKeyPlans.For(markers, cachedLayer with { Amount = 0 }), first) && ReferenceEquals(MotionKeyPlans.For(markers, cachedLayer), first),
            "plan cache: a copy with other strength reuses the plan");
        check(!ReferenceEquals(MotionKeyPlans.For(markers, cachedLayer with { Timing = timing with { } }), first),
            "plan cache: other timing works the plan out again");
    }

    private static void Identity(Action<bool, string> check)
    {
        check(MotionKeyPlans.IsIdentity(T(Vector3.Zero)) && MotionKeyPlans.IsIdentity(new BoneTransform(new Vector3(5e-8f, 0, 0), new Quaternion(0, 0, 5e-7f, 1), new Vector3(1 + 5e-7f, 1, 1))),
            "identity: no change, within rounding");
        check(!MotionKeyPlans.IsIdentity(T(new Vector3(2e-7f, 0, 0))) && !MotionKeyPlans.IsIdentity(T(Vector3.Zero, Q(Vector3.UnitX, .01f))) &&
              !MotionKeyPlans.IsIdentity(new BoneTransform(Vector3.Zero, Quaternion.Identity, new Vector3(1, 1.00001f, 1))), "identity: a move, a turn or a scale is a change");
    }

    private static void Edits(Action<bool, string> check)
    {
        var markers = Markers(80);
        var squeezed = Plan(markers, new MotionKeyMove(B1, 20, 22, MotionKeyChange.Moved), new MotionKeyMove(B1, 30, 30, MotionKeyChange.Added),
            new MotionKeyMove(null, 50, 10, MotionKeyChange.Moved));
        check(squeezed.PoseAt(10) is { Source: 50 } && squeezed.KeyAt(B1, 8) is { Source: 20 } && squeezed.KeyAt(B1, 9) is { Source: 30 } &&
              Frames(squeezed, B1).SequenceEqual([0, 8, 9, 10, 64, 100]), "squeeze: each user key keeps a frame before the key pose");

        var movedThenDeleted = Plan(markers, new MotionKeyMove(B1, 50, 60, MotionKeyChange.Moved), new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted));
        check(movedThenDeleted.Of(B1).Contains(new PlannedKey(50, 60, false)) && movedThenDeleted.Smoothed(B1).IsEmpty &&
              movedThenDeleted.Smoothed(B2).SequenceEqual([(0f, 100f)]), "bone move, then pose delete: the bone's own key stands in for the delete");
        var readded = Plan(markers, new MotionKeyMove(B1, 80, 0, MotionKeyChange.Deleted), new MotionKeyMove(B1, 80, 80, MotionKeyChange.Added));
        check(readded.Of(B1).Contains(new PlannedKey(80, 80, false)) && readded.Smoothed(B1).IsEmpty && !readded.Retimes(B1),
            "delete, then add again: nothing is smoothed");

        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));
        MotionKey Value(int frame, string bone) => new(frame, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, turn));
        var near = MotionKeyPlans.Resolve(Set([0, 20, 50, 80, 100], [0, 31, 49, 100]), new MotionKeyTiming(), [Value(30, B2)]);
        check(Frames(near, B2).SequenceEqual([0, 30, 50, 100]) && near.KeyAt(B2, 30) is { Source: 30 }, "merge: a marker next to an edited value's key merges into it");
        var valued = MotionKeyPlans.Resolve(Set([0, 20, 21, 50, 80, 100], [0, 49, 100]), new MotionKeyTiming(), [Value(20, B1)]);
        check(Frames(valued, B1).SequenceEqual([0, 20, 50, 80, 100]) && valued.KeyAt(B1, 20) is { Source: 20 }, "merge: a marker next to a found key with a value merges into it");
        var matched = Plan(Set([0, 20, 50, 80, 82, 100], [0, 49, 100]), new MotionKeyMove(B1, 80, 95, MotionKeyChange.Moved));
        check(Frames(matched, B1).SequenceEqual([0, 20, 50, 95, 100]), "merge: a marker next to a moved key merges into it");

        var boneDelete = Plan(markers, new MotionKeyMove(B1, 20, 0, MotionKeyChange.Deleted));
        check(Frames(boneDelete, B1).SequenceEqual([0, 50, 80, 100]) && boneDelete.Smoothed(B1).SequenceEqual([(0f, 50f)]) && boneDelete.Smoothed(B2).IsEmpty,
            "bone delete: smooths between that bone's neighbouring keys only");
        var poseAdded = Plan(markers, new MotionKeyMove(null, 51, 51, MotionKeyChange.Added));
        check(poseAdded.Poses.SequenceEqual([new PlannedPose(0, 0), new PlannedPose(51, 51), new PlannedPose(100, 100)]) && Frames(poseAdded, B1).SequenceEqual([0, 20, 51, 80, 100]),
            "pose add: replaces the found key pose within two frames");
        var crowded = Plan(Set([0, 20, 24, 50, 100], [0, 49, 100]), new MotionKeyMove(null, 50, 5, MotionKeyChange.Moved));
        check(Frames(crowded, B1).SequenceEqual([0, 2, 5, 100]) && crowded.KeyAt(B1, 2) is { Source: 24 } && crowded.Smoothed(B1).IsEmpty,
            "squeeze: two found keys on one frame keep the later one");
        var full = Plan(markers, new MotionKeyMove(B1, 10, 10, MotionKeyChange.Added), new MotionKeyMove(null, 50, 1, MotionKeyChange.Moved));
        check(Frames(full, B1).SequenceEqual([0, 1, 60, 100]), "squeeze: keys with no frame left go");
        var onPose = Plan(markers, new MotionKeyMove(B1, 50, 60, MotionKeyChange.Moved));
        check(onPose.KeyAt(B1, 60) == new PlannedKey(50, 60, false) && onPose.KeyAt(B1, 50) == null && onPose.PoseAt(50) is { Source: 50 } &&
              onPose.KeyAt(B2, 50) is { Pose: true } && Frames(onPose, B1).SequenceEqual([0, 20, 60, 80, 100]), "bone move of a pose key: only that bone's key leaves the pose");
        var both = Plan(markers, new MotionKeyMove(B1, 20, 0, MotionKeyChange.Deleted), new MotionKeyMove(B1, 80, 0, MotionKeyChange.Deleted));
        var same = Plan(markers, new MotionKeyMove(B1, 20, 0, MotionKeyChange.Deleted), new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted));
        check(both.Smoothed(B1).SequenceEqual([(0f, 50f), (50f, 100f)]) && same.Smoothed(B1).SequenceEqual([(0f, 80f)]),
            "smoothed: repeated spans merge, spans meeting at a kept key stay apart");
        var poseReadded = Plan(markers, new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted), new MotionKeyMove(null, 50, 50, MotionKeyChange.Added));
        var poseRemoved = Plan(markers, new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted), new MotionKeyMove(null, 50, 60, MotionKeyChange.Moved));
        check(poseReadded.Poses.Select(p => p.Frame).SequenceEqual([0, 50, 100]) && poseReadded.Smoothed(B1).IsEmpty && poseReadded.Smoothed(B2).IsEmpty &&
              poseRemoved.PoseAt(60) is { Source: 50 } && poseRemoved.Smoothed(B1).IsEmpty && poseRemoved.Smoothed(B2).IsEmpty,
            "pose delete, then add or move again: nothing is smoothed");
        var revalued = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(MarkerDetail.Normal, [new MotionKeyMove(B1, 20, 0, MotionKeyChange.Deleted)]), [Value(20, B1)]);
        check(revalued.KeyAt(B1, 20) is { Source: 20 } && revalued.Smoothed(B1).IsEmpty, "delete, then an edited value there: nothing is smoothed");
        var addedInside = Plan(markers, new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted), new MotionKeyMove(B2, 30, 30, MotionKeyChange.Added),
            new MotionKeyMove(B1, 35, 37, MotionKeyChange.Moved));
        check(addedInside.KeyAt(B2, 30) is { Source: 30 } && addedInside.KeyAt(B1, 37) is { Source: 35 } &&
              addedInside.Smoothed(B2).SequenceEqual([(0f, 100f)]) && addedInside.Smoothed(B1).SequenceEqual([(20f, 80f)]),
            "pose delete, then keys added inside the spans (or moved with no key to match): the spans run on past them");
        var poseInside = Plan(markers, new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted), new MotionKeyMove(null, 35, 35, MotionKeyChange.Added));
        check(poseInside.PoseAt(35) is { Source: 35 } && poseInside.KeyAt(B2, 35) is { Pose: true } &&
              poseInside.Smoothed(B1).SequenceEqual([(20f, 80f)]) && poseInside.Smoothed(B2).SequenceEqual([(0f, 100f)]),
            "pose delete, then a key pose added inside: the spans run on past it");
        // A key added a frame off a found key that ends a span takes its place there: the span ends at the new key, no further.
        var deletedPose = new MotionKeyMove(null, 50, 0, MotionKeyChange.Deleted);
        var nextToEnd = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(MarkerDetail.Normal, [deletedPose]), [Value(21, B1)]);
        var addedNextToEnd = Plan(markers, deletedPose, new MotionKeyMove(B1, 21, 21, MotionKeyChange.Added));
        var poseNextToEnd = Plan(markers, deletedPose, new MotionKeyMove(null, 21, 21, MotionKeyChange.Added));
        check(nextToEnd.Smoothed(B1).SequenceEqual([(21f, 80f)]) && nextToEnd.Smoothed(B2).SequenceEqual([(0f, 100f)]) &&
              addedNextToEnd.Smoothed(B1).SequenceEqual([(21f, 80f)]) && addedNextToEnd.Smoothed(B2).SequenceEqual([(0f, 100f)]) &&
              poseNextToEnd.Smoothed(B1).SequenceEqual([(21f, 80f)]) && poseNextToEnd.Smoothed(B2).SequenceEqual([(0f, 100f)]),
            "pose delete, then a value, a key or a key pose a frame past a span's end key: the end moves that frame, the span doesn't grow");
        // A key that cancels a found key's delete ends spans where that key did, a frame off.
        var deletedKey = new MotionKeyMove(B1, 20, 0, MotionKeyChange.Deleted);
        var cancelling = Plan(markers, deletedPose, deletedKey, new MotionKeyMove(B1, 21, 21, MotionKeyChange.Added));
        var cancellingValue = MotionKeyPlans.Resolve(markers, new MotionKeyTiming(MarkerDetail.Normal, [deletedPose, deletedKey]), [Value(21, B1)]);
        var thirty = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 20, 50, 80, 100], [B2] = [0, 49, 100] },
            [new KeyPose(0, 2), new KeyPose(30, 2), new KeyPose(50, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);
        var cancellingPose = Plan(thirty, new MotionKeyMove(null, 30, 0, MotionKeyChange.Deleted), deletedPose, new MotionKeyMove(null, 31, 31, MotionKeyChange.Added));
        check(Plan(markers, deletedPose, deletedKey).Smoothed(B1).SequenceEqual([(0f, 80f)]) && cancelling.Smoothed(B1).SequenceEqual([(21f, 80f)]) &&
              cancellingValue.Smoothed(B1).SequenceEqual([(21f, 80f)]) &&
              cancellingPose.Smoothed(B1).SequenceEqual([(31f, 80f)]) && cancellingPose.Smoothed(B2).SequenceEqual([(31f, 100f)]),
            "a key, a value or a key pose that cancels a found key's delete ends spans where that key did");
        // A key pose added where a deleted key pose already hides a marker doesn't take that marker's place.
        var nearDeleted = Plan(markers, deletedPose, new MotionKeyMove(null, 47, 47, MotionKeyChange.Added));
        check(nearDeleted.PoseAt(47) != null && nearDeleted.Smoothed(B2).SequenceEqual([(0f, 100f)]) && nearDeleted.Smoothed(B1).SequenceEqual([(20f, 80f)]),
            "a key pose added by a deleted one's hidden marker ends no span");
        var unset = MotionKeyPlans.Resolve(markers, new MotionKeyTiming() with { Moves = default }, default);
        check(Frames(unset, B1).SequenceEqual([0, 20, 50, 80, 100]), "resolve: unset moves and values read as none");
    }

    /// <summary>The Motion keys layer's own edits (<see cref="MotionKeyEdits"/>) on a 100 frame clip with the <see cref="Markers"/> keys.</summary>
    private static void KeyEdits(Action<bool, string> check)
    {
        var markers = Markers(80);
        var doc = MotionEdits.AddMotionKeys(Empty(100), out var key, out _);
        MotionLayer Layer(TimelineDocument d) => MotionEdits.Find(d, key)!;
        MotionKeyPlan PlanOf(TimelineDocument d) => MotionKeyPlans.Resolve(markers, Layer(d).Timing!, Layer(d).Keys);
        ImmutableArray<MotionKeyMove> Moves(TimelineDocument d) => Layer(d).Timing!.Moves;
        BoneTransform? At(TimelineDocument d, int frame, string bone) =>
            MotionEdits.KeyIndex(Layer(d), frame) is var i and >= 0 && Layer(d).Keys[i].Bones.TryGetValue(bone, out var v) ? v : null;
        bool Unchanged(TimelineDocument d, int frame, string bone) => At(d, frame, bone) is { } v && MotionKeyPlans.IsIdentity(v);
        static MotionKeyMove Move(string? bone, float source, int frame, MotionKeyChange change = MotionKeyChange.Moved) => new(bone, source, frame, change);
        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));

        // Retime: a bone key, then the key pose before it, which stretches the span the moved key is in.
        var valued = MotionEdits.SetKey(doc, key, 50, B1, turn);
        var at85 = MotionKeyEdits.Retime(valued, key, PlanOf(valued), [new KeyPick(80, B1)], f => f + 5, out var landed85, out var error85);
        check(Moves(at85).SequenceEqual([Move(B1, 80, 85)]) && landed85.SequenceEqual([new KeyPick(85, B1)]) && error85 == null && PlanOf(at85).KeyAt(B1, 85) is { Source: 80 },
            "key edits: a bone key's drag writes its move");
        var dragged = MotionKeyEdits.Retime(at85, key, PlanOf(at85), [new KeyPick(50)], f => f + 20, out var landed70, out var error70);
        var draggedPlan = PlanOf(dragged);
        check(Moves(dragged).Where(m => m.Bone == null).SequenceEqual([Move(null, 50, 70)]) && landed70.SequenceEqual([new KeyPick(70)]) && error70 == null &&
              draggedPlan.PoseAt(70) is { Source: 50 }, "key edits: a key pose's drag writes one move");
        check(At(dragged, 70, B1) == turn && At(dragged, 50, B1) == null && draggedPlan.KeyAt(B1, 70) is { Pose: true }, "key edits: a key pose's values go with it");
        check(Moves(dragged).SequenceEqual([Move(B1, 80, 91), Move(null, 50, 70)]) && draggedPlan.KeyAt(B1, 91) is { Source: 80 },
            "key edits: a moved bone key in a stretched span follows the stretch");
        var movedValue = MotionKeyEdits.Retime(MotionEdits.SetKey(valued, key, 80, B1, turn), key, PlanOf(MotionEdits.SetKey(valued, key, 80, B1, turn)),
            [new KeyPick(80, B1)], f => f + 5, out _, out _);
        var movedValueDragged = MotionKeyEdits.Retime(movedValue, key, PlanOf(movedValue), [new KeyPick(50)], f => f + 20, out _, out _);
        check(At(movedValue, 85, B1) == turn && At(movedValueDragged, 91, B1) == turn && PlanOf(movedValueDragged).KeyAt(B1, 91) is { Source: 80 },
            "key edits: a moved bone key's value goes with it through the stretch");
        // Two added B1 keys at 60 and 62 squeezed by the key pose's drag 50 -> 90: both stretch to 92 and merge into the later.
        var tilt = T(Vector3.Zero, Q(Vector3.UnitX, 15));
        var pair = MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 60, B1, turn), key, 62, B1, tilt);
        pair = pair with { Motion = pair.Motion.SetItem(MotionEdits.IndexOf(pair, key), Layer(pair) with
            { Timing = Layer(pair).Timing! with { Moves = [Move(B1, 60, 60, MotionKeyChange.Added), Move(B1, 62, 62, MotionKeyChange.Added)] } }) };
        var squeezed = MotionKeyEdits.Retime(pair, key, PlanOf(pair), [new KeyPick(50)], f => f + 40, out _, out _);
        check(Moves(squeezed).SequenceEqual([Move(B1, 62, 92, MotionKeyChange.Added), Move(null, 50, 90)]) && At(squeezed, 92, B1) == tilt &&
              Layer(squeezed).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)) && PlanOf(squeezed).KeyAt(B1, 92) is { Source: 62 } &&
              PlanOf(squeezed).Of(B1).All(k => k.Source != 60), "key edits: two of a bone's keys stretched onto one frame merge into the later source's");
        // The same with the earlier one B1's found key 56 moved to 60: it is deleted at its source, not found again elsewhere.
        var markers56 = Markers(56);
        var movedPair = MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 60, B1, turn), key, 62, B1, tilt);
        movedPair = movedPair with { Motion = movedPair.Motion.SetItem(MotionEdits.IndexOf(movedPair, key), Layer(movedPair) with
            { Timing = Layer(movedPair).Timing! with { Moves = [Move(B1, 56, 60), Move(B1, 62, 62, MotionKeyChange.Added)] } }) };
        var movedPlan = MotionKeyPlans.Resolve(markers56, Layer(movedPair).Timing!, Layer(movedPair).Keys);
        var movedSqueezed = MotionKeyEdits.Retime(movedPair, key, movedPlan, [new KeyPick(50)], f => f + 40, out _, out _);
        var movedSqueezedPlan = MotionKeyPlans.Resolve(markers56, Layer(movedSqueezed).Timing!, Layer(movedSqueezed).Keys);
        check(movedPlan.KeyAt(B1, 60) is { Source: 56 } &&
              Moves(movedSqueezed).SequenceEqual([Move(B1, 56, 0, MotionKeyChange.Deleted), Move(B1, 62, 92, MotionKeyChange.Added), Move(null, 50, 90)]) &&
              At(movedSqueezed, 92, B1) == tilt && Layer(movedSqueezed).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)) &&
              movedSqueezedPlan.KeyAt(B1, 92) is { Source: 62 } && movedSqueezedPlan.Of(B1).All(k => k.Source != 56),
            "key edits: a moved key merged away by a stretch is deleted at its source, so its found key doesn't come back");
        var past = MotionKeyEdits.Retime(valued, key, PlanOf(valued), [new KeyPick(50)], f => f + 90, out var pastLanded, out _);
        check(Moves(past).SequenceEqual([Move(null, 50, 99)]) && pastLanded.SequenceEqual([new KeyPick(99)]) && PlanOf(past).PoseAt(99) != null,
            "key edits: a drag stops a frame short of the next key pose");
        var first = MotionKeyEdits.Retime(valued, key, PlanOf(valued), [new KeyPick(0)], f => f + 10, out var firstLanded, out var firstError);
        check(ReferenceEquals(first, valued) && firstError == null && firstLanded.SequenceEqual([new KeyPick(0)]), "key edits: an end doesn't move");
        var boneDragged = MotionKeyEdits.Retime(doc, key, PlanOf(doc), [new KeyPick(80, B1)], _ => 95, out var boneLanded, out _);
        check(Moves(boneDragged).SequenceEqual([Move(B1, 80, 95)]) && boneLanded.SequenceEqual([new KeyPick(95, B1)]) &&
              Frames(PlanOf(boneDragged), B2).SequenceEqual(Frames(PlanOf(doc), B2)) && !PlanOf(boneDragged).Retimes(B2), "key edits: a bone key's drag leaves the other bones");

        // Scale timing about frame 50 at 200 %, on two added key poses.
        var posed = MotionKeyEdits.AddKeyPose(doc, key, PlanOf(doc), 20, out _);
        posed = MotionKeyEdits.AddKeyPose(posed, key, PlanOf(posed), 80, out _);
        var scaled = MotionKeyEdits.Retime(posed, key, PlanOf(posed), [new KeyPick(20), new KeyPick(80)], f => KeyTiming.Scaled(f, 50, 200), out var scaledLanded, out _);
        check(PlanOf(scaled).Poses.Select(p => p.Frame).SequenceEqual([0, 1, 50, 99, 100]) && scaledLanded.SequenceEqual([new KeyPick(1), new KeyPick(99)]) &&
              Moves(scaled).SequenceEqual([Move(null, 20, 1, MotionKeyChange.Added), Move(null, 80, 99, MotionKeyChange.Added)]),
            "key edits: scaled key poses stop short of their unpicked neighbours, in order, added ones still added");

        // A key its value alone made, beside an added key pose that hides the marker under it, retimes itself, not the key pose's key.
        var onFound = MotionEdits.SetKey(doc, key, 20, B1, turn);
        var besidePose = MotionKeyEdits.AddKeyPose(onFound, key, PlanOf(onFound), 21, out _);
        var valueKeyDragged = MotionKeyEdits.Retime(besidePose, key, PlanOf(besidePose), [new KeyPick(20, B1)], _ => 15, out var valueKeyLanded, out _);
        var valueKeyPlan = PlanOf(valueKeyDragged);
        check(PlanOf(besidePose).KeyAt(B1, 20) is { Source: 20, Pose: false } && PlanOf(besidePose).KeyAt(B1, 21) is { Source: 21, Pose: true } &&
              valueKeyPlan.KeyAt(B1, 21) is { Source: 21, Pose: true } && valueKeyPlan.KeyAt(B1, 15) is { Source: 20 } && At(valueKeyDragged, 15, B1) == turn &&
              Moves(valueKeyDragged).Contains(Move(B1, 20, 15, MotionKeyChange.Added)) && valueKeyLanded.SequenceEqual([new KeyPick(15, B1)]),
            "key edits: a key its value made retimes itself, not the key pose's key beside it");
        // The same beside an added bone key: a value on found 20, posing B1 at 21 (an added key that takes found 20 in), then the drag.
        var valueAt20 = MotionEdits.SetKey(doc, key, 20, B1, turn);
        var posedAt21 = MotionKeyEdits.Keyed(valueAt20, MotionEdits.SetKey(valueAt20, key, 21, B1, tilt), PlanOf(valueAt20), out _);
        var added21Dragged = MotionKeyEdits.Retime(posedAt21, key, PlanOf(posedAt21), [new KeyPick(20, B1)], _ => 15, out var added21Landed, out _);
        check(Moves(posedAt21).SequenceEqual([Move(B1, 21, 21, MotionKeyChange.Added)]) && PlanOf(posedAt21).KeyAt(B1, 20) is { Source: 20, Found: false } &&
              PlanOf(added21Dragged).KeyAt(B1, 21) is { Source: 21 } && PlanOf(added21Dragged).KeyAt(B1, 15) is { Source: 20 } && At(added21Dragged, 15, B1) == turn &&
              Moves(added21Dragged).Contains(Move(B1, 20, 15, MotionKeyChange.Added)) && added21Landed.SequenceEqual([new KeyPick(15, B1)]),
            "key edits: a key its value made retimes itself, not the added key that took its marker in");
        check(PlanOf(doc).KeyAt(B1, 20) is { Found: true } && PlanOf(doc).KeyAt(B1, 50) is { Pose: true, Found: false } && PlanOf(valueAt20).KeyAt(B1, 20) is { Found: true },
            "key edits: the plan marks the found keys, with a value or not");

        // A bone's own key stretched onto an end merges into it: a moved one is deleted at its source, and dragging back finds it no more.
        var movedTo85 = WithMoves(doc, Move(B1, 80, 85));
        var ontoEnd = MotionKeyEdits.Retime(movedTo85, key, PlanOf(movedTo85), [new KeyPick(50)], _ => 99, out _, out _);
        var draggedBack = MotionKeyEdits.Retime(ontoEnd, key, PlanOf(ontoEnd), [new KeyPick(99)], _ => 50, out _, out _);
        check(Moves(ontoEnd).SequenceEqual([Move(B1, 80, 0, MotionKeyChange.Deleted), Move(null, 50, 99)]) && PlanOf(ontoEnd).Of(B1).All(k => k.Source != 80) &&
              Moves(draggedBack).SequenceEqual([Move(B1, 80, 0, MotionKeyChange.Deleted), Move(null, 50, 50)]) && PlanOf(draggedBack).KeyAt(B1, 99) == null &&
              PlanOf(draggedBack).Of(B1).All(k => k.Source != 80), "key edits: a moved key stretched onto an end goes, and doesn't come back");

        // A bone's own key stretched onto a key pose's frame merges into the key pose's key, which keeps its value.
        var at51 = WithMoves(MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 50, B1, tilt), key, 51, B1, turn), Move(B1, 51, 51, MotionKeyChange.Added));
        var ontoPose = MotionKeyEdits.Retime(at51, key, PlanOf(at51), [new KeyPick(50)], f => f + 40, out _, out _);
        check(PlanOf(at51).KeyAt(B1, 51) is { Source: 51 } && Moves(ontoPose).SequenceEqual([Move(null, 50, 90)]) && At(ontoPose, 90, B1) == tilt &&
              Layer(ontoPose).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)) && PlanOf(ontoPose).KeyAt(B1, 90) is { Pose: true } &&
              PlanOf(ontoPose).Of(B1).All(k => k.Source != 51), "key edits: an added key stretched onto a key pose's frame merges into its key, value and all");

        // A bone's own key from a key pose, moved off it and squeezed back onto it, rejoins it: no delete, no smoothing, its value there.
        foreach (var (offFrame, poseTo) in new[] { (52, 99), (48, 1) })
        {
            var poseValued = MotionEdits.SetKey(doc, key, 50, B1, turn);
            var off = MotionKeyEdits.Retime(poseValued, key, PlanOf(poseValued), [new KeyPick(50, B1)], _ => offFrame, out _, out _);
            var rejoined = MotionKeyEdits.Retime(off, key, PlanOf(off), [new KeyPick(50)], _ => poseTo, out _, out _);
            check(Moves(off).SequenceEqual([Move(B1, 50, offFrame)]) && Moves(rejoined).SequenceEqual([Move(null, 50, poseTo)]) &&
                  PlanOf(rejoined).KeyAt(B1, poseTo) is { Pose: true, Source: 50 } && PlanOf(rejoined).Smoothed(B1).IsEmpty && At(rejoined, poseTo, B1) == turn,
                $"key edits: a bone's key moved off its key pose to {offFrame} rejoins it when squeezed back (pose to {poseTo})");
        }

        // A key stretched onto a key pose's frame where the bone has no key from that pose stays, value and all.
        var noPoseKey = WithMoves(MotionEdits.SetKey(doc, key, 52, B1, turn), Move(B1, 50, 0, MotionKeyChange.Deleted), Move(B1, 52, 52, MotionKeyChange.Added));
        var noPoseKeyDragged = MotionKeyEdits.Retime(noPoseKey, key, PlanOf(noPoseKey), [new KeyPick(50)], _ => 90, out _, out _);
        check(PlanOf(noPoseKey).KeyAt(B1, 50) == null && Moves(noPoseKeyDragged).Contains(Move(B1, 52, 90, MotionKeyChange.Added)) && At(noPoseKeyDragged, 90, B1) == turn &&
              PlanOf(noPoseKeyDragged).KeyAt(B1, 90) is { Source: 52 }, "key edits: a key stretched onto a key pose's frame where its bone has no key from that pose stays");

        // A key whose stretch rounds back to its own frame, now a moved key pose's, still merges into the key pose's key.
        var rounding = WithMoves(MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 62, B2, tilt), key, 61, B2, turn),
            Move(null, 60, 60, MotionKeyChange.Added), Move(null, 62, 62, MotionKeyChange.Added), Move(B2, 61, 61, MotionKeyChange.Added));
        var rounded = MotionKeyEdits.Retime(rounding, key, PlanOf(rounding), [new KeyPick(62)], _ => 61, out _, out _);
        check(PlanOf(rounding).KeyAt(B2, 61) is { Source: 61 } &&
              Moves(rounded).SequenceEqual([Move(null, 60, 60, MotionKeyChange.Added), Move(null, 62, 61, MotionKeyChange.Added)]) && At(rounded, 61, B2) == tilt &&
              Layer(rounded).Keys.All(k => !(k.Bones.TryGetValue(B2, out var v) && v == turn)) && PlanOf(rounded).KeyAt(B2, 61) is { Pose: true, Source: 62 },
            "key edits: a key a moved key pose lands on merges into its key even when its own frame didn't change");

        // A found key with a value placed onto a key pose's frame merges into the bone's key there, which keeps its value.
        var fourPoses = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 20, 50, 53, 70, 80, 100], [B2] = [0, 49, 100] },
            [new KeyPose(0, 2), new KeyPose(50, 2), new KeyPose(70, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);
        MotionKeyPlan FourPlan(TimelineDocument d) => MotionKeyPlans.Resolve(fourPoses, Layer(d).Timing!, Layer(d).Keys);
        var found53 = MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 50, B1, tilt), key, 53, B1, turn);
        var onto50 = MotionKeyEdits.Retime(found53, key, FourPlan(found53), [new KeyPick(70)], _ => 52, out _, out _);
        check(FourPlan(found53).KeyAt(B1, 53) is { Found: true } && Moves(onto50).SequenceEqual([Move(null, 70, 52)]) && At(onto50, 50, B1) == tilt &&
              Layer(onto50).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)),
            "key edits: a found key's value placed onto a key pose's frame merges into the bone's key there");
        var made52 = MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 50, B1, tilt), key, 52, B1, turn);
        var made52Dragged = MotionKeyEdits.Retime(made52, key, PlanOf(made52), [new KeyPick(50)], _ => 90, out _, out _);
        check(PlanOf(made52).KeyAt(B1, 52) is { Found: false } && Moves(made52Dragged).SequenceEqual([Move(null, 50, 90)]) && At(made52Dragged, 90, B1) == tilt &&
              Layer(made52Dragged).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)),
            "key edits: a key its value made, placed onto a key pose's frame, merges into the bone's key there");

        // An added key at a key pose's source (posing a bone whose key there was deleted) goes with the key pose: it isn't a rejoin.
        var poseKeyDeleted = MotionKeyEdits.Delete(doc, key, PlanOf(doc), [new KeyPick(50, B1)], out _);
        var reposed = MotionKeyEdits.Keyed(poseKeyDeleted, MotionEdits.SetKey(poseKeyDeleted, key, 50, B1, turn), PlanOf(poseKeyDeleted), out _);
        var reposedDragged = MotionKeyEdits.Retime(reposed, key, PlanOf(reposed), [new KeyPick(50)], _ => 70, out _, out _);
        check(Moves(reposed).Contains(Move(B1, 50, 50, MotionKeyChange.Added)) && PlanOf(reposed).Smoothed(B1).IsEmpty &&
              PlanOf(reposedDragged).KeyAt(B1, 70) is { Source: 50 } && At(reposedDragged, 70, B1) == turn && PlanOf(reposedDragged).Smoothed(B1).IsEmpty,
            "key edits: an added key at a key pose's source goes with the key pose, still cancelling its delete");

        // A key rejoining its key pose in this edit takes in the bone's other key landing there.
        var offPose = MotionKeyEdits.Retime(MotionEdits.SetKey(doc, key, 50, B1, turn), key, PlanOf(MotionEdits.SetKey(doc, key, 50, B1, turn)),
            [new KeyPick(50, B1)], _ => 52, out _, out _);
        var posed54 = MotionKeyEdits.Keyed(offPose, MotionEdits.SetKey(offPose, key, 54, B1, tilt), PlanOf(offPose), out _);
        var bothBack = MotionKeyEdits.Retime(posed54, key, PlanOf(posed54), [new KeyPick(50)], _ => 99, out _, out _);
        check(Moves(posed54).Count(m => m is { Bone: B1, Change: MotionKeyChange.Added, Frame: 54 }) == 1 && Moves(bothBack).SequenceEqual([Move(null, 50, 99)]) &&
              At(bothBack, 99, B1) == turn && Layer(bothBack).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == tilt)) &&
              PlanOf(bothBack).KeyAt(B1, 99) is { Pose: true, Source: 50 },
            "key edits: a key rejoining its key pose takes in the bone's other key landing there, value and all");

        // A key pose's delete that places a found key onto another key pose's key: its value goes with it, not left as a key of its own.
        var stretchedPoses = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 20, 23, 30, 90, 100], [B2] = [0, 49, 100] },
            [new KeyPose(0, 2), new KeyPose(20, 2), new KeyPose(30, 2), new KeyPose(90, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);
        MotionKeyPlan StretchedPlan(TimelineDocument d) => MotionKeyPlans.Resolve(stretchedPoses, Layer(d).Timing!, Layer(d).Keys);
        var found23 = WithMoves(MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 20, B1, tilt), key, 23, B1, turn), Move(null, 90, 31));
        var pose30Gone = MotionKeyEdits.Delete(found23, key, StretchedPlan(found23), [new KeyPick(30)], out _);
        check(StretchedPlan(found23).KeyAt(B1, 23) is { Found: true } && StretchedPlan(found23).PoseAt(31) is { Source: 90 } &&
              Moves(pose30Gone).SequenceEqual([Move(null, 90, 31), Move(null, 30, 0, MotionKeyChange.Deleted)]) && At(pose30Gone, 20, B1) == tilt &&
              Layer(pose30Gone).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)) && StretchedPlan(pose30Gone).Of(B1).All(k => k.Frame != 23),
            "key edits: a key pose's delete that places a found key onto a key pose's key takes its value along");

        // A key pose's delete that shifts a found key by a frame: its value goes with it, not lost to a key of its own left behind.
        var shifted = WithMoves(MotionEdits.SetKey(doc, key, 21, B1, turn), Move(null, 50, 52));
        var shiftedBack = MotionKeyEdits.Delete(shifted, key, PlanOf(shifted), [new KeyPick(52)], out _);
        check(PlanOf(shifted).KeyAt(B1, 21) is { Source: 20, Found: true } && Moves(shiftedBack).SequenceEqual([Move(null, 50, 0, MotionKeyChange.Deleted)]) &&
              At(shiftedBack, 20, B1) == turn && At(shiftedBack, 21, B1) == null && PlanOf(shiftedBack).KeyAt(B1, 20) is { Source: 20 } &&
              PlanOf(shiftedBack).KeyAt(B1, 21) == null, "key edits: a key pose's delete that shifts a found key a frame takes its value along");

        // A found key the plan drops behind the bone's own key after a key pose's delete keeps its value, at the frame its source plays.
        var thirtySixty = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 30, 55, 60, 100], [B2] = [0, 49, 100] },
            [new KeyPose(0, 2), new KeyPose(30, 2), new KeyPose(60, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);
        MotionKeyPlan ThirtySixtyPlan(TimelineDocument d) => MotionKeyPlans.Resolve(thirtySixty, Layer(d).Timing!, Layer(d).Keys);
        var found59 = WithMoves(MotionEdits.SetKey(doc, key, 59, B1, turn), Move(null, 30, 52));
        var userAt58 = MotionKeyEdits.Keyed(found59, MotionEdits.SetKey(found59, key, 58, B1, tilt), ThirtySixtyPlan(found59), out _);
        var pose52Gone = MotionKeyEdits.Delete(userAt58, key, ThirtySixtyPlan(userAt58), [new KeyPick(52)], out _);
        check(ThirtySixtyPlan(userAt58).KeyAt(B1, 59) is { Source: 55, Found: true } && ThirtySixtyPlan(userAt58).KeyAt(B1, 58) is { Found: false } &&
              At(pose52Gone, 58, B1) == tilt && At(pose52Gone, 55, B1) == turn && At(pose52Gone, 59, B1) == null,
            "key edits: a key pose's delete keeps the value of a found key the plan drops behind a key of the bone's own");

        // A value squeezed onto an end by a retime goes: the ends keep their own values, looping or not.
        var endTurn = T(Vector3.Zero, Q(Vector3.UnitY, 10));
        foreach (var loops in new[] { false, true })
        {
            var endMarkers = new MotionMarkerSet(markers.Bones, markers.Poses, 100, loops, MarkerDetail.Normal);
            var endDoc = MotionEdits.SetKey(MotionEdits.SetKey(MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 0, B1, endTurn), key, 100, B1, endTurn),
                key, 20, B1, turn), key, 80, B1, turn);
            var endPlan = MotionKeyPlans.Resolve(endMarkers, Layer(endDoc).Timing!, Layer(endDoc).Keys);
            var lateEnd = MotionKeyEdits.Retime(endDoc, key, endPlan, [new KeyPick(50)], _ => 99, out var lateLanded, out _);
            var earlyEnd = MotionKeyEdits.Retime(endDoc, key, endPlan, [new KeyPick(50)], _ => 1, out var earlyLanded, out _);
            int Turns(TimelineDocument d) => Layer(d).Keys.Count(k => k.Bones.TryGetValue(B1, out var v) && v == turn);
            check(At(lateEnd, 0, B1) == endTurn && At(lateEnd, 100, B1) == endTurn && At(earlyEnd, 0, B1) == endTurn && At(earlyEnd, 100, B1) == endTurn &&
                  Turns(lateEnd) == 1 && Turns(earlyEnd) == 1 && At(lateEnd, 40, B1) == turn && At(earlyEnd, 60, B1) == turn,
                $"key edits: a value squeezed onto an end goes, the ends keep theirs ({(loops ? "looping" : "playing once")})");
            check(Moves(lateEnd).SequenceEqual([Move(null, 50, 99)]) && lateLanded.SequenceEqual([new KeyPick(99)]) && earlyLanded.SequenceEqual([new KeyPick(1)]) &&
                  MotionKeyPlans.Resolve(endMarkers, Layer(lateEnd).Timing!, Layer(lateEnd).Keys).Poses.Select(p => p.Frame).SequenceEqual([0, 99, 100]),
                $"key edits: a key pose's drag ({(loops ? "looping" : "playing once")})");
        }

        // Delete.
        var both = MotionEdits.SetKey(valued, key, 50, B2, turn);
        var deleted = MotionKeyEdits.Delete(both, key, PlanOf(both), [new KeyPick(50)], out var deleteError);
        check(Moves(deleted).SequenceEqual([Move(null, 50, 0, MotionKeyChange.Deleted)]) && MotionEdits.KeyIndex(Layer(deleted), 50) < 0 && deleteError == null &&
              PlanOf(deleted).PoseAt(50) == null, "key edits: a key pose's delete takes its values");
        var lastPose = MotionKeyEdits.Delete(both, key, PlanOf(both), [new KeyPick(100)], out var lastError);
        check(ReferenceEquals(lastPose, both) && lastError != null, "key edits: the ends can't be deleted");
        var addedDeleted = MotionKeyEdits.Delete(posed, key, PlanOf(posed), [new KeyPick(20)], out _);
        var movedDeleted = MotionKeyEdits.Delete(dragged, key, draggedPlan, [new KeyPick(70)], out _);
        check(Moves(addedDeleted).SequenceEqual([Move(null, 80, 80, MotionKeyChange.Added), Move(B1, 20, 0, MotionKeyChange.Deleted)]) &&
              PlanOf(addedDeleted).PoseAt(20) == null && PlanOf(addedDeleted).KeyAt(B1, 20) == null &&
              Moves(movedDeleted).SequenceEqual([Move(B1, 80, 91), Move(null, 50, 0, MotionKeyChange.Deleted)]) && At(movedDeleted, 70, B1) == null,
            "key edits: an added key pose's delete drops it and the found key it stood in for, a moved one's deletes it at its source");
        TimelineDocument WithMoves(TimelineDocument d, params MotionKeyMove[] moves) =>
            d with { Motion = d.Motion.SetItem(MotionEdits.IndexOf(d, key), Layer(d) with { Timing = Layer(d).Timing! with { Moves = [.. moves] } }) };
        var absorbing = WithMoves(doc, Move(B1, 21, 21, MotionKeyChange.Added));
        var absorbingDeleted = MotionKeyEdits.Delete(absorbing, key, PlanOf(absorbing), [new KeyPick(21, B1)], out _);
        check(PlanOf(absorbing).KeyAt(B1, 20) == null && PlanOf(absorbing).KeyAt(B1, 21) is { Source: 21 } &&
              Moves(absorbingDeleted).SequenceEqual([Move(B1, 20, 0, MotionKeyChange.Deleted)]) && PlanOf(absorbingDeleted).KeyAt(B1, 20) == null &&
              PlanOf(absorbingDeleted).KeyAt(B1, 21) == null && PlanOf(absorbingDeleted).Smoothed(B1).SequenceEqual(PlanOf(MotionKeyEdits.Delete(doc, key, PlanOf(doc), [new KeyPick(20, B1)], out _)).Smoothed(B1)),
            "key edits: deleting an added key that took a found key's place deletes that one too, smoothed as its own delete");
        var boneDeleted = MotionKeyEdits.Delete(doc, key, PlanOf(doc), [new KeyPick(20, B1)], out _);
        var b2Valued = MotionEdits.SetKey(doc, key, 30, B2, turn);
        var valueDeleted = MotionKeyEdits.Delete(b2Valued, key, PlanOf(b2Valued), [new KeyPick(30, B2)], out _);
        check(Moves(boneDeleted).SequenceEqual([Move(B1, 20, 0, MotionKeyChange.Deleted)]) && Moves(valueDeleted).IsEmpty && At(valueDeleted, 30, B2) == null &&
              PlanOf(valueDeleted).KeyAt(B2, 30) == null, "key edits: a found bone key's delete is written, a key a value made just loses the value");
        var b2At48 = MotionEdits.SetKey(doc, key, 48, B2, turn);
        var at48Deleted = MotionKeyEdits.Delete(b2At48, key, PlanOf(b2At48), [new KeyPick(48, B2)], out _);
        var b1At21 = MotionEdits.SetKey(doc, key, 21, B1, turn);
        var at21Deleted = MotionKeyEdits.Delete(b1At21, key, PlanOf(b1At21), [new KeyPick(21, B1)], out _);
        check(PlanOf(b2At48).KeyAt(B2, 48) != null && Moves(at48Deleted).IsEmpty && PlanOf(at48Deleted).KeyAt(B2, 50) is { Pose: true } && PlanOf(at48Deleted).Smoothed(B2).IsEmpty &&
              PlanOf(b1At21).KeyAt(B1, 20) == null && Moves(at21Deleted).SequenceEqual([Move(B1, 20, 0, MotionKeyChange.Deleted)]) && Frames(PlanOf(at21Deleted), B1).SequenceEqual([0, 50, 80, 100]),
            "key edits: a key a value made next to another key leaves that one, and takes the found key it stood in for");
        var at28 = MotionEdits.SetKey(dragged, key, 28, B1, turn);
        var poseGone = MotionKeyEdits.Delete(at28, key, PlanOf(at28), [new KeyPick(70)], out _);
        check(PlanOf(at28).KeyAt(B1, 28) is { Source: 20 } && At(poseGone, 20, B1) == turn && At(poseGone, 28, B1) == null &&
              PlanOf(poseGone).KeyAt(B1, 20) is { Source: 20 } && PlanOf(poseGone).KeyAt(B1, 28) == null,
            "key edits: a retimed key pose's delete takes the found keys' values back with them");

        // Add a key pose.
        var added30 = MotionKeyEdits.AddKeyPose(dragged, key, draggedPlan, 30, out var addError);
        check(Moves(added30)[^1] is { Bone: null, Frame: 30, Change: MotionKeyChange.Added } addedMove && MathF.Abs(addedMove.Source - 30 * 50 / 70f) < 1e-4f &&
              addError == null && PlanOf(added30).PoseAt(30) != null, "key edits: an added key pose at the source the stretch gives");
        var eased30 = MotionEvaluator.KeyValue(MotionKeyPlans.AsOffset(Layer(dragged), draggedPlan), B1, 30)!.Value.ToBone();
        check(!MotionKeyPlans.IsIdentity(eased30) && At(added30, 30, B1) == eased30 && At(added30, 30, B2) == null && At(added30, 70, B1) == turn,
            "key edits: an added key pose takes each changed bone's eased change there, and no value for the others");
        var on70 = MotionKeyEdits.AddKeyPose(dragged, key, draggedPlan, 70, out var on70Error);
        check(ReferenceEquals(on70, dragged) && on70Error != null, "key edits: no key pose on a key pose");
        var rekeyed = MotionKeyEdits.AddKeyPose(boneDeleted, key, PlanOf(boneDeleted), 21, out _);
        check(Moves(rekeyed).SequenceEqual([Move(null, 21, 21, MotionKeyChange.Added)]), "key edits: a key pose re-keys the bones deleted next to it");

        // Posing.
        var b2Keyed = MotionKeyEdits.Keyed(doc, b2Valued, PlanOf(doc), out _);
        check(Moves(b2Keyed).SequenceEqual([Move(B2, 30, 30, MotionKeyChange.Added)]) && At(b2Keyed, 30, B2) == turn &&
              new[] { 0, 50, 100 }.All(f => Unchanged(b2Keyed, f, B2)) && Layer(b2Keyed).Keys.All(k => !k.Bones.ContainsKey(B1)),
            "key edits: a value between keys adds a key there and no change at the bone's other keys");
        var b1Keyed = MotionKeyEdits.Keyed(doc, MotionEdits.SetKey(doc, key, 20, B1, turn), PlanOf(doc), out _);
        check(Moves(b1Keyed).IsEmpty && At(b1Keyed, 20, B1) == turn && new[] { 0, 50, 80, 100 }.All(f => Unchanged(b1Keyed, f, B1)), "key edits: a value on a key adds no key");
        var offsets = MotionEdits.Add(doc, MotionLayerKind.Offset, 0, 100, out var offsetKey, out _);
        var offsetSet = MotionEdits.SetKey(offsets, offsetKey, 30, B2, turn);
        check(ReferenceEquals(MotionKeyEdits.Keyed(offsets, offsetSet, PlanOf(offsets), out _), offsetSet), "key edits: another layer's edit is left as it is");
        var loopPlan = MotionKeyPlans.Resolve(new MotionMarkerSet(markers.Bones, markers.Poses, 100, true, MarkerDetail.Normal), Layer(doc).Timing!, Layer(doc).Keys);
        var start = MotionKeyEdits.Keyed(doc, MotionEdits.SetKey(doc, key, 0, B1, turn), loopPlan, out _);
        var end = MotionKeyEdits.Keyed(doc, MotionEdits.SetKey(doc, key, 100, B1, turn), loopPlan, out _);
        var once = MotionKeyEdits.Keyed(doc, MotionEdits.SetKey(doc, key, 0, B1, turn), PlanOf(doc), out _);
        check(At(start, 100, B1) == turn && At(end, 0, B1) == turn && Unchanged(once, 100, B1), "key edits: on a loop the first and last frames are one key");

        // Copy and paste.
        var copy = MotionKeyEdits.Copy(valued, key, PlanOf(valued), [new KeyPick(50)]);
        check(copy is { KeyPoses: true, Kind: MotionLayerKind.Offset, Keys: [{ Frame: 0 } copied] } && copied.Bones[B1] == turn && MotionKeyPlans.IsIdentity(copied.Bones[B2]),
            "key edits: a key pose copies its changes, no change for its unedited bones");
        var pasted = MotionKeyEdits.Paste(valued, key, PlanOf(valued), 30, copy!, out var pastedLanded, out var pasteError);
        check(Moves(pasted).SequenceEqual([Move(null, 30, 30, MotionKeyChange.Added)]) && PlanOf(pasted).PoseAt(30) is { Source: 30 } && At(pasted, 30, B1) == turn &&
              pastedLanded.SequenceEqual([new KeyPick(30)]) && pasteError == null, "key edits: a copied key pose pastes as an added key pose with its changes");
        var boneCopy = MotionKeyEdits.Copy(valued, key, PlanOf(valued), [new KeyPick(50, B1)]);
        var bonePasted = MotionKeyEdits.Paste(valued, key, PlanOf(valued), 30, boneCopy!, out var bonePastedLanded, out _);
        check(boneCopy is { KeyPoses: false } && Moves(bonePasted).SequenceEqual([Move(B1, 30, 30, MotionKeyChange.Added)]) && At(bonePasted, 30, B1) == turn &&
              bonePastedLanded.SequenceEqual([new KeyPick(30, B1)]) && PlanOf(bonePasted).KeyAt(B1, 30) is { Source: 30 }, "key edits: a copied bone key pastes as an added bone key");
        var onKey = MotionKeyEdits.Paste(valued, key, PlanOf(valued), 20, boneCopy!, out _, out _);
        check(Moves(onKey).IsEmpty && At(onKey, 20, B1) == turn, "key edits: a key already there takes the pasted values");

        // A key pose added or pasted next to a found one would take its place: refused.
        var by50 = MotionKeyEdits.AddKeyPose(doc, key, PlanOf(doc), 51, out var by50Error);
        var pasteBy50 = MotionKeyEdits.Paste(valued, key, PlanOf(valued), 51, copy!, out _, out var pasteBy50Error);
        check(ReferenceEquals(by50, doc) && by50Error != null && ReferenceEquals(pasteBy50, valued) && pasteBy50Error != null,
            "key edits: no key pose added or pasted where it would take a found key pose's place");

        // Posing a layer with no room for another key change is refused, not keyed without its key.
        var crowded = WithMoves(doc, [.. Enumerable.Range(0, MotionKeyTiming.MaxMoves).Select(i => Move("j_pad", 1 + i * .01f, 0, MotionKeyChange.Deleted))]);
        var crowdedKeyed = MotionKeyEdits.Keyed(crowded, MotionEdits.SetKey(crowded, key, 30, B2, turn), PlanOf(doc), out var crowdedError);
        var crowdedOnKey = MotionKeyEdits.Keyed(crowded, MotionEdits.SetKey(crowded, key, 20, B1, turn), PlanOf(doc), out var crowdedOnKeyError);
        check(ReferenceEquals(crowdedKeyed, crowded) && crowdedError == MotionKeyEdits.TooMany && crowdedOnKeyError == null && At(crowdedOnKey, 20, B1) == turn,
            "key edits: posing between keys with no room for another key change is refused; on a key it needs none");

        // A two frame clip: a key with no room to move stays, without a throw.
        var tinyDoc = MotionEdits.AddMotionKeys(Empty(2), out var tinyKey, out _);
        var tinyPlan = MotionKeyPlans.Resolve(new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 1, 2] },
            [new KeyPose(0, 2), new KeyPose(1, 2), new KeyPose(2, 2)], 2, false, MarkerDetail.Normal), MotionEdits.Find(tinyDoc, tinyKey)!.Timing!, []);
        TimelineDocument? tinyPose = null, tinyBone = null;
        ImmutableArray<KeyPick> tinyLanded = [];
        string? tinyError = "unset";
        try
        {
            tinyPose = MotionKeyEdits.Retime(tinyDoc, tinyKey, tinyPlan, [new KeyPick(1)], f => f + 4, out tinyLanded, out tinyError);
            tinyBone = MotionKeyEdits.Retime(tinyDoc, tinyKey, tinyPlan, [new KeyPick(1, B1)], f => f + 4, out _, out _);
        }
        catch (Exception)
        {
        }
        MotionKeyEdits.AddKeyPose(tinyDoc, tinyKey, tinyPlan, 0, out var tinyAddError);
        check(ReferenceEquals(tinyPose, tinyDoc) && ReferenceEquals(tinyBone, tinyDoc) && tinyLanded.SequenceEqual([new KeyPick(1)]) && tinyError == null &&
              tinyAddError != null, "key edits: on a two frame clip a key with no room stays, and no key pose goes on another");
    }

    /// <summary>The Motion keys layer's changes through removed and repeated frames, a scaled length and a Detail change.</summary>
    private static void Cuts(Action<bool, string> check)
    {
        static MotionKeyMove Move(string? bone, float source, int frame, MotionKeyChange change = MotionKeyChange.Moved) => new(bone, source, frame, change);
        var doc = MotionEdits.AddMotionKeys(CutEditsFixture.Doc(100) with { Motion = [] }, out var key, out _);
        doc = doc with { Motion = doc.Motion.SetItem(MotionEdits.IndexOf(doc, key), MotionEdits.Find(doc, key)! with
            { Timing = new MotionKeyTiming(MarkerDetail.Normal, [Move(B1, 20, 22), Move(null, 50, 52), Move(B1, 80, 83), Move(B2, 60, 0, MotionKeyChange.Deleted)]) }) };
        ImmutableArray<MotionKeyMove> Moves(TimelineDocument d) => MotionEdits.Find(d, key)!.Timing!.Moves;
        static bool Valid(TimelineDocument d)
        {
            try { MotionEvaluator.Validate(d.Motion); return true; }
            catch (InvalidDataException) { return false; }
        }

        var markers = Markers(80);
        MotionKeyPlan PlanOf(TimelineDocument d) => MotionKeyPlans.Resolve(markers, MotionEdits.Find(d, key)!.Timing!, MotionEdits.Find(d, key)!.Keys);
        BoneTransform? At(TimelineDocument d, int frame, string bone) =>
            MotionEdits.Find(d, key)! is var layer && MotionEdits.KeyIndex(layer, frame) is var i and >= 0 && layer.Keys[i].Bones.TryGetValue(bone, out var v) ? v : null;
        TimelineDocument WithTiming(TimelineDocument d, params MotionKeyMove[] moves) =>
            d with { Motion = d.Motion.SetItem(MotionEdits.IndexOf(d, key), MotionEdits.Find(d, key)! with { Timing = new MotionKeyTiming(MarkerDetail.Normal, [.. moves]) }) };
        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));

        var removed = CutEdits.RemoveRange(doc, 30, 40, out _, PlanOf(doc));
        check(removed.Length == 90 && Moves(removed).SequenceEqual([Move(B1, 20, 22), Move(null, 40, 42), Move(B1, 70, 73), Move(B2, 50, 0, MotionKeyChange.Deleted)]) &&
              Valid(removed), "motion keys through cuts: frames removed before the changes move them back, sources and frames alike");
        var across = CutEdits.RemoveRange(doc, 45, 56, out _, PlanOf(doc));
        check(Moves(across).SequenceEqual([Move(B1, 20, 22), Move(B1, 69, 72), Move(B2, 49, 0, MotionKeyChange.Deleted)]) && Valid(across),
            "motion keys through cuts: a change whose source frame is removed goes");
        var longer = TimelineEdits.SetLength(doc, 200, true, keys: PlanOf(doc));
        check(Moves(longer).SequenceEqual([Move(B1, 40, 44), Move(null, 100, 104), Move(B1, 160, 166), Move(B2, 120, 0, MotionKeyChange.Deleted)]) && Valid(longer),
            "motion keys through cuts: a scaled length scales sources and frames");
        var repeated = CutEdits.RepeatPart(CutEdits.CutAt(doc, 50), 0, out _, out _, PlanOf(doc));
        check(repeated.Length == 150 && Moves(repeated).SequenceEqual([Move(B1, 20, 22), Move(null, 100, 102), Move(B1, 130, 133), Move(B2, 110, 0, MotionKeyChange.Deleted)]) &&
              Valid(repeated), "motion keys through cuts: a part repeated behind 50 moves the later changes on");

        // An unscaled length stretches the motion all the same: the layer's changes and values stretch with it.
        var valued = MotionEdits.SetKey(MotionEdits.SetKey(doc, key, 22, B1, turn), key, 52, B2, turn);
        var stretched = TimelineEdits.SetLength(valued, 200, false, keys: PlanOf(valued));
        check(Moves(stretched).SequenceEqual([Move(B1, 40, 44), Move(null, 100, 104), Move(B1, 160, 166), Move(B2, 120, 0, MotionKeyChange.Deleted)]) &&
              At(stretched, 44, B1) == turn && At(stretched, 104, B2) == turn && At(stretched, 22, B1) == null && MotionEdits.Find(stretched, key) is { Start: 0, End: 200 } &&
              Valid(stretched), "motion keys through cuts: an unscaled length stretches the changes and values with the motion");

        // Cut points are frames of the motion the layer plays: a change or value moves by what its source moves, not its frame.
        // Key pose 50 dragged to 70 with a value there; B1's key from 80 lands on 88 and has a value too.
        var dragged = MotionEdits.SetKey(MotionEdits.SetKey(WithTiming(doc, Move(null, 50, 70), Move(B2, 30, 0, MotionKeyChange.Deleted),
            Move(B2, 59.5f, 60, MotionKeyChange.Added)), key, 70, B1, turn), key, 88, B1, turn);
        check(PlanOf(dragged).KeyAt(B1, 70) is { Source: 50 } && PlanOf(dragged).KeyAt(B1, 88) is { Source: 80 }, "motion keys through cuts: the dragged layer's plan");
        var behind = CutEdits.RepeatPart(CutEdits.CutAt(dragged, 60), 0, out _, out _, PlanOf(dragged));
        check(behind.Length == 160 && Moves(behind).SequenceEqual([.. Moves(dragged), Move(B1, 140, 148, MotionKeyChange.Pinned)]) && At(behind, 70, B1) == turn && At(behind, 148, B1) == turn &&
              At(behind, 88, B1) == null && MotionEdits.Find(behind, key) is { End: 160 } && Valid(behind),
            "motion keys through cuts: frames repeated behind a source keep a change whose frame is past them, an added key's fraction too");
        var straddled = CutEdits.RemoveRange(dragged, 55, 65, out _, PlanOf(dragged));
        check(straddled.Length == 90 && Moves(straddled).SequenceEqual([Move(null, 50, 70), Move(B2, 30, 0, MotionKeyChange.Deleted), Move(B1, 70, 78, MotionKeyChange.Pinned)]) && At(straddled, 70, B1) == turn &&
              At(straddled, 78, B1) == turn && Valid(straddled), "motion keys through cuts: frames removed past a source keep its change where it plays");
        var first = CutEdits.Ripple(dragged, 0, 10, out _, keys: PlanOf(dragged));
        check(first.Length == 110 && Moves(first).SequenceEqual([Move(null, 60, 80), Move(B2, 40, 0, MotionKeyChange.Deleted), Move(B2, 69.5f, 70, MotionKeyChange.Added), Move(B1, 90, 98, MotionKeyChange.Pinned)]) &&
              At(first, 80, B1) == turn && At(first, 98, B1) == turn && Valid(first), "motion keys through cuts: frames brought back at the start move every change on");
        var bone = MotionEdits.SetKey(WithTiming(doc, Move(B1, 20, 35)), key, 35, B1, turn);
        var beside = CutEdits.RemoveRange(bone, 30, 40, out _, PlanOf(bone));
        check(Moves(beside).SequenceEqual([Move(B1, 20, 35)]) && At(beside, 35, B1) == turn && Valid(beside),
            "motion keys through cuts: a value whose source stays keeps its place though its frame was cut");

        // Without the plan a layer with changes can't follow a cut: refused. With none, the cut goes on as before.
        var cutDragged = CutEdits.CutAt(dragged, 60);
        check(ReferenceEquals(CutEdits.RemoveRange(dragged, 30, 40, out _), dragged) && ReferenceEquals(CutEdits.RepeatPart(cutDragged, 0, out _, out _), cutDragged) &&
              ReferenceEquals(CutEdits.PlayOn(dragged, 150, out _), dragged), "motion keys through cuts: refused without the plan");
        var plain = WithTiming(doc);
        check(CutEdits.RemoveRange(plain, 30, 40, out _) is { Length: 90 } plainCut && MotionEdits.Find(plainCut, key)!.Timing!.Moves.IsEmpty,
            "motion keys through cuts: a layer without changes needs no plan");
        var editor = new TimelineEditor(dragged);
        var refused = editor.RemoveRange(30, 40);
        check(!refused && ReferenceEquals(editor.Document, dragged) && editor.LastNotice == TimelineWindowViews.MotionKeysPending,
            "motion keys through cuts: the editor says why it refused");
        editor.Markers = markers;
        check(editor.RemoveRange(55, 65) && Moves(editor.Document).SequenceEqual(Moves(straddled)) && At(editor.Document, 78, B1) == turn,
            "motion keys through cuts: the editor cuts with its plan");

        var timing = MotionEdits.Find(doc, key)!.Timing!;
        check(ReferenceEquals(MotionKeyEdits.Moved(timing, f => f, _ => false), timing), "motion keys through cuts: nothing moved, the same timing");
        var shifted = MotionKeyEdits.Moved(timing, f => f + 10, _ => false);
        check(shifted.Moves[0] == Move(B1, 30, 32) && shifted.Moves[^1] == Move(B2, 70, 0, MotionKeyChange.Deleted), "motion keys through cuts: a delete's frame stays as it is");
        var fractional = new MotionKeyTiming(MarkerDetail.Normal, [Move(B1, 25.5f, 26, MotionKeyChange.Added), Move(B2, 30.25f, 30, MotionKeyChange.Added)]);
        var doubled = MotionKeyEdits.Moved(fractional, f => f * 2, _ => false);
        var dropped = MotionKeyEdits.Moved(fractional, f => f, f => f == 25);
        check(doubled.Moves.SequenceEqual([Move(B1, 51, 52, MotionKeyChange.Added), Move(B2, 60.5f, 60, MotionKeyChange.Added)]) && dropped.Moves.SequenceEqual([fractional.Moves[1]]),
            "motion keys through cuts: a fractional source maps between its frames and goes with its frame");

        // A Detail change keeps the changes; the keys found at the new detail join them.
        var empty = MotionEdits.AddMotionKeys(Empty(100), out var detailKey, out _);
        var changed = empty with { Motion = empty.Motion.SetItem(MotionEdits.IndexOf(empty, detailKey), MotionEdits.Find(empty, detailKey)! with
            { Timing = new MotionKeyTiming(MarkerDetail.Normal, [Move(B1, 80, 95), Move(null, 50, 0, MotionKeyChange.Deleted)]) }) };
        var more = MotionEdits.SetDetail(changed, detailKey, MarkerDetail.More);
        var moreMarkers = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 20, 50, 65, 80, 100], [B2] = [0, 49, 100] },
            [new KeyPose(0, 2), new KeyPose(50, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.More);
        var moreLayer = MotionEdits.Find(more, detailKey)!;
        var morePlan = MotionKeyPlans.Resolve(moreMarkers, moreLayer.Timing!, moreLayer.Keys);
        check(moreLayer.Timing is { Detail: MarkerDetail.More } moreTiming && moreTiming.Moves.SequenceEqual(MotionEdits.Find(changed, detailKey)!.Timing!.Moves) &&
              morePlan.KeyAt(B1, 95) is { Source: 80 } && morePlan.PoseAt(50) == null && morePlan.KeyAt(B1, 65) is { Source: 65, Found: true } &&
              Frames(morePlan, B1).SequenceEqual([0, 20, 65, 95, 100]), "motion keys at another detail: moved and deleted keys stay, the new marker is a key");
    }

    /// <summary>The Motion keys layer with changes at the clip's ends, through a repeat that copies keys, and its valued found keys through cuts.</summary>
    private static void CutEdges(Action<bool, string> check)
    {
        static MotionKeyMove Move(string? bone, float source, int frame, MotionKeyChange change = MotionKeyChange.Moved) => new(bone, source, frame, change);
        static bool Valid(TimelineDocument d)
        {
            try { MotionEvaluator.Validate(d.Motion); return true; }
            catch (InvalidDataException) { return false; }
        }
        static MotionMarkerSet Found(int length, ImmutableArray<int> b1, ImmutableArray<int> b2, params int[] poses) =>
            new(new Dictionary<string, ImmutableArray<int>> { [B1] = b1, [B2] = b2 }, [.. poses.Select(p => new KeyPose(p, 2))], length, false, MarkerDetail.Normal);
        var doc = MotionEdits.AddMotionKeys(CutEditsFixture.Doc(100) with { Motion = [] }, out var key, out _);
        MotionLayer Layer(TimelineDocument d) => MotionEdits.Find(d, key)!;
        ImmutableArray<MotionKeyMove> Moves(TimelineDocument d) => Layer(d).Timing!.Moves;
        BoneTransform? At(TimelineDocument d, int frame, string bone) =>
            MotionEdits.KeyIndex(Layer(d), frame) is var i and >= 0 && Layer(d).Keys[i].Bones.TryGetValue(bone, out var v) ? v : null;
        TimelineDocument With(TimelineDocument d, params MotionKeyMove[] moves) =>
            d with { Motion = d.Motion.SetItem(MotionEdits.IndexOf(d, key), Layer(d) with { Timing = new MotionKeyTiming(MarkerDetail.Normal, [.. moves]) }) };
        MotionKeyPlan PlanOf(MotionMarkerSet markers, TimelineDocument d) => MotionKeyPlans.Resolve(markers, Layer(d).Timing!, Layer(d).Keys);
        var (turn, tilt, endTurn) = (T(Vector3.Zero, Q(Vector3.UnitZ, 20)), T(Vector3.Zero, Q(Vector3.UnitX, 15)), T(Vector3.Zero, Q(Vector3.UnitY, 10)));

        // Key pose 80 dragged to 90 with a value there, and values at both ends: a cut of the end keeps them inside the clip.
        var markers80 = Found(100, [0, 20, 50, 80, 100], [0, 49, 100], 0, 50, 80, 100);
        var late = MotionEdits.SetKey(MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 80, 90)), key, 90, B1, turn), key, 0, B1, endTurn), key, 100, B1, endTurn);
        var lateCut = CutEdits.RemoveRange(late, 85, 100, out _, PlanOf(markers80, late));
        check(PlanOf(markers80, late).KeyAt(B1, 90) is { Source: 80 } && lateCut.Length == 85 && Moves(lateCut).SequenceEqual([Move(null, 80, 84)]) &&
              At(lateCut, 84, B1) == turn && At(lateCut, 90, B1) == null && At(lateCut, 85, B1) == endTurn && At(lateCut, 0, B1) == endTurn &&
              Layer(lateCut) is { End: 85 } && Valid(lateCut), "motion keys at the ends: a change and its value cut past the end stay a frame before it");
        // Key pose 50 dragged to 20 with a value there and one at frame 0: a cut after it pulls it to frame 1, the end's value stays.
        var early = MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 50, 20)), key, 20, B1, turn), key, 0, B1, endTurn);
        var earlyCut = CutEdits.RemoveRange(early, 10, 40, out _, PlanOf(Markers(80), early));
        check(Moves(earlyCut).SequenceEqual([Move(null, 20, 1)]) && At(earlyCut, 1, B1) == turn && At(earlyCut, 0, B1) == endTurn && Valid(earlyCut),
            "motion keys at the ends: a change and its value cut before the start stay a frame after it, the first frame keeps its own");
        // The ends' values stay the ends' as frames go or come at the start.
        var startCut = CutEdits.RemoveRange(late, 0, 10, out _, PlanOf(markers80, late));
        var startIn = CutEdits.Ripple(late, 0, 10, out _, keys: PlanOf(markers80, late));
        check(At(startCut, 0, B1) == endTurn && At(startCut, 90, B1) == endTurn && At(startIn, 0, B1) == endTurn && At(startIn, 110, B1) == endTurn &&
              At(startIn, 10, B1) == null && Valid(startCut) && Valid(startIn), "motion keys at the ends: the first and last frames' values stay on them");

        // A repeat that copies keys onto a frame where a key stayed: one key there, the one that was there first.
        var dragged = MotionEdits.SetKey(MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 50, 70)), key, 70, B1, turn), key, 88, B1, turn), key, 10, B1, tilt);
        var copied = CutEdits.Repeat(dragged, 0, 60, 60, true, out _, PlanOf(Markers(80), dragged));
        check(copied.Length == 160 && Layer(copied).Keys.Count(k => k.Frame == 70) == 1 && At(copied, 70, B1) == turn && At(copied, 10, B1) == tilt && Valid(copied),
            "motion keys through a copying repeat: a copied key onto a kept one merges, the kept one's values win");

        // A found key with a value but no change of its own (B1 from 65, at 79) keeps its value through a cut beside it.
        var markers65 = Found(100, [0, 20, 50, 65, 100], [0, 49, 100], 0, 50, 100);
        var valuedFound = MotionEdits.SetKey(With(doc, Move(null, 50, 70)), key, 79, B1, turn);
        var foundCut = CutEdits.RemoveRange(valuedFound, 55, 60, out _, PlanOf(markers65, valuedFound));
        var foundPlan = PlanOf(Found(95, [0, 20, 50, 60, 95], [0, 49, 95], 0, 50, 95), foundCut);
        check(PlanOf(markers65, valuedFound).KeyAt(B1, 79) is { Source: 65, Found: true } && Moves(foundCut).SequenceEqual([Move(null, 50, 70), Move(B1, 60, 74, MotionKeyChange.Pinned)]) &&
              At(foundCut, 74, B1) == turn && Frames(foundPlan, B1).SequenceEqual([0, 28, 70, 74, 95]) && foundPlan.KeyAt(B1, 74) is { Source: 60, Found: true } &&
              Valid(foundCut), "motion keys through cuts: a found key's value stays on its key, pinned where it was");

        // The same through a part stretch: part 2 (from 60) played twice as long.
        var parted = CutEdits.CutAt(valuedFound, 60);
        var partStretched = CutEdits.StretchPart(parted, 1, 40, out _, PlanOf(markers65, parted));
        var partPlan = PlanOf(Found(140, [0, 20, 50, 70, 140], [0, 49, 140], 0, 50, 140), partStretched);
        check(partStretched.Length == 140 && Moves(partStretched).SequenceEqual([Move(null, 50, 80), Move(B1, 70, 98, MotionKeyChange.Pinned)]) && At(partStretched, 98, B1) == turn &&
              Frames(partPlan, B1).SequenceEqual([0, 32, 80, 98, 140]) && partPlan.KeyAt(B1, 98) is { Source: 70, Found: true } && Valid(partStretched),
            "motion keys through a part stretch: a found key's value stays on its key, pinned where it was");
        var unplanned = CutEdits.StretchPart(parted, 1, 40, out var unplannedRemoved);
        check(ReferenceEquals(unplanned, parted) && unplannedRemoved.Refused == TimelineWindowViews.MotionKeysPending &&
              ReferenceEquals(TimelineEdits.SetLength(valuedFound, 150, true), valuedFound), "motion keys through a part stretch or a new length: refused without the plan");

        // Pins count as changes: none past the most.
        var full = MotionEdits.SetKey(With(doc, [Move(null, 50, 70), .. Enumerable.Range(0, MotionKeyTiming.MaxMoves - 1).Select(i => Move("j_pad", 1 + i * .01f, 0, MotionKeyChange.Deleted))]),
            key, 79, B1, turn);
        var fullCut = CutEdits.RemoveRange(full, 55, 60, out var fullRemoved, PlanOf(markers65, full));
        check(ReferenceEquals(fullCut, full) && fullRemoved.Refused == MotionKeyEdits.TooMany, "motion keys through cuts: refused when the pins pass the most changes");

        // The editor says why only when the Motion keys layer refused.
        var pending = new TimelineEditor(valuedFound);
        check(!pending.SetLength(150) && pending.LastNotice == TimelineWindowViews.MotionKeysPending && ReferenceEquals(pending.Document, valuedFound),
            "motion keys in the editor: a new length waits for the keys, and says so");
        var empty = new TimelineEditor(valuedFound);
        check(!empty.Repeat(0, 0, false) && empty.LastNotice == null, "motion keys in the editor: a repeat of nothing says nothing of the keys");
        var same = new TimelineEditor(valuedFound) { PlayOnLength = true };
        check(!same.SetLength(100) && same.LastNotice == null, "motion keys in the editor: playing on to the same length says nothing of the keys");
        var later = new TimelineEditor(valuedFound);
        var laterRefused = !later.RemoveRange(55, 60) && later.LastNotice == TimelineWindowViews.MotionKeysPending;
        later.Markers = markers65;
        check(laterRefused && later.RemoveRange(55, 60) && later.LastNotice == null, "motion keys in the editor: a cut that goes through clears the last refusal");

        // A pin changes nothing by itself: the plan is the same with it or without.
        var unpinnedPlan = PlanOf(markers65, valuedFound);
        var pinnedLayer = MotionKeyEdits.Pinned(Layer(valuedFound), unpinnedPlan, out _)!;
        var pinnedPlan = MotionKeyPlans.Resolve(markers65, pinnedLayer.Timing!, pinnedLayer.Keys);
        check(pinnedLayer.Timing!.Moves.SequenceEqual([Move(null, 50, 70), Move(B1, 65, 79, MotionKeyChange.Pinned)]) && pinnedPlan.Poses.SequenceEqual(unpinnedPlan.Poses) &&
              new[] { B1, B2 }.All(bone => pinnedPlan.Of(bone).SequenceEqual(unpinnedPlan.Of(bone)) && pinnedPlan.Smoothed(bone).SequenceEqual(unpinnedPlan.Smoothed(bone))),
            "pins: the plan is the same with a pin as without");
        // Deleting the key pose after the cut: the pinned key and its value follow as a found key's do, playing at its own source.
        var poseGone = MotionKeyEdits.Delete(foundCut, key, foundPlan, [new KeyPick(70)], out _);
        var poseGonePlan = PlanOf(Found(95, [0, 20, 50, 60, 95], [0, 49, 95], 0, 50, 95), poseGone);
        check(Moves(poseGone).All(m => m.Change != MotionKeyChange.Pinned) && Moves(poseGone).Contains(Move(null, 50, 0, MotionKeyChange.Deleted)) &&
              At(poseGone, 60, B1) == turn && At(poseGone, 74, B1) == null && poseGonePlan.KeyAt(B1, 60) is { Source: 60, Found: true } &&
              Frames(poseGonePlan, B1).SequenceEqual([0, 20, 60, 95]) && poseGonePlan.Smoothed(B1).SequenceEqual([(20f, 60f)]),
            "pins: a key pose's delete drops the pin, the key and its value follow as a found key's");
        // Dragging the key pose onto the pinned key: no marker is deleted.
        var onto94 = MotionKeyEdits.Retime(foundCut, key, foundPlan, [new KeyPick(70)], _ => 94, out _, out _);
        check(Moves(onto94).SequenceEqual([Move(null, 50, 94)]) && At(onto94, 74, B1) == null && At(onto94, 94, B1) == null &&
              Layer(onto94).Keys.All(k => !(k.Bones.TryGetValue(B1, out var v) && v == turn)),
            "pins: a key pose's drag drops the pin and deletes no marker; the key lands on the key pose and its value goes, as a found key's");
        // A key pose moved or deleted elsewhere leaves the pin, its key and its value where they are.
        var markers30 = Found(95, [0, 20, 30, 50, 60, 95], [0, 30, 49, 95], 0, 30, 50, 95);
        var plan30 = PlanOf(markers30, foundCut);
        var pose30Dragged = MotionKeyEdits.Retime(foundCut, key, plan30, [new KeyPick(30)], _ => 35, out _, out _);
        var pose30Gone = MotionKeyEdits.Delete(foundCut, key, plan30, [new KeyPick(30)], out _);
        check(plan30.KeyAt(B1, 74) is { Source: 60 } && new[] { pose30Dragged, pose30Gone }.All(d => Moves(d).Contains(Move(B1, 60, 74, MotionKeyChange.Pinned)) &&
                  At(d, 74, B1) == turn && PlanOf(markers30, d).KeyAt(B1, 74) is { Source: 60 }),
            "pins: a key pose moved or deleted away from a pinned key leaves it, and its value, where they are");
        // A bone drag elsewhere keeps the pin and its value; a drag of the pinned key itself makes it a move.
        var otherDragged = MotionKeyEdits.Retime(foundCut, key, foundPlan, [new KeyPick(28, B1)], _ => 30, out _, out _);
        var pinDragged = MotionKeyEdits.Retime(foundCut, key, foundPlan, [new KeyPick(74, B1)], _ => 80, out _, out _);
        check(Moves(otherDragged).Contains(Move(B1, 60, 74, MotionKeyChange.Pinned)) && At(otherDragged, 74, B1) == turn &&
              Moves(pinDragged).SequenceEqual([Move(null, 50, 70), Move(B1, 60, 80)]) && At(pinDragged, 80, B1) == turn,
            "pins: another key's drag keeps the pin, the pinned key's own drag replaces it with a move");
        // Posing the pinned key back to no change drops the pin.
        var reset = MotionKeyEdits.Keyed(foundCut, MotionEdits.SetKey(foundCut, key, 74, B1, T(Vector3.Zero)), foundPlan, out _);
        check(Moves(reset).SequenceEqual([Move(null, 50, 70)]), "pins: a pinned key posed back to no change is a found key again");

        // Two changes cut past the end land a frame apart, each with its value, in order; the same at the start.
        var crowdedEnd = MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 70, 88), Move(null, 80, 90)), key, 88, B1, turn), key, 90, B1, tilt);
        var crowdedEndCut = CutEdits.RemoveRange(crowdedEnd, 85, 100, out _, PlanOf(Found(100, [0, 50, 70, 80, 100], [0, 49, 100], 0, 50, 70, 80, 100), crowdedEnd));
        var crowdedStart = MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 30, 12), Move(null, 40, 14)), key, 12, B1, turn), key, 14, B1, tilt);
        var crowdedStartCut = CutEdits.RemoveRange(crowdedStart, 5, 25, out _, PlanOf(Found(100, [0, 30, 40, 50, 100], [0, 49, 100], 0, 30, 40, 50, 100), crowdedStart));
        check(Moves(crowdedEndCut).SequenceEqual([Move(null, 70, 83), Move(null, 80, 84)]) && At(crowdedEndCut, 83, B1) == turn && At(crowdedEndCut, 84, B1) == tilt &&
              Moves(crowdedStartCut).SequenceEqual([Move(null, 10, 1), Move(null, 20, 2)]) && At(crowdedStartCut, 1, B1) == turn && At(crowdedStartCut, 2, B1) == tilt &&
              Valid(crowdedEndCut) && Valid(crowdedStartCut), "motion keys at the ends: changes held off an end step inward, in order, values with them");
        // One change still inside the clip at its edge and one past it: both step inward in order, each pose's values on its own key.
        var edgeEnd = MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 70, 84), Move(null, 80, 90)), key, 84, B1, turn), key, 90, B1, tilt);
        var edgeEndCut = CutEdits.RemoveRange(edgeEnd, 85, 100, out _, PlanOf(Found(100, [0, 50, 70, 80, 100], [0, 49, 100], 0, 50, 70, 80, 100), edgeEnd));
        var edgeEndPlan = PlanOf(Found(85, [0, 50, 70, 80, 85], [0, 49, 85], 0, 50, 70, 80, 85), edgeEndCut);
        var edgeStart = MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(null, 30, 12), Move(null, 40, 21)), key, 12, B1, turn), key, 21, B1, tilt);
        var edgeStartCut = CutEdits.RemoveRange(edgeStart, 5, 25, out _, PlanOf(Found(100, [0, 30, 40, 50, 100], [0, 49, 100], 0, 30, 40, 50, 100), edgeStart));
        var edgeStartPlan = PlanOf(Found(80, [0, 10, 20, 30, 80], [0, 29, 80], 0, 10, 20, 30, 80), edgeStartCut);
        BoneTransform? OnPose(TimelineDocument d, MotionKeyPlan plan, float source) => plan.Poses.Single(p => p.Source == source) is var pose ? At(d, pose.Frame, B1) : null;
        check(Moves(edgeEndCut).SequenceEqual([Move(null, 70, 83), Move(null, 80, 84)]) && OnPose(edgeEndCut, edgeEndPlan, 70) == turn && OnPose(edgeEndCut, edgeEndPlan, 80) == tilt &&
              Moves(edgeStartCut).SequenceEqual([Move(null, 10, 1), Move(null, 20, 2)]) && OnPose(edgeStartCut, edgeStartPlan, 10) == turn && OnPose(edgeStartCut, edgeStartPlan, 20) == tilt &&
              Valid(edgeEndCut) && Valid(edgeStartCut), "motion keys at the ends: a change at the edge steps inward for one pushed past it, values stay with their key poses");
        // Keys of other bones landing together inside the clip share the frame: nothing steps, a key pose's value stays on it.
        const string b3 = "j_b3";
        var shared = new MotionMarkerSet(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 40, 100], [B2] = [0, 70, 100] },
            [new KeyPose(0, 2), new KeyPose(40, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);
        var together = MotionEdits.SetKey(MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(B2, 70, 51)), key, 40, B1, turn), key, 41, b3, tilt), key, 51, B2, endTurn);
        var togetherCut = CutEdits.RemoveRange(together, 55, 65, out _, PlanOf(shared, together));
        var apart = MotionEdits.SetKey(MotionEdits.SetKey(MotionEdits.SetKey(With(doc, Move(B2, 70, 45)), key, 40, B1, turn), key, 50, b3, tilt), key, 45, B2, endTurn);
        var apartIn = CutEdits.Ripple(apart, 60, 5, out _, keys: PlanOf(shared, apart));
        check(PlanOf(shared, together).KeyAt(B2, 51) is { Source: 70 } && Moves(togetherCut).SequenceEqual([Move(B2, 60, 41)]) && At(togetherCut, 40, B1) == turn &&
              At(togetherCut, 41, b3) == tilt && At(togetherCut, 41, B2) == endTurn && At(togetherCut, 39, B1) == null && Valid(togetherCut),
            "motion keys through cuts: keys of other bones landing on one frame share it, nothing steps");
        check(apartIn.Length == 105 && Moves(apartIn).SequenceEqual([Move(B2, 75, 50)]) && At(apartIn, 40, B1) == turn && At(apartIn, 50, b3) == tilt &&
              At(apartIn, 50, B2) == endTurn && Valid(apartIn), "motion keys through an insert: keys of other bones landing on one frame share it, nothing steps");

        // Use the clip's motion goes through without the plan: its sources were the other motion's.
        var replaced = TimelineEdits.SetLength(valuedFound with { Replacement = new MotionReplacement([4, 5, 6], "fixture-print", "fixture-hash", 150, "Walk", "Body", null, ReplacementKind.Blender) },
            150, false, keys: PlanOf(markers65, valuedFound));
        var dropped = TimelineEdits.DropReplacement(replaced, false);
        check(replaced.Length == 150 && dropped.Replacement == null && dropped.Length == 100 && Layer(dropped) is { End: 100 } && Valid(dropped),
            "motion keys: using the clip's motion again goes through while the keys are still being found");
    }

    /// <summary>Posing through the editor (<see cref="TimelineEditor.WithMotionKeys(TimelineDocument)"/>) keys the Motion keys layer as <see cref="MotionKeyEdits.Keyed"/> does.</summary>
    private static void Editor(Action<bool, string> check)
    {
        static MotionKeyMove Move(string? bone, float source, int frame, MotionKeyChange change = MotionKeyChange.Moved) => new(bone, source, frame, change);
        static BoneTransform Turn(float degrees) => T(Vector3.Zero, Q(Vector3.UnitZ, degrees));
        static MotionLayer Layer(TimelineEditor e) => MotionEdits.MotionKeysLayer(e.Document)!;
        static BoneTransform? At(TimelineEditor e, int frame, string bone) =>
            MotionEdits.KeyIndex(Layer(e), frame) is var i and >= 0 && Layer(e).Keys[i].Bones.TryGetValue(bone, out var v) ? v : null;
        var markers = Markers(80);

        var editor = new TimelineEditor(Empty(100)) { Markers = markers };
        check(editor.KeyPlan == null, "editor keys: no plan without the layer");
        editor.EditMotionKeys(0);
        var key = Layer(editor).Key;
        check(editor.KeyPlan is { } plan && Frames(plan, B2).SequenceEqual([0, 50, 100]), "editor keys: the layer's plan on the markers");

        // A drag between B2's keys: one added key, one undo step.
        var undo = editor.History.UndoCount;
        editor.BeginFieldEdit();
        foreach (var degrees in new[] { 10f, 20f, 30f })
            editor.Change(editor.WithMotionKeys(MotionEdits.SetKey(editor.Document, key, 30, B2, Turn(degrees))));
        editor.EndFieldEdit();
        check(Layer(editor).Timing!.Moves.SequenceEqual([Move(B2, 30, 30, MotionKeyChange.Added)]) && At(editor, 30, B2) == Turn(30) &&
              new[] { 0, 50, 100 }.All(f => At(editor, f, B2) is { } v && MotionKeyPlans.IsIdentity(v)) && editor.History.UndoCount == undo + 1 &&
              editor.KeyPlan!.KeyAt(B2, 30) is { Source: 30 }, "editor keys: a drag between keys adds the key once, in one undo step");
        editor.Commit(editor.WithMotionKeys(MotionEdits.SetKey(editor.Document, key, 40, B2, Turn(15))));
        check(Layer(editor).Timing!.Moves.SequenceEqual([Move(B2, 30, 30, MotionKeyChange.Added), Move(B2, 40, 40, MotionKeyChange.Added)]),
            "editor keys: a single write between keys adds its key");
        var from = editor.Document;
        var picked = editor.WithMotionKeys(from, MotionEdits.SetKey(from, key, 70, B2, Turn(15)));
        check(MotionEdits.Find(picked, key)!.Timing!.Moves[^1] == Move(B2, 70, 70, MotionKeyChange.Added), "editor keys: a write compared with the document it was made on");

        // No markers, or markers for another length or detail: the write passes as it is.
        var write = MotionEdits.SetKey(editor.Document, key, 70, B2, Turn(15));
        foreach (var other in new MotionMarkerSet?[] { null, new(markers.Bones, markers.Poses, 90, false, MarkerDetail.Normal),
                     new(markers.Bones, markers.Poses, 100, false, MarkerDetail.More) })
        {
            var unknown = new TimelineEditor(editor.Document) { Markers = other };
            check(unknown.KeyPlan == null && ReferenceEquals(unknown.WithMotionKeys(write), write) && ReferenceEquals(unknown.WithMotionKeys(unknown.Document, write), write),
                $"editor keys: a write passes as it is ({(other == null ? "no markers" : $"markers for {other.Length} frames at {other.Detail}")})");
        }

        // A step with no room for its key change is refused: the document stays where the steps before it left it.
        var full = editor.Document with { Motion = editor.Document.Motion.SetItem(MotionEdits.IndexOf(editor.Document, key), Layer(editor) with
            { Timing = Layer(editor).Timing! with { Moves = [.. Enumerable.Range(0, MotionKeyTiming.MaxMoves).Select(i => Move("j_pad", 1 + i * .01f, 0, MotionKeyChange.Deleted))] } }) };
        var crowded = new TimelineEditor(full) { Markers = markers };
        crowded.BeginFieldEdit();
        crowded.Change(crowded.WithMotionKeys(MotionEdits.SetKey(crowded.Document, key, 20, B1, Turn(25))));
        var stepped = crowded.Document;
        var refused = crowded.WithMotionKeys(MotionEdits.SetKey(crowded.Document, key, 60, B2, Turn(25)));
        var changed = crowded.Change(refused);
        crowded.EndFieldEdit();
        check(!ReferenceEquals(stepped, full) && ReferenceEquals(refused, stepped) && !changed && crowded.LastError == MotionKeyEdits.TooMany &&
              At(crowded, 20, B1) == Turn(25) && At(crowded, 60, B2) == null, "editor keys: a step with no room for its key change is refused, the steps before it stay");
        crowded.Commit(crowded.WithMotionKeys(MotionEdits.SetKey(crowded.Document, key, 20, B1, Turn(35))));
        check(crowded.LastError == null && At(crowded, 20, B1) == Turn(35), "editor keys: a later write that goes through clears the refusal");
        var single = new TimelineEditor(full) { Markers = markers };
        check(!single.Commit(single.WithMotionKeys(MotionEdits.SetKey(single.Document, key, 60, B2, Turn(25)))) && ReferenceEquals(single.Document, full) &&
              single.LastError == MotionKeyEdits.TooMany, "editor keys: a single write with no room is refused");

        // On a loop a drag at the first frame keeps the last frame with it, every step.
        var loop = new TimelineEditor(Empty(100)) { Markers = new MotionMarkerSet(markers.Bones, markers.Poses, 100, true, MarkerDetail.Normal) };
        loop.EditMotionKeys(0);
        loop.BeginFieldEdit();
        foreach (var degrees in new[] { 10f, 20f })
            loop.Change(loop.WithMotionKeys(MotionEdits.SetKey(loop.Document, Layer(loop).Key, 0, B1, Turn(degrees))));
        loop.EndFieldEdit();
        check(At(loop, 0, B1) == Turn(20) && At(loop, 100, B1) == Turn(20), "editor keys: on a loop a drag at the first frame moves the last with it");
    }

    /// <summary>The timeline's gestures on the Motion keys layer go through <see cref="MotionKeyEdits"/> with the editor's plan.</summary>
    private static void Gestures(Action<bool, string> check)
    {
        static MotionKeyMove Move(string? bone, float source, int frame, MotionKeyChange change = MotionKeyChange.Moved) => new(bone, source, frame, change);
        static MotionLayer Layer(TimelineEditor e) => MotionEdits.MotionKeysLayer(e.Document)!;
        static ImmutableArray<MotionKeyMove> Moves(TimelineEditor e) => Layer(e).Timing!.Moves;
        static TimelineEditor Fresh(MotionMarkerSet? markers)
        {
            var made = new TimelineEditor(Empty(100)) { Markers = markers, Snap = false };
            made.EditMotionKeys(0);
            return made;
        }
        static TimelineHit Pose(TimelineEditor e, int frame) => new(TimelinePart.LayerKey, frame, Layer: Layer(e).Key, KeyFrame: frame);
        static TimelineHit Bone(TimelineEditor e, int frame, string bone) => new(TimelinePart.BoneKey, frame, Layer: Layer(e).Key, KeyFrame: frame, Bone: bone);
        var markers = Markers(80);
        var turn = T(Vector3.Zero, Q(Vector3.UnitZ, 20));

        // A key pose without a value, dragged on the layer row: picked on the press, retimed in one undo step; the playhead stays.
        var editor = Fresh(markers);
        editor.Playhead = 50;
        var undo = editor.History.UndoCount;
        editor.Press(Pose(editor, 50));
        var pressed = editor.Gesture == TimelineGesture.LayerKey && editor.SelectedKey == 50 && editor.SelectedBone == null;
        editor.Drag(60);
        editor.Drag(70);
        var shown = editor.MotionKeyDrag;
        editor.Release();
        check(pressed && editor.History.UndoCount == undo + 1 && Moves(editor).SequenceEqual([Move(null, 50, 70)]) && editor.Playhead == 50 &&
              editor.SelectedKey == 70 && editor.SelectedKeys.SetEquals([new KeyPick(70)]) && editor.KeyPlan!.PoseAt(70) != null,
            "motion key gestures: a key pose's drag retimes it in one undo step and picks it where it lands; the playhead stays");
        check(shown is (70, 50, null) && editor.MotionKeyDrag == null, "motion key gestures: a drag tells where its key is and was, until released");
        check(editor.Undo() && MotionEdits.MotionKeysLayer(editor.Document) is { Timing.Moves.IsEmpty: true }, "motion key gestures: one undo takes the drag back");

        // Escape during the drag: back to the press's document and pick.
        var cancelled = Fresh(markers);
        var (cancelDoc, cancelUndo) = (cancelled.Document, cancelled.History.UndoCount);
        cancelled.Press(Pose(cancelled, 50));
        cancelled.Drag(70);
        var cancelMoved = !ReferenceEquals(cancelled.Document, cancelDoc);
        cancelled.Cancel();
        check(cancelMoved && ReferenceEquals(cancelled.Document, cancelDoc) && cancelled.History.UndoCount == cancelUndo && cancelled.SelectedKey == 50 &&
              cancelled.MotionKeyDrag == null && cancelled.Gesture == TimelineGesture.None, "motion key gestures: Escape during a drag puts the key pose back");

        // S scales the picked key pose about the playhead with the mouse, one undo step; while the keys are found it waits.
        var mouse = Fresh(markers);
        mouse.SelectLayer(Layer(mouse).Key, 50);
        mouse.Playhead = 0;
        var mouseUndo = mouse.History.UndoCount;
        var began = mouse.Key(TimelineKey.ScaleTiming);
        mouse.Drag(40);
        mouse.Drag(48);
        mouse.Release();
        var scaledTo = KeyTiming.Scaled(50, 0, KeyTiming.DragPercent(0, 40, 48, mouse.View.Scale));
        check(began && scaledTo != 50 && Moves(mouse).SequenceEqual([Move(null, 50, scaledTo)]) && mouse.SelectedKey == scaledTo && mouse.History.UndoCount == mouseUndo + 1,
            $"motion key gestures: S scales the picked key pose with the mouse (to {scaledTo})");
        var waiting = Fresh(null);
        waiting.SelectLayer(Layer(waiting).Key, 50);
        check(!waiting.Key(TimelineKey.ScaleTiming) && waiting.LastNotice == TimelineWindowViews.MotionKeysPending && waiting.Gesture == TimelineGesture.None,
            "motion key gestures: S waits for the keys, and says so");

        // One bone's key dragged on its row: only that bone retimes.
        var bone = Fresh(markers);
        bone.Press(Bone(bone, 80, B1));
        var bonePressed = bone.Gesture == TimelineGesture.BoneKey && bone.SelectedKey == 80 && bone.SelectedBone == B1;
        bone.Drag(95);
        var boneShown = bone.MotionKeyDrag;
        bone.Release();
        check(bonePressed && Moves(bone).SequenceEqual([Move(B1, 80, 95)]) && bone.SelectedKey == 95 && bone.SelectedBone == B1 &&
              Frames(bone.KeyPlan!, B2).SequenceEqual([0, 50, 100]) && boneShown is (95, 80, B1), "motion key gestures: a bone key's drag on its row retimes that bone alone");

        // Alt+Right on a picked key pose.
        var nudged = Fresh(markers);
        nudged.SelectLayer(Layer(nudged).Key, 50);
        var nudgePicked = nudged.SelectedKey == 50;
        check(nudgePicked && nudged.Key(TimelineKey.Right, alt: true) && Moves(nudged).SequenceEqual([Move(null, 50, 51)]) && nudged.SelectedKey == 51,
            "motion key gestures: Alt+Right nudges the picked key pose a frame");

        // Reverse timing: keys can't change order.
        var reversed = Fresh(markers);
        reversed.SelectLayer(Layer(reversed).Key, 50);
        var unreversed = reversed.Document;
        check(!reversed.ReverseTiming() && reversed.LastNotice != null && ReferenceEquals(reversed.Document, unreversed),
            "motion key gestures: Reverse timing changes nothing and says why");

        // Scale timing and Spread over retime the picks.
        var scaled = Fresh(markers);
        scaled.SelectLayer(Layer(scaled).Key, 50);
        scaled.Playhead = 0;
        check(scaled.ScaleTiming(120) && Moves(scaled).SequenceEqual([Move(null, 50, 60)]) && scaled.SelectedKey == 60,
            "motion key gestures: Scale timing retimes the picked key pose about the playhead");
        var spread = Fresh(markers);
        spread.SelectLayer(Layer(spread).Key, 20, B1);
        spread.Press(Bone(spread, 80, B1), ctrl: true);
        spread.Release();
        var spreadPicked = spread.SelectedKeys.SetEquals([new KeyPick(20, B1), new KeyPick(80, B1)]);
        check(spreadPicked && spread.SpreadKeys(40) && Moves(spread).SequenceEqual([Move(B1, 80, 60)]) && spread.SelectedKeys.SetEquals([new KeyPick(20, B1), new KeyPick(60, B1)]),
            "motion key gestures: Spread over retimes the picked bone keys");

        // Add key at the playhead, refused on a key pose.
        var added = Fresh(markers);
        added.Playhead = 30;
        var addUndo = added.History.UndoCount;
        check(added.AddMotionKey() && Moves(added).SequenceEqual([Move(null, 30, 30, MotionKeyChange.Added)]) && added.KeyPlan!.PoseAt(30) != null &&
              added.SelectedKey == 30 && added.History.UndoCount == addUndo + 1, "motion key gestures: Add key at the playhead adds a key pose there");
        added.Playhead = 50;
        check(!added.AddMotionKey() && added.LastError != null && added.History.UndoCount == addUndo + 1,
            "motion key gestures: Add key is refused on a key pose");

        // Duplicate keys at the playhead adds the copied key pose there.
        var duplicated = Fresh(markers);
        duplicated.SelectLayer(Layer(duplicated).Key, 50);
        duplicated.Playhead = 30;
        check(duplicated.DuplicateKeys() && Moves(duplicated).Contains(Move(null, 30, 30, MotionKeyChange.Added)) && duplicated.KeyPlan!.PoseAt(30) != null &&
              duplicated.SelectedKey == 30 && duplicated.KeyPlan!.PoseAt(50) is { Source: 50 } && !Moves(duplicated).Any(m => m.Bone == null && m.Source == 50),
            "motion key gestures: Duplicate keys adds the copied key pose at the playhead; the copied one stays where it was");

        // Copy keys and Paste keys at the playhead, called directly.
        var copied = Fresh(markers);
        copied.SelectLayer(Layer(copied).Key, 50);
        var copiedKeys = copied.CopyKeys();
        copied.Playhead = 30;
        check(copiedKeys && TimelineEditor.CanPasteKeys && copied.PasteKeys() && Moves(copied).Contains(Move(null, 30, 30, MotionKeyChange.Added)) &&
              copied.KeyPlan!.PoseAt(30) != null && copied.KeyPlan!.PoseAt(50) is { Source: 50 } && copied.SelectedKey == 30,
            "motion key gestures: Copy keys then Paste keys adds the copied key pose at the playhead");
        var fits = copied.LastNotice == null;
        var past = Fresh(markers);
        past.Press(Pose(past, 50));
        past.Release();
        past.Press(Pose(past, 100), true);
        past.Release();
        var pastCopied = past.CopyKeys();
        past.Playhead = 80;
        check(fits && pastCopied && past.PasteKeys() && past.KeyPlan!.PoseAt(80) != null && past.LastNotice != null,
            "motion key gestures: Paste keys says when a key pose didn't fit on the clip");

        // Delete: a picked key pose goes, the last is refused.
        var deleted = Fresh(markers);
        deleted.SelectLayer(Layer(deleted).Key, 50);
        check(deleted.Key(TimelineKey.Delete) && Moves(deleted).SequenceEqual([Move(null, 50, 0, MotionKeyChange.Deleted)]) && deleted.KeyPlan!.PoseAt(50) == null &&
              deleted.Document.Motion.Length == 1, "motion key gestures: Delete deletes the picked key pose");
        deleted.SelectLayer(Layer(deleted).Key, 100);
        var kept = deleted.Document;
        check(!deleted.Key(TimelineKey.Delete) && deleted.LastError != null && ReferenceEquals(deleted.Document, kept),
            "motion key gestures: Delete is refused for the last key pose");

        // The layer's bar, edges and fades don't drag: it covers the whole clip.
        var bar = Fresh(markers);
        var barUndo = bar.History.UndoCount;
        bar.Press(new TimelineHit(TimelinePart.LayerRight, 100, Layer: Layer(bar).Key));
        var barGesture = bar.Gesture;
        bar.Drag(80);
        bar.Release();
        bar.Press(new TimelineHit(TimelinePart.LayerBody, 40, Layer: Layer(bar).Key));
        var bodyGesture = bar.Gesture;
        bar.Drag(60);
        bar.Release();
        check(barGesture == TimelineGesture.Select && bodyGesture == TimelineGesture.Select && Layer(bar) is { Start: 0, End: 100 } && bar.History.UndoCount == barUndo,
            "motion key gestures: the layer's bar and edges start no drag");

        // While the keys are still found the gestures wait and say so.
        var pending = Fresh(null);
        var pendingDoc = pending.Document;
        pending.Press(Pose(pending, 50));
        var pendingPress = pending.Gesture == TimelineGesture.Select && pending.LastNotice == TimelineWindowViews.MotionKeysPending;
        pending.Drag(70);
        pending.Release();
        check(pendingPress && ReferenceEquals(pending.Document, pendingDoc), "motion key gestures: a key's drag waits for the keys, and says so");
        pending.Playhead = 30;
        check(!pending.AddMotionKey() && pending.LastNotice == TimelineWindowViews.MotionKeysPending && ReferenceEquals(pending.Document, pendingDoc),
            "motion key gestures: Add key waits for the keys, and says so");
        pending.SelectLayer(Layer(pending).Key, 50);
        check(!pending.Key(TimelineKey.Right, alt: true) && pending.LastNotice == TimelineWindowViews.MotionKeysPending && ReferenceEquals(pending.Document, pendingDoc),
            "motion key gestures: a nudge waits for the keys, and says so");
        // With keys picked, Delete, Ctrl+D, Copy keys and Paste keys wait too: none falls through to the whole layer.
        var pendingPicked = pending.SelectedKey == 50;
        var pendingDeleted = pending.Key(TimelineKey.Delete);
        var deleteNotice = pending.LastNotice;
        var pendingDuplicated = pending.Key(TimelineKey.Duplicate);
        var duplicateNotice = pending.LastNotice;
        var pendingCopied = pending.CopyKeys();
        var copyNotice = pending.LastNotice;
        var pendingPasted = pending.PasteKeys();
        check(pendingPicked && !pendingDeleted && deleteNotice == TimelineWindowViews.MotionKeysPending && !pendingDuplicated && duplicateNotice == deleteNotice &&
              !pendingCopied && copyNotice == deleteNotice && !pendingPasted && pending.LastNotice == deleteNotice && ReferenceEquals(pending.Document, pendingDoc) &&
              MotionEdits.MotionKeysLayer(pending.Document) != null && pending.Document.Motion.Length == 1,
            "motion key gestures: with keys picked, Delete, Ctrl+D, Copy and Paste wait for the keys, and the layer stays");

        // A drag held still doesn't retime again: the shown document stays the same instance.
        var still = Fresh(markers);
        still.Press(Pose(still, 50));
        still.Drag(70);
        var stillDoc = still.Document;
        still.Drag(70.2f);
        var stillSame = ReferenceEquals(still.Document, stillDoc);
        still.Release();
        check(stillSame && Moves(still).SequenceEqual([Move(null, 50, 70)]), "motion key gestures: a drag held on one frame doesn't retime again");

        // A drag step refused for too many changes: Escape clears the refusal; on release it stays only when the last step was refused.
        static TimelineEditor Full(MotionMarkerSet markers)
        {
            var made = Fresh(markers);
            var layer = Layer(made);
            made.Commit(made.Document with { Motion = made.Document.Motion.SetItem(MotionEdits.IndexOf(made.Document, layer.Key), layer with
                { Timing = layer.Timing! with { Moves = [.. Enumerable.Range(0, MotionKeyTiming.MaxMoves).Select(i => Move("j_pad", 1 + i * .01f, 0, MotionKeyChange.Deleted))] } }) });
            return made;
        }
        var escaped = Full(markers);
        escaped.Press(Pose(escaped, 50));
        escaped.Drag(70);
        var escapedRefused = escaped.LastError == MotionKeyEdits.TooMany;
        escaped.Cancel();
        check(escapedRefused && escaped.LastError == null, "motion key gestures: Escape after a refused drag step clears the refusal");
        var released = Full(markers);
        released.Press(Pose(released, 50));
        released.Drag(70);
        released.Release();
        var refusedKept = released.LastError == MotionKeyEdits.TooMany;
        released.Press(Pose(released, 50));
        released.Drag(70);
        released.Drag(50);
        released.Release();
        check(refusedKept && released.LastError == null, "motion key gestures: a release keeps the refusal only when the last step was refused");

        // Paste pose refused for too many changes says only that, not the bones it skipped.
        var crowdedPaste = Full(markers);
        BoneEditor.Paste(crowdedPaste, Layer(crowdedPaste).Key, Rig(), new PoseCopy(MotionLayerKind.Offset,
            [new PoseTarget(B2, MotionTransform.From(turn), false), new PoseTarget("j_missing", MotionTransform.From(turn), false)]), 30, false, null);
        check(crowdedPaste.LastError == MotionKeyEdits.TooMany && crowdedPaste.LastNotice == null && Moves(crowdedPaste).Length == MotionKeyTiming.MaxMoves,
            "motion key gestures: Paste pose refused for too many changes says only that");

        // On a loop the first and last key poses are one key: either picks both.
        var loop = Fresh(new MotionMarkerSet(markers.Bones, markers.Poses, 100, true, MarkerDetail.Normal));
        loop.Press(Pose(loop, 100));
        loop.Release();
        var both = loop.SelectedKeys.SetEquals([new KeyPick(0), new KeyPick(100)]) && loop.SelectedKey == 100;
        loop.SelectLayer(Layer(loop).Key, 0);
        check(both && loop.SelectedKeys.SetEquals([new KeyPick(0), new KeyPick(100)]) && loop.SelectedKey == 0, "motion key gestures: on a loop either end picks both");
        loop.Commit(loop.WithMotionKeys(MotionEdits.SetKey(loop.Document, Layer(loop).Key, 0, B1, turn)));
        loop.SelectLayer(Layer(loop).Key, 100);
        var end = Layer(loop).Keys.Single(key => key.Frame == 100);
        check(loop.SelectedKeys.Count == 2 && loop.EaseKeys(Layer(loop), end).Single().Frame == 100 && loop.SetKeyEase(Layer(loop), end, MotionInterpolation.Step) &&
              Layer(loop).Keys.Single(key => key.Frame == 0).Ease == null, "motion key gestures: an ease chosen on one end of a loop leaves the other end's");
        loop.SelectAll();
        check(loop.EaseKeys(Layer(loop), end).Select(key => key.Frame).SequenceEqual([0, 50, 100]), "motion key gestures: with every key pose picked it goes to all of them, both ends too");

        // A drag past a neighbour and back ends where one retime from the press puts it: each step starts from the press's document.
        var crossed = Fresh(markers);
        var crossedKey = Layer(crossed).Key;
        crossed.Press(Bone(crossed, 80, B1));
        crossed.Drag(85);
        crossed.Release();
        crossed.Commit(crossed.WithMotionKeys(MotionEdits.SetKey(crossed.Document, crossedKey, 50, B1, turn)));
        var (start, startPlan, crossUndo) = (crossed.Document, crossed.KeyPlan!, crossed.History.UndoCount);
        crossed.Press(Pose(crossed, 50));
        crossed.Drag(110);
        var overshot = Moves(crossed);
        crossed.Drag(80);
        crossed.Drag(60);
        crossed.Release();
        var direct = MotionEdits.Find(MotionKeyEdits.Retime(start, crossedKey, startPlan, [new KeyPick(50)], _ => 60, out _, out _), crossedKey)!;
        check(!overshot.Any(m => m.Bone == B1 && m.Change == MotionKeyChange.Moved) &&
              direct.Timing!.Moves.Any(m => m.Bone == B1 && m.Change == MotionKeyChange.Moved) && MotionEdits.Same(Layer(crossed), direct) &&
              crossed.History.UndoCount == crossUndo + 1, "motion key gestures: a drag past a neighbour and back ends as one retime from its start");

        // Paste pose in the Bones window keys the layer as posing does.
        var pasted = Fresh(markers);
        BoneEditor.Paste(pasted, Layer(pasted).Key, Rig(), new PoseCopy(MotionLayerKind.Offset, [new PoseTarget(B2, MotionTransform.From(turn), false)]), 30, false, null);
        check(Moves(pasted).SequenceEqual([Move(B2, 30, 30, MotionKeyChange.Added)]) && pasted.KeyPlan!.KeyAt(B2, 30) != null,
            "motion key gestures: Paste pose keys the layer through its plan");
    }

    private static TimelineDocument Empty(int length) => new(length, length, null, [], 1);

    private static MotionMarkerSet Set(ImmutableArray<int> b1, ImmutableArray<int> b2) => new(new Dictionary<string, ImmutableArray<int>> { [B1] = b1, [B2] = b2 },
        [new KeyPose(0, 2), new KeyPose(50, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);

    /// <summary>A 100 frame motion with key poses at 0, 50 and 100; b1 marks 0, 20, 50, <paramref name="late"/> and 100, b2 0, 49 and 100.</summary>
    private static MotionMarkerSet Markers(int late) => new(new Dictionary<string, ImmutableArray<int>> { [B1] = [0, 20, 50, late, 100], [B2] = [0, 49, 100] },
        [new KeyPose(0, 2), new KeyPose(50, 2), new KeyPose(100, 2)], 100, false, MarkerDetail.Normal);

    private static MotionKeyPlan Plan(MotionMarkerSet markers, params MotionKeyMove[] moves) => MotionKeyPlans.Resolve(markers, new MotionKeyTiming(MarkerDetail.Normal, [.. moves]), []);

    private static int[] Frames(MotionKeyPlan plan, string bone) => [.. plan.Of(bone).Select(k => k.Frame)];
}
