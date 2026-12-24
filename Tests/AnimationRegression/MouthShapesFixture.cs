using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The mouth shapes layer's play: the vector its keys blend to over time, Close and the bases played onto a pose, its side, its weight,
/// the payload's helpers, the checks a saved layer passes, and its edits in the Timeline.
/// </summary>
internal static class MouthShapesFixture
{
    private const int End = 60;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var rig = Rig();
        var bases = Bases();
        Recipes(check, rig, bases);
        Blend(check, rig, bases);
        Closing(check, rig, bases);
        Sides(check, rig, bases);
        ManyPoses(check, rig, bases);
        Weighting(check, rig, bases);
        Evaluator(check, rig, bases);
        Payload(check, rig, bases);
        Checks(check, reject, bases);
        Edits(check, bases);
        Frames(check, bases);
        Journal(check, rig, bases);
        Canvas(check, bases);
        Wiring(check, rig, bases);
        Evening(check, bases);
        Parts(check);
    }

    /// <summary>One <see cref="MotionMouths.MouthPlay"/> over many poses, as a bake uses it, plays each as a play of its own does, whatever it played before.</summary>
    private static void ManyPoses(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        float[][] vectors =
        [
            Recipe(MouthShape.A), Recipe(MouthShape.M), Recipe(MouthShape.O, 1.5f), new float[MouthRecipes.Parts], [.7f, .2f, .4f, 0, .3f, 0], Recipe(MouthShape.Oo), Recipe(MouthShape.M, .5f),
            Recipe(MouthShape.A),
        ];
        foreach (var side in new MotionSide?[] { null, MotionSide.Left, MotionSide.Right })
        {
            var many = new MotionMouths.MouthPlay(bases, side, rig, Index(rig));
            var same = true;
            foreach (var weight in new[] { 1, .4f, 1.5f, 0 })
                foreach (var vector in vectors)
                {
                    var (once, played) = (Opened(rig), Opened(rig));
                    MotionMouths.Play(once, vector, bases, side, rig, Index(rig), weight);
                    many.Play(played, vector, weight);
                    same &= once.SequenceEqual(played);
                    // Without Close and on both sides it is each base played by hand.
                    if (side == null && vector[MouthRecipes.Close] == 0)
                        same &= Played(Opened(rig), rig, bases, vector, weight).SequenceEqual(played);
                }
            check(same, $"many poses played one after another are each what one alone is ({(side is { } only ? only + " side" : "both sides")})");
        }
    }

    /// <summary>Open and Jaw from the lip at its widest and Scared: Scared's jaw when it turns the jaw, else the lip's own, never the corners twice.</summary>
    private static void Parts(Action<bool, string> check)
    {
        var turned = Change(Turn(Vector3.UnitX, 3), Vector3.Zero, Vector3.One);
        var corner = Change(Quaternion.Identity, new(0, -.001f, 0), Vector3.One);
        var lip = Changes(("j_f_ago", turned), ("j_f_dslip_l", corner), ("j_f_dslip_r", corner), ("j_f_ulip_a", turned));
        var scared = Changes(("j_f_ago", turned), ("j_f_dslip_l", corner), ("j_f_miken_l", turned));
        var (open, jaw) = MouthBaseParts.OpenAndJaw(lip, scared);
        check(open.Keys.Order().SequenceEqual(["j_f_dslip_l", "j_f_dslip_r", "j_f_ulip_a"]) && jaw.Keys.Order().SequenceEqual(["j_f_ago", "j_f_dslip_l"]),
            "Scared's jaw and corners make Jaw, the lip's mouth bones but the jaw make Open");
        foreach (var (name, without) in new[] { ("unread", Changes()), ("corners only", Changes(("j_f_dslip_l", corner))) })
        {
            (open, jaw) = MouthBaseParts.OpenAndJaw(lip, without);
            check(open.Keys.SequenceEqual(["j_f_ulip_a"]) && jaw.Keys.Order().SequenceEqual(["j_f_ago", "j_f_dslip_l", "j_f_dslip_r"]),
                $"Scared {name}: Jaw is the lip's own jaw and corners, Open leaves them to it");
        }
    }

    /// <summary>The jaw plays scaled so A parts the centre lips by the same gap on every face; faces it can't measure play as they are.</summary>
    private static void Evening(Action<bool, string> check, MouthBases bases)
    {
        var face = LipRig();
        MouthBases WithJaw(float degrees) => new(Changes(("j_f_ulip_01_l", Change(Turn(Vector3.UnitZ, 4), Vector3.Zero, Vector3.One))),
            Changes(("j_f_ago", Change(Turn(Vector3.UnitX, degrees), Vector3.Zero, Vector3.One))), Changes(), Changes(),
            Changes(("j_f_dlip_01_l", Change(Quaternion.Identity, new(0, .001f, 0), Vector3.One))));
        var weak = WithJaw(2);
        var strong = WithJaw(8);
        var (weakFactor, strongFactor) = (MouthEvening.Factor(weak, face), MouthEvening.Factor(strong, face));
        check(MouthEvening.Gap(weak, face, 1) < MouthEvening.TargetGap && MouthEvening.Gap(strong, face, 1) > MouthEvening.TargetGap &&
              MathF.Abs(MouthEvening.Gap(weak, face, weakFactor)!.Value - MouthEvening.TargetGap) < 1e-5f &&
              MathF.Abs(MouthEvening.Gap(strong, face, strongFactor)!.Value - MouthEvening.TargetGap) < 1e-5f && weakFactor > 1 && strongFactor < 1,
            "a weak and a strong jaw both open A to the target gap");
        check(MouthEvening.Factor(weak, face) == weakFactor && MouthEvening.Factor(weak with { }, face) == weakFactor,
            "the factor holds for the same bases and is worked out again for equal ones");

        var rest = Rest(face);
        var a = Mouth(weak, (10, MouthShape.A, 1));
        var evened = Recipe(MouthShape.A);
        evened[MouthRecipes.Jaw] *= weakFactor;
        check(Same(Direct(face, a, rest, 1, 10), Played(rest, face, weak, evened, 1)) &&
              !Same(Direct(face, a, rest, 1, 10), Played(rest, face, weak, Recipe(MouthShape.A), 1)),
            "the layer plays its stored Jaw at the face's factor, so a layer saved before evening opens evened");
        var m = Mouth(weak, (10, MouthShape.M, 1));
        check(Same(Direct(face, m, rest, 1, 10), Played(rest, face, weak, Recipe(MouthShape.M), 1)), "a shape without the jaw plays as it did");

        // A jaw that alone opens A several times past the gap, as a modded Scared does: about 4.5 times the strong one's turn past it.
        var huge = WithJaw(8 * strongFactor / .17f);
        var hugeFactor = MouthEvening.Factor(huge, face);
        check(hugeFactor > MouthEvening.MinScale && hugeFactor < .25f && MathF.Abs(MouthEvening.Gap(huge, face, hugeFactor)!.Value - MouthEvening.TargetGap) < 1e-5f,
            "a jaw over four times too strong still opens A to the target gap");
        check(MouthEvening.Factor(WithJaw(.2f), face) == MouthEvening.MaxScale, "a jaw too weak to reach the gap plays at the most");
        var wideOpen = WithJaw(2) with { Open = Changes(("j_f_dlip_01_l", Change(Quaternion.Identity, new(0, -.012f, 0), Vector3.One)),
            ("j_f_dlip_01_r", Change(Quaternion.Identity, new(0, -.012f, 0), Vector3.One))) };
        check(MouthEvening.Factor(wideOpen, face) == MouthEvening.MinScale, "a face whose lips alone pass the gap plays the jaw at the least");
        check(MouthEvening.Factor(bases, Rig()) == 1 && MouthEvening.Gap(bases, Rig(), 1) == null, "a face without the centre lip pairs plays as it is");
        check(MouthEvening.Factor(weak, Rig()) == 1 && MouthEvening.Factor(weak, face) == weakFactor && MouthEvening.Factor(weak, Rig()) == 1,
            "one bases on two skeletons keeps each skeleton's factor");
        check(MouthEvening.Factor(weak with { Jaw = Changes() }, face) == 1 && MouthEvening.Factor(WithJaw(.001f), face) == 1,
            "no jaw, or a jaw that barely parts the lips, plays as it is");
    }

    /// <summary>A face with both centre lip pairs: the upper ones on the face, the lower ones on the jaw, which turns about X to open.</summary>
    private static SkeletonDescription LipRig() => new("lip-rig", "lip-rig-fingerprint",
    [
        new("j_f_face", -1, 0, new BoneTransform(new Vector3(0, .06f, .01f), Quaternion.Identity, Vector3.One)),
        new("j_f_ago", 0, 0, new BoneTransform(new Vector3(0, -.05f, .02f), Quaternion.Identity, Vector3.One)),
        new("j_f_ulip_01_l", 0, 0, new BoneTransform(new Vector3(.005f, -.055f, .07f), Quaternion.Identity, Vector3.One)),
        new("j_f_ulip_01_r", 0, 0, new BoneTransform(new Vector3(-.005f, -.055f, .07f), Quaternion.Identity, Vector3.One)),
        new("j_f_dlip_01_l", 1, 0, new BoneTransform(new Vector3(.005f, -.01f, .05f), Quaternion.Identity, Vector3.One)),
        new("j_f_dlip_01_r", 1, 0, new BoneTransform(new Vector3(-.005f, -.01f, .05f), Quaternion.Identity, Vector3.One)),
    ], [], [], []);

    /// <summary>The Bones window: which bones show as changed, and no keyed frames on a path.</summary>
    private static void Wiring(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var layer = Layer(Mouth(bases, (10, MouthShape.A, 1), (20, MouthShape.M, 1)));
        check(PoseEdits.Changes(layer, "j_f_ago") && PoseEdits.Changes(layer, "j_f_ulip_01_l") && !PoseEdits.Changes(layer, "j_f_mayu_l") &&
              PoseEdits.Changes(layer, "j_f_bero_01", MotionMouths.Moved(layer, rig).ToHashSet(StringComparer.Ordinal)) &&
              !PoseEdits.Changes(layer, "j_f_bero_01"),
            "the Bones window marks the bones the bases move, and with the skeleton the mouth bones M closes");
        check(MotionPaths.KeyFrames(layer, "j_f_ago", 0).Count == 0 && BonePosing.StateOf("j_f_ago", layer, 10, null) == BoneState.Changed,
            "a mouth key is no bone key: the path marks no frame and the Bones window shows the bone as changed, not keyed");
    }

    /// <summary>The layer's keys on the canvas: chips that grab, select, drag, cancel and delete them, and a double-click that adds one.</summary>
    private static void Canvas(Action<bool, string> check, MouthBases bases)
    {
        var editor = new TimelineEditor(new TimelineDocument(120, 120, null, [], 1) with
        {
            Motion = [Layer(Mouth(bases, (20, MouthShape.A, 1), (40, MouthShape.M, 1))) with { End = 100 }],
        });
        editor.SetWidth(480);
        var geometry = new TimelineGeometry(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9, Layout: editor.Layout);
        var row = editor.Layout.LayerRow(0);
        TimelineHit Hit(float frame, float dy = 0) =>
            editor.HitTest(geometry, new Vector2(100 + editor.View.X(frame), geometry.RowTop(row) + geometry.RowHeight(row) / 2 + dy));
        int[] Frames() => [.. editor.Document.Motion[0].Mouth!.Keys.Select(key => key.Frame)];

        check(Hit(20) is { Part: TimelinePart.MouthKey, Layer: "m1", KeyFrame: 20 } && Hit(40, 6) is { Part: TimelinePart.MouthKey, KeyFrame: 40 } &&
              Hit(30) is { Part: TimelinePart.LayerBody, Layer: "m1" } && Hit(20, 0).OnLayer && !Hit(20).OnKey,
            "a chip grabs its key, a little above or below the middle too; the bar between chips is the layer's");

        var steps = editor.History.UndoCount;
        editor.Press(Hit(20));
        check(editor.SelectedLayer == "m1" && editor.SelectedMouthKey == 20 && editor.SelectedKey == null && editor.SelectedKeys.Count == 0 &&
              editor.Playhead == 20,
            "a press on a chip selects its layer and that key, picks no bone keys, and goes there");
        editor.Drag(25, alt: true);
        editor.Drag(27, alt: true);
        editor.Release();
        check(Frames().SequenceEqual([27, 40]) && editor.History.UndoCount == steps + 1 && editor.SelectedMouthKey == 27,
            "dragging a chip moves its key, one undo step, and keeps it selected");

        editor.Press(Hit(27));
        editor.Drag(30, alt: true);
        editor.Drag(40, alt: true);
        check(Frames().SequenceEqual([30, 40]) && editor.SelectedMouthKey == 30, "a chip dragged onto another key's frame stays where it last was");
        editor.Drag(130, alt: true);
        check(Frames().SequenceEqual([40, 100]) && editor.SelectedMouthKey == 100, "a chip dragged past the layer's end stops at it");
        editor.Cancel();
        check(Frames().SequenceEqual([27, 40]) && editor.SelectedMouthKey == 27 && editor.History.UndoCount == steps + 1,
            "Esc puts the key back and keeps it selected, with no undo step");

        check(editor.Key(TimelineKey.Delete) && Frames().SequenceEqual([40]) && editor.SelectedMouthKey == null && editor.SelectedLayer == "m1" &&
              editor.Document.Motion.Length == 1,
            "Delete takes the selected key out, not its layer");
        editor.Undo();
        check(Frames().SequenceEqual([27, 40]), "undo brings it back");

        check(editor.AddMouthKey(Hit(60), alt: true) && editor.Document.Motion[0].Mouth!.Keys[^1] == new MouthKey(60, MouthShape.A, 1) &&
              editor.SelectedMouthKey == 60 && editor.History.UndoCount == steps + 2,
            "a double-click on the bar adds an A key there, selected, one undo step");
        check(!editor.AddMouthKey(Hit(60), alt: true) && Frames().SequenceEqual([27, 40, 60]), "a double-click on a key's frame adds none");
        check(editor.DeleteMouthKey(Hit(60)) && Frames().SequenceEqual([27, 40]) && !editor.DeleteMouthKey(Hit(80)),
            "a right-click on a chip deletes its key; off the chips it deletes none");

        editor.Press(Hit(80));
        editor.Drag(90, alt: true);
        editor.Release();
        check(editor.Document.Motion[0] is { Start: 10, End: 110 } && Frames().SequenceEqual([37, 50]) && editor.SelectedMouthKey == null,
            "the bar still moves the layer, its keys with it");

        editor.Press(Hit(37));
        editor.Release();
        var nudgeSteps = editor.History.UndoCount;
        check(editor.SelectedMouthKey == 37 && editor.Key(TimelineKey.Right, shift: true, alt: true) &&
              editor.Document.Motion[0] is { Start: 10, End: 110 } && Frames().SequenceEqual([47, 50]) && editor.SelectedMouthKey == 47 &&
              editor.History.UndoCount == nudgeSteps + 1,
            "Alt+arrows with a chip selected move that key, not the layer, one undo step, and keep it selected");
        check(editor.Key(TimelineKey.Right, alt: true) && editor.Key(TimelineKey.Right, alt: true) && Frames().SequenceEqual([49, 50]) &&
              !editor.Key(TimelineKey.Right, alt: true) && Frames().SequenceEqual([49, 50]) && editor.SelectedMouthKey == 49,
            "a nudge onto another key's frame is refused");
        editor.Undo();
        check(Frames().SequenceEqual([48, 50]) && editor.Document.Motion[0] is { Start: 10, End: 110 }, "undo puts the nudged key back a step");

        // A read landing while edits are made fills in place: the steps stay, and an undo back to a step without bases fills again.
        var waiting = new TimelineEditor(new TimelineDocument(120, 120, null, [], 1) with { Motion = [Layer(Mouth(MouthBases.Empty)) with { End = 100 }] });
        waiting.SetWidth(480);
        var waitHit = waiting.HitTest(geometry, new Vector2(100 + waiting.View.X(30), geometry.RowTop(row) + geometry.RowHeight(row) / 2));
        waiting.AddMouthKey(waitHit, alt: true);
        var waitSteps = waiting.History.UndoCount;
        var read = Task.FromResult(new MouthShapesRead(bases, []));
        check(LayerPanel.FillMouths(waiting, false, () => read) && ReferenceEquals(waiting.Document.Motion[0].Mouth!.Bases, bases) &&
              waiting.History.UndoCount == waitSteps && !waiting.History.CanRedo,
            "a landed read fills a waiting layer with no undo step");
        waiting.Undo();
        check(MotionMouths.Waiting(waiting.Document.Motion[0].Mouth!) && waiting.History.CanRedo &&
              LayerPanel.FillMouths(waiting, false, () => read) && !MotionMouths.Waiting(waiting.Document.Motion[0].Mouth!) && waiting.History.CanRedo,
            "after an undo to a step without bases it fills again, and redo stays");
        check(waiting.Redo() && waiting.Document.Motion[0].Mouth!.Keys.Length == 1 && !MotionMouths.Waiting(waiting.Document.Motion[0].Mouth!),
            "redo brings the key back with its bases");

        editor.SetWeightEditing("m1", true);
        check(Hit(37).Part is TimelinePart.WeightLane or TimelinePart.WeightPoint, "while the weight is edited the chips can't be grabbed");
        editor.SetWeightEditing("m1", false);
    }

    /// <summary>Edit again reads the layer back from the journal: its keys and bases play as saved, with nothing read from the game.</summary>
    private static void Journal(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        // Each base padded to as many bones as a face's mouth has, and a key on every frame up to the most a layer holds.
        const int Bones = 40;
        var random = new Random(19);
        float Next(float most) => (float)(random.NextDouble() * 2 - 1) * most;
        ImmutableDictionary<string, ImmutableArray<float>> Padded(ImmutableDictionary<string, ImmutableArray<float>> changes, string name)
        {
            var padded = changes.ToBuilder();
            for (var i = 0; padded.Count < Bones; i++)
            {
                var q = Quaternion.Normalize(new Quaternion(Next(.1f), Next(.1f), Next(.1f), 1));
                padded[$"j_f_{name}_{i:00}"] = [q.X, q.Y, q.Z, q.W, Next(.005f), Next(.005f), Next(.005f), 1 + Next(.05f), 1 + Next(.05f), 1 + Next(.05f)];
            }
            return padded.ToImmutable();
        }
        var big = new MouthBases(Padded(bases.Open, "open"), bases.Jaw, Padded(bases.Round, "round"), Padded(bases.Wide, "wide"), Padded(bases.Press, "press"));
        var shapes = Enum.GetValues<MouthShape>();
        var mouth = MotionMouths.Default with
        {
            Keys = [.. Enumerable.Range(0, MotionMouths.MaxKeys).Select(f => new MouthKey(f, shapes[f % shapes.Length], .25f + f % 7 * .25f))],
            Blend = 6, Side = MotionSide.Right, Bases = big,
        };
        var layer = Layer(mouth) with { End = MotionMouths.MaxKeys - 1 };
        var temp = Path.Combine(Path.GetTempPath(), "ie-mouth-shapes-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/f0001/nonresident/smile.pap", "smile.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "smile", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Smile", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [layer]));
            var store = new AnimationJournalStore(temp);
            store.Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            MotionEvaluator.Validate(loaded);
            check(loaded is [{ Kind: MotionLayerKind.MouthShapes, Mouth: { } back }] && MotionMouths.Same(back, mouth),
                "a journal keeps a mouth layer's keys, blend, side and bases");

            // The rig's own bones play; the padded ones it lacks are skipped as on a face without them.
            var shorter = layer with { End = End, Mouth = mouth with { Keys = mouth.Keys[..(End + 1)] } };
            var played = Held(rig, Opened, End + 1);
            var saved = played.Clone();
            MotionEvaluator.Apply(saved, [shorter with { Mouth = loaded[0].Mouth! with { Keys = mouth.Keys[..(End + 1)] } }]);
            MotionEvaluator.Apply(played, [shorter]);
            check(Enumerable.Range(0, End + 1).All(f => Same(saved.Pose(f), played.Pose(f))) && !Same(saved.Pose(10), Held(rig, Opened, End + 1).Pose(10)),
                "the loaded mouth plays as the saved layer did");
        }
        finally { Directory.Delete(temp, true); }
    }

    /// <summary>The layer in the Timeline's edits: adding it, its key edits and their undo steps, Normalize, paste and fill.</summary>
    private static void Edits(Action<bool, string> check, MouthBases bases)
    {
        var face = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 300, 150);
        var added = MotionEdits.Add(face, MotionLayerKind.MouthShapes, 0, 120, out var key, out var error);
        var layer = MotionEdits.Find(added, key)!;
        check(error == null && layer is { Amount: 1, Components: PoseComponents.All, Start: 0, End: 120, Keys.IsEmpty: true } &&
              layer.Mouth == MotionMouths.Default && Valid(layer) &&
              MotionEdits.MaxAmount(MotionLayerKind.MouthShapes) == 2,
            "a new layer has no keys, a 4-frame blend and every part on; Strength goes to 200%");

        var one = MotionEdits.AddMouthKey(added, key, 30, out var addedAt);
        check(MotionEdits.Find(one, key)!.Mouth!.Keys is [{ Frame: 30, Shape: MouthShape.A, Amount: 1 }] && addedAt == 30 &&
              ReferenceEquals(MotionEdits.AddMouthKey(one, key, 30, out _), one) && ReferenceEquals(MotionEdits.AddMouthKey(one, "m99", 40, out _), one),
            "adding a key gives an A at 100%; a second on its frame is refused");
        var three = MotionEdits.AddMouthKey(MotionEdits.AddMouthKey(one, key, 10, out _), key, 500, out var endAt);
        check(KeyFrames(three, key).SequenceEqual([10, 30, 120]) && endAt == 120 && ReferenceEquals(MotionEdits.AddMouthKey(three, key, 900, out _), three),
            "keys go in frame order, a key added past the layer's end on its end, which it says");
        var shaped = MotionEdits.SetMouthKey(three, key, 30, MouthShape.O, 1.5f);
        check(MotionEdits.Find(shaped, key)!.Mouth!.Keys[1] is { Frame: 30, Shape: MouthShape.O, Amount: 1.5f } &&
              MotionEdits.Find(MotionEdits.SetMouthKey(three, key, 30, null, 5), key)!.Mouth!.Keys[1] is { Shape: MouthShape.A, Amount: MotionMouths.MaxAmount } &&
              MotionEdits.Find(MotionEdits.SetMouthKey(three, key, 30, MouthShape.M, null), key)!.Mouth!.Keys[1] is { Shape: MouthShape.M, Amount: 1 } &&
              MotionEdits.Find(MotionEdits.SetMouthKey(three, key, 30, null, -1), key)!.Mouth!.Keys[1] is { Amount: 0 },
            "a key's shape and Amount change, the Amount within 0 to 200%");
        check(ReferenceEquals(MotionEdits.SetMouthKey(shaped, key, 30, MouthShape.O, 1.5f), shaped) && ReferenceEquals(MotionEdits.SetMouthKey(three, key, 31, MouthShape.O, 1), three) &&
              ReferenceEquals(MotionEdits.SetMouthKey(three, key, 30, (MouthShape)9, float.NaN), three),
            "the same values, no key there, or a shape and Amount that aren't any change nothing");
        var moved = MotionEdits.MoveMouthKey(shaped, key, 10, 50, out var movedTo);
        check(KeyFrames(moved, key).SequenceEqual([30, 50, 120]) && movedTo == 50 && MotionEdits.Find(moved, key)!.Mouth!.Keys[0].Shape == MouthShape.O &&
              KeyFrames(MotionEdits.MoveMouthKey(shaped, key, 30, -20, out var startAt), key).SequenceEqual([0, 10, 120]) && startAt == 0,
            "a key moves past its neighbours in frame order, and stops at the layer's start, which it says");
        check(ReferenceEquals(MotionEdits.MoveMouthKey(shaped, key, 10, 30, out var stayed), shaped) && stayed == 10 &&
              ReferenceEquals(MotionEdits.MoveMouthKey(shaped, key, 10, 500, out _), shaped) &&
              ReferenceEquals(MotionEdits.MoveMouthKey(shaped, key, 11, 40, out _), shaped) && ReferenceEquals(MotionEdits.MoveMouthKey(shaped, key, 10, 10, out _), shaped),
            "a move onto another key, also past the layer's end onto the key there, is refused and stays put; no key or no move changes nothing");
        var deleted = MotionEdits.DeleteMouthKey(shaped, key, 30);
        check(KeyFrames(deleted, key).SequenceEqual([10, 120]) && ReferenceEquals(MotionEdits.DeleteMouthKey(deleted, key, 30), deleted),
            "Delete removes the key; again it changes nothing");
        var full = MotionEdits.Replace(added, layer with
        {
            End = 600, Mouth = layer.Mouth! with { Keys = [.. Enumerable.Range(0, MotionMouths.MaxKeys).Select(f => new MouthKey(f, MouthShape.E, 1))] },
        });
        check(MotionEdits.Find(full, key)!.Mouth!.Keys.Length == MotionMouths.MaxKeys && ReferenceEquals(MotionEdits.AddMouthKey(full, key, 550, out _), full),
            "a full layer takes no more keys");
        var still = MotionEdits.Add(TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 1, 150), MotionLayerKind.MouthShapes, 0, 150, out var stillKey, out _);
        var held = MotionEdits.AddMouthKey(still, stillKey, 40, out var heldAt);
        var kept = MotionEdits.Replace(still, MotionEdits.Find(still, stillKey)! with { Mouth = layer.Mouth! with { Keys = [new MouthKey(30, MouthShape.O, 1)] } });
        check(KeyFrames(held, stillKey).SequenceEqual([0]) && heldAt == 0 && ReferenceEquals(MotionEdits.AddMouthKey(held, stillKey, 80, out _), held) &&
              KeyFrames(MotionEdits.MoveMouthKey(kept, stillKey, 30, 60, out var broughtTo), stillKey).SequenceEqual([0]) && broughtTo == 0,
            "a still face holds one shape, so its mouth keys go on its first frame, added or moved");
        var offset = MotionEdits.Add(face, MotionLayerKind.Offset, 0, 120, out var offsetKey, out _);
        check(ReferenceEquals(MotionEdits.AddMouthKey(offset, offsetKey, 30, out _), offset) && MotionEdits.MouthKeyIndex(MotionEdits.Find(offset, offsetKey)!, 30) == -1,
            "a layer without mouth shapes takes no mouth key");
        check(new[] { one, three, shaped, moved, deleted, full }.All(doc => Valid(MotionEdits.Find(doc, key))), "every edit leaves a layer that passes its checks");

        var editor = new TimelineEditor(added);
        Func<TimelineDocument, TimelineDocument>[] steps =
        [
            doc => MotionEdits.AddMouthKey(doc, key, 30, out _), doc => MotionEdits.MoveMouthKey(doc, key, 30, 40, out _),
            doc => MotionEdits.SetMouthKey(doc, key, 40, MouthShape.Oo, .5f), doc => MotionEdits.DeleteMouthKey(doc, key, 40),
        ];
        var each = steps.Select((step, i) => editor.Commit(step(editor.Document)) && editor.History.UndoCount == i + 1).ToArray();
        var none = !editor.Commit(MotionEdits.DeleteMouthKey(editor.Document, key, 40)) && editor.History.UndoCount == steps.Length;
        editor.Undo();
        check(each.All(step => step) && none && MotionEdits.Find(editor.Document, key)!.Mouth!.Keys is [{ Frame: 40, Shape: MouthShape.Oo, Amount: .5f }],
            "each add, move, change or delete is one undo step; one that changes nothing makes none");

        var messy = layer with
        {
            Start = 20, End = 80,
            Mouth = MotionMouths.Default with
            {
                Blend = 40,
                Keys = [new(60, MouthShape.O, 1), new(10, MouthShape.A, 1), new(40, MouthShape.E, 3), new(5, MouthShape.Rest, 1), new(70, MouthShape.M, float.NaN),
                    new(60, MouthShape.Ee, -1), new(100, MouthShape.Oo, 1), new(90, MouthShape.A, 1)],
            },
        };
        var normal = MotionEdits.Find(MotionEdits.Replace(added, messy), key)!;
        check(normal.Mouth!.Keys.SequenceEqual(new MouthKey[]
              {
                  new(5, MouthShape.Rest, 1), new(10, MouthShape.A, 1), new(40, MouthShape.E, 2), new(60, MouthShape.Ee, 0), new(70, MouthShape.M, 1),
                  new(90, MouthShape.A, 1), new(100, MouthShape.Oo, 1),
              }) &&
              normal.Mouth.Blend == MotionMouths.MaxBlend && Valid(normal) &&
              MotionEdits.Find(MotionEdits.Replace(added, layer with { Mouth = MotionMouths.Default with { Blend = 0 } }), key)!.Mouth!.Blend == MotionMouths.MinBlend,
            "Normalize sorts the keys, one per frame (the later), keeps those outside the layer where they are, and Amount and Blend in range");

        var keyed = MotionEdits.Find(one, key)!;
        check(!ReferenceEquals(MotionEdits.Replace(one, keyed with { Mouth = keyed.Mouth! with { Blend = 6 } }), one) &&
              !ReferenceEquals(MotionEdits.Replace(one, keyed with { Mouth = keyed.Mouth! with { Keys = [new(30, MouthShape.O, 1)] } }), one) &&
              !ReferenceEquals(MotionEdits.Replace(one, keyed with { Mouth = keyed.Mouth! with { Bases = bases } }), one) &&
              ReferenceEquals(MotionEdits.Replace(one, keyed with { Mouth = keyed.Mouth! with { Keys = [new(30, MouthShape.A, 1)] } }), one) &&
              !MotionEdits.Same(keyed, keyed with { Mouth = null }),
            "a changed mouth is an edit; the same keys built again are none");
        check(ReferenceEquals(MotionEdits.SetKey(one, key, 30, "j_f_ago", new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One)), one),
            "a mouth shapes layer takes no bone keys");

        var source = Layer(Mouth(bases, (10, MouthShape.A, 1), (40, MouthShape.M, 1)));
        var onFace = MotionEdits.Paste(face, [source], End, out var created, out var faceError);
        check(faceError == null && created.Length == 1 && MotionEdits.Find(onFace, created[0]) is { Kind: MotionLayerKind.MouthShapes, Mouth: { } pasted } &&
              MotionMouths.Waiting(pasted) && pasted.Keys.SequenceEqual(source.Mouth!.Keys) && pasted.Blend == source.Mouth.Blend,
            "a face takes a pasted mouth shapes layer with its keys, its bases left to read for that face");
        var body = new TimelineDocument(150, 150, null, [], 1);
        var refused = MotionEdits.Paste(body, [source], End, out var bodyCreated, out var bodyError);
        var other = new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear);
        var mixed = MotionEdits.Paste(body, [source, other], End, out var mixedCreated, out var mixedError);
        var prop = body with { Prop = 1 };
        var propRefused = MotionEdits.Paste(prop, [source], End, out _, out var propError);
        check(ReferenceEquals(refused, body) && bodyCreated.IsEmpty && bodyError != null &&
              mixedError == null && mixedCreated.Length == 1 && mixed.Motion is [{ Kind: MotionLayerKind.Offset }] &&
              ReferenceEquals(propRefused, prop) && propError != null,
            "a body clip refuses a pasted mouth shapes layer and takes the others; a prop takes none");

        var filled = MotionEdits.FillMouths(onFace, bases);
        check(ReferenceEquals(MotionEdits.Find(filled, created[0])!.Mouth!.Bases, bases) && ReferenceEquals(MotionEdits.FillMouths(filled, bases), filled) &&
              ReferenceEquals(MotionEdits.FillMouths(onFace, MouthBases.Empty), onFace) && ReferenceEquals(MotionEdits.FillMouths(face, bases), face),
            "a waiting layer takes the bases read for its face; with nothing waiting, or nothing read, the document is the same");
    }

    /// <summary>Mouth key frames move wherever bone keys and weight points do: onto a face, with the layer bar, with cuts, stretches and pastes.</summary>
    private static void Frames(Action<bool, string> check, MouthBases bases)
    {
        var placed = Layer(Mouth(bases, (10, MouthShape.A, 1), (25, MouthShape.E, 1), (40, MouthShape.O, 1), (90, MouthShape.M, 1))) with { End = 120 };
        var faced = TimelineFace.ToFace([placed], 30).Single();
        check(faced is { Start: 0, End: 90 } && faced.Mouth!.Keys.SequenceEqual(new MouthKey[] { new(0, MouthShape.E, 1), new(10, MouthShape.O, 1), new(60, MouthShape.M, 1) }) &&
              Valid(faced),
            "on a face, keys move back by its start, the last key before it holding there");
        var onAnchor = TimelineFace.ToFace([Layer(Mouth(bases, (10, MouthShape.E, 1), (30, MouthShape.A, 1), (40, MouthShape.O, 1)))], 30).Single();
        check(onAnchor.Mouth!.Keys.SequenceEqual(new MouthKey[] { new(0, MouthShape.A, 1), new(10, MouthShape.O, 1) }), "a key on the face's start wins over the ones before it");

        var face = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 300, 150) with { Motion = [placed with { Mouth = Mouth(bases, (10, MouthShape.A, 1), (30, MouthShape.E, 1), (120, MouthShape.O, 1)) }] };
        check(MouthFrames(MotionEdits.Move(face, "m1", 15)).SequenceEqual([25, 45, 135]) && MotionEdits.Find(MotionEdits.Move(face, "m1", 15), "m1") is { Start: 15, End: 135 },
            "moving the layer bar moves its keys");
        check(MouthFrames(MotionEdits.Resize(face, "m1", false, -30)).SequenceEqual([10, 30, 120]) &&
              MouthFrames(MotionEdits.Resize(face, "m1", true, 40)).SequenceEqual([10, 30, 120]) &&
              Valid(MotionEdits.Find(MotionEdits.Resize(face, "m1", true, 40), "m1")),
            "resizing the layer bar leaves its keys where they are, as keys");
        var shrunk = MotionEdits.Resize(face, "m1", false, -80);
        var regrown = MotionEdits.Resize(shrunk, "m1", false, 80);
        check(MotionEdits.Find(shrunk, "m1") is { End: 40 } && MotionEdits.Find(regrown, "m1") is { End: 120 } &&
              MotionEdits.Find(regrown, "m1")!.Mouth!.Keys.SequenceEqual(MotionEdits.Find(face, "m1")!.Mouth!.Keys),
            "a layer shrunk past its keys and grown back still has them all");

        var whole = Layer(Mouth(bases, (10, MouthShape.A, 1), (100, MouthShape.E, 1), (140, MouthShape.O, 1))) with { End = 150 };
        check(MotionEdits.Fit(whole, 150, 60) is { Start: 0, End: 60, Mouth: { } fitted } && fitted.Keys.SequenceEqual(whole.Mouth!.Keys),
            "a layer fitted to a shorter clip keeps its keys where they are, as keys");

        // Cuts move mouth keys as they move a bone layer's keys.
        int[] frames = [10, 30, 35, 60, 90];
        var mouthLayer = Layer(Mouth(bases, [.. frames.Select(f => (f, MouthShape.A, 1f))])) with { End = 100 };
        var keysLayer = new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 100, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Keys: [.. frames.Select(f => new MotionKey(f, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_f_ago", new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One))))]);
        var clip = new TimelineDocument(100, 100, null, [], 1) { Motion = [mouthLayer, keysLayer] };
        static IEnumerable<int> BoneFrames(TimelineDocument doc) => MotionEdits.Find(doc, "m2")!.Keys.Select(k => k.Frame);
        var cut = CutEdits.RemoveRange(clip, 25, 50, out var removed);
        check(MouthFrames(cut).SequenceEqual([10, 35, 65]) && MouthFrames(cut).SequenceEqual(BoneFrames(cut)) && removed.Keys == 4 &&
              MotionEdits.Find(cut, "m1") is { Start: 0, End: 75 } && Valid(MotionEdits.Find(cut, "m1")),
            "a cut drops the mouth keys inside it and moves the later ones back, as it does keys, and counts them");
        var inserted = CutEdits.Ripple(clip, 50, 10, out _);
        check(MouthFrames(inserted).SequenceEqual([10, 30, 35, 70, 100]) && MouthFrames(inserted).SequenceEqual(BoneFrames(inserted)),
            "frames put in move the later mouth keys on, as they do keys");
        var ending = new TimelineDocument(100, 100, null, [], 1)
        {
            Motion = [Layer(Mouth(bases, (20, MouthShape.A, 1), (50, MouthShape.O, 1))) with { End = 50 }, keysLayer with { End = 50, Keys = [keysLayer.Keys[0] with { Frame = 20 }, keysLayer.Keys[0] with { Frame = 50 }] }],
        };
        var pushed = CutEdits.Ripple(ending, 50, 10, out _);
        check(MotionEdits.Find(pushed, "m1") is { End: 50, Mouth.Keys: [{ Frame: 20 }, { Frame: 60 }] } && MouthFrames(pushed).SequenceEqual(BoneFrames(pushed)),
            "a key on the end of a layer the frames put in don't grow moves out with them, as a key does");
        var stretched = CutEdits.StretchPart(clip, 0, 100, out _);
        check(MouthFrames(stretched).SequenceEqual([20, 60, 70, 120, 180]) && MouthFrames(stretched).SequenceEqual(BoneFrames(stretched)),
            "a stretch scales the mouth keys as it does keys");
        var close = clip with { Motion = [mouthLayer with { Mouth = Mouth(bases, (29, MouthShape.A, 1), (30, MouthShape.O, 1), (90, MouthShape.E, 1)) }] };
        var squeezed = CutEdits.StretchPart(close, 0, -50, out var merged);
        check(MotionEdits.Find(squeezed, "m1")!.Mouth!.Keys.SequenceEqual(new MouthKey[] { new(15, MouthShape.O, 1), new(45, MouthShape.E, 1) }) && merged.Keys == 1 &&
              Valid(MotionEdits.Find(squeezed, "m1")),
            "mouth keys a squeeze lands on one frame keep the later one, counted as merged");
    }

    private static IEnumerable<int> KeyFrames(TimelineDocument doc, string key) => MotionEdits.Find(doc, key)!.Mouth!.Keys.Select(k => k.Frame);

    private static IEnumerable<int> MouthFrames(TimelineDocument doc) => KeyFrames(doc, "m1");

    private static bool Valid(MotionLayer? layer) => layer != null && Passes(() => MotionEvaluator.Validate(layer));

    /// <summary>One key at a frame plays its recipe's bases there.</summary>
    private static void Recipes(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var rest = Rest(rig);
        check(Enum.GetValues<MouthShape>().All(shape => Same(Direct(rig, Mouth(bases, (10, shape, 1)), rest, 1, 10), Played(rest, rig, bases, Recipe(shape), 1))),
            "a key at 100% on the rest pose gives its recipe's bases");
        check(Same(Direct(rig, Mouth(bases, (10, MouthShape.O, 2)), rest, 1, 10), Played(rest, rig, bases, Recipe(MouthShape.O, 2), 1)) &&
              !Same(Direct(rig, Mouth(bases, (10, MouthShape.O, 2)), rest, 1, 10), Direct(rig, Mouth(bases, (10, MouthShape.O, 1)), rest, 1, 10)),
            "a key's Amount scales its recipe");
        var a = Direct(rig, Mouth(bases, (10, MouthShape.A, 1)), rest, 1, 10);
        check(Moved(rig, a, rest, "j_f_ago") && Moved(rig, a, rest, "j_f_ulip_01_l") && Moved(rig, a, rest, "j_f_dlip_01") &&
              !Moved(rig, a, rest, "j_f_mayu_l") && !Moved(rig, a, rest, "j_f_bero_01") && !Moved(rig, a, rest, "j_f_face"),
            "A opens the jaw and the lips and leaves the rest of the face");
        check(Same(Direct(rig, Mouth(bases, (10, MouthShape.Rest, 1)), rest, 1, 10), rest), "Rest changes nothing");
    }

    /// <summary>The mouth arrives at each key on its frame, easing over Blend frames before it, or over the gap when that is shorter.</summary>
    private static void Blend(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var a = Recipe(MouthShape.A);
        var o = Recipe(MouthShape.O);
        var zero = new float[MouthRecipes.Parts];
        var mouth = Mouth(bases, (20, MouthShape.A, 1), (30, MouthShape.O, 1));
        var half = AnimationPoseRules.SmoothStep(.5f);
        check(Near(MotionMouths.Vector(mouth, 0, 20), a) && Near(MotionMouths.Vector(mouth, 0, 30), o), "the mouth reaches each key on its frame");
        check(Near(MotionMouths.Vector(mouth, 0, 16), zero) && Near(MotionMouths.Vector(mouth, 0, 18), Scaled(a, half)) &&
              Near(MotionMouths.Vector(mouth, 0, 17), Scaled(a, AnimationPoseRules.SmoothStep(.25f))) && MotionMouths.Vector(mouth, 0, 16.5f)[MouthRecipes.Open] > 0,
            "the first key eases in from rest over the Blend frames before it, on a smoothstep");
        check(Near(MotionMouths.Vector(mouth, 0, 26), a) && Near(MotionMouths.Vector(mouth, 0, 28), Lerp(a, o, half)),
            "a later key eases from the previous key's shape");
        var rest = Rest(rig);
        check(Same(Direct(rig, mouth, rest, 1, 18), Played(rest, rig, bases, Scaled(a, half), 1)) &&
              Same(Direct(rig, mouth, rest, 1, 28), Played(rest, rig, bases, Lerp(a, o, half), 1)),
            "mid-blend the bases play at the blended amounts");

        var near = Mouth(bases, (10, MouthShape.A, 1), (12, MouthShape.E, 1));
        var e = Recipe(MouthShape.E);
        check(Near(MotionMouths.Vector(near, 0, 10), a) && Near(MotionMouths.Vector(near, 0, 11), Lerp(a, e, half)) && Near(MotionMouths.Vector(near, 0, 12), e),
            "a key closer than Blend to the previous one eases over the gap");
        var early = Mouth(bases, (7, MouthShape.A, 1));
        check(Near(MotionMouths.Vector(early, 5, 5), zero) && Near(MotionMouths.Vector(early, 5, 6), Scaled(a, half)) && Near(MotionMouths.Vector(early, 5, 7), a),
            "a first key closer than Blend to the layer's start eases from there");
        var atStart = Mouth(bases, (5, MouthShape.A, 1));
        check(Near(MotionMouths.Vector(atStart, 5, 4.5f), zero) && Near(MotionMouths.Vector(atStart, 5, 5), a) && Near(MotionMouths.Vector(atStart, 5, 5 - 5e-4f), a),
            "a key on the layer's start arrives at once, on a sample a hair before it too");
        var wide = mouth with { Blend = 8 };
        check(Near(MotionMouths.Vector(wide, 0, 12), zero) && Near(MotionMouths.Vector(wide, 0, 16), Scaled(a, half)) && Near(MotionMouths.Vector(wide, 0, 26), Lerp(a, o, half)),
            "Blend sets how early the ease starts");

        check(Near(MotionMouths.Vector(mouth, 0, 0), zero) && Same(Direct(rig, mouth, rest, 1, 10), rest), "before the first key the mouth is at rest");
        check(Near(MotionMouths.Vector(mouth, 0, 45), o) && Same(Direct(rig, mouth, rest, 1, 59), Direct(rig, mouth, rest, 1, 30)),
            "after the last key its shape holds");
        check(Near(MotionMouths.Vector(MotionMouths.Default, 0, 10), zero) && Near(MotionMouths.Vector(mouth, 0, float.NaN), zero), "no keys, or no frame, is rest");
    }

    /// <summary>M takes the mouth back to the face's rest over an opened mouth, then presses the lips; a vowel adds on top.</summary>
    private static void Closing(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var open = Opened(rig);
        var m = Mouth(bases, (10, MouthShape.M, 1));
        var closed = Direct(rig, m, open, 1, 10);
        MotionTransform[] expected = [.. rig.Bones.Select((bone, b) => LipSyncClip.IsMouth(bone.Name) ? MotionTransform.From(bone.Reference) : open[b])];
        foreach (var (bone, c) in bases.Press)
            expected[Index(rig)[bone]] = MotionExpressionMixes.ApplyDelta(expected[Index(rig)[bone]], c.AsSpan(), 1);
        check(Same(closed, expected), "M returns the mouth bones to their reference, then adds Press");
        var tongue = Index(rig)["j_f_bero_01"];
        check(Close(closed[tongue], MotionTransform.From(rig.Bones[tongue].Reference)) && !Close(open[tongue], closed[tongue]) &&
              Close(closed[Index(rig)["j_f_mayu_l"]], open[Index(rig)["j_f_mayu_l"]]) && Close(closed[0], open[0]),
            "M closes a mouth bone no base names, and leaves the brows and the face root");

        var halfway = Direct(rig, m, open, .5f, 10);
        MotionTransform[] halfExpected = [.. rig.Bones.Select((bone, b) => LipSyncClip.IsMouth(bone.Name) ? Toward(open[b], MotionTransform.From(bone.Reference), .5f) : open[b])];
        foreach (var (bone, c) in bases.Press)
            halfExpected[Index(rig)[bone]] = MotionExpressionMixes.ApplyDelta(halfExpected[Index(rig)[bone]], c.AsSpan(), .5f);
        check(Same(halfway, halfExpected), "at half weight M goes halfway to rest and presses half as much");
        var twice = Direct(rig, m, open, 2, 10);
        MotionTransform[] twiceExpected = [.. rig.Bones.Select((bone, b) => LipSyncClip.IsMouth(bone.Name) ? MotionTransform.From(bone.Reference) : open[b])];
        foreach (var (bone, c) in bases.Press)
            twiceExpected[Index(rig)[bone]] = MotionExpressionMixes.ApplyDelta(twiceExpected[Index(rig)[bone]], c.AsSpan(), 2);
        check(Same(twice, twiceExpected), "at 200% M closes no further than rest and presses twice as much");

        check(Same(Direct(rig, Mouth(bases, (10, MouthShape.A, 1)), open, 1, 10), Played(open, rig, bases, Recipe(MouthShape.A), 1)),
            "a vowel adds on top of the face's own mouth");
    }

    /// <summary>The side keeps the other side's bones as they are; middle bones always change.</summary>
    private static void Sides(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var rest = Rest(rig);
        var left = Direct(rig, Mouth(bases, (10, MouthShape.A, 1)) with { Side = MotionSide.Left }, rest, 1, 10);
        check(Moved(rig, left, rest, "j_f_ulip_01_l") && !Moved(rig, left, rest, "j_f_ulip_01_r") && Moved(rig, left, rest, "j_f_ago") &&
              Moved(rig, left, rest, "j_f_dlip_01"),
            "Left changes left and middle bones, not right ones");
        var open = Opened(rig);
        var right = Direct(rig, Mouth(bases, (10, MouthShape.M, 1)) with { Side = MotionSide.Right }, open, 1, 10);
        var index = Index(rig);
        check(Close(right[index["j_f_ulip_01_l"]], open[index["j_f_ulip_01_l"]]) && Close(right[index["j_f_ago"]], MotionTransform.From(rig.Bones[index["j_f_ago"]].Reference)) &&
              Close(right[index["j_f_ulip_01_r"]], MotionExpressionMixes.ApplyDelta(MotionTransform.From(rig.Bones[index["j_f_ulip_01_r"]].Reference), bases.Press["j_f_ulip_01_r"].AsSpan(), 1)),
            "Right closes and presses right and middle bones, and leaves left ones open");
    }

    /// <summary>Fades, weight points and Strength scale what the layer plays, through the evaluator as directly.</summary>
    private static void Weighting(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var mouth = Mouth(bases, (8, MouthShape.A, 1), (50, MouthShape.O, 1));
        var layer = Layer(mouth) with { FadeIn = 10, Amount = 1.5f, Weights = [new MotionWeight(40, .5f)] };
        var rest = Rest(rig);
        var faded = MotionEvaluator.Weight(layer, 8, End);
        check(faded is > 0 and < 1.5f && Same(Direct(rig, layer, rest, faded, 8), Played(rest, rig, bases, Recipe(MouthShape.A), faded)) &&
              !Same(Direct(rig, layer, rest, faded, 8), Played(rest, rig, bases, Recipe(MouthShape.A), 1.5f)),
            "a fade in scales the shapes");
        var pointed = MotionEvaluator.Weight(layer, 40, End);
        check(MathF.Abs(pointed - .75f) < 1e-5f && Same(Direct(rig, layer, rest, pointed, 40), Played(rest, rig, bases, Recipe(MouthShape.A), .75f)),
            "a weight point scales the shapes");
        check(MotionEvaluator.Weight(Layer(mouth) with { Amount = 2 }, 20, End) == 2 && !MotionEvaluator.BlendsAtMostFully(MotionLayerKind.MouthShapes),
            "Strength reaches 200%");

        var clip = Held(rig, bone => bone.Reference, End + 1);
        var baked = clip.Clone();
        MotionEvaluator.Apply(baked, [layer]);
        check(Enumerable.Range(0, End + 1).All(f => Same(baked.Pose(f), Direct(rig, layer, clip.Pose(f), MotionEvaluator.Weight(layer, f, End), f))),
            "the save plays the shapes at the layer's weight on every frame");
    }

    /// <summary>The layer through the evaluator over a clip and at one frame, and when it is active.</summary>
    private static void Evaluator(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var layer = Layer(Mouth(bases, (10, MouthShape.A, 1), (30, MouthShape.M, 1), (45, MouthShape.Oo, 1.5f))) with { FadeOut = 6 };
        var clip = Held(rig, Opened, End + 1);
        var baked = clip.Clone();
        MotionEvaluator.Apply(baked, [layer]);
        check(Enumerable.Range(0, End + 1).All(f => Same(baked.Pose(f), Direct(rig, layer, clip.Pose(f), MotionEvaluator.Weight(layer, f, End), f))),
            "a layer through the evaluator plays as MotionMouths.Apply does");
        check(Enumerable.Range(0, End + 1).All(f => Same(MotionEvaluator.ApplyAt(rig, clip.Pose(f), [layer], f, 0, End), baked.Pose(f))),
            "the pose at a frame is the save's");
        var tongue = Index(rig)["j_f_bero_01"];
        check(Close(baked.Pose(30)[tongue], MotionTransform.From(rig.Bones[tongue].Reference)) &&
              Close(MotionEvaluator.ApplyAt(rig, clip.Pose(30), [layer], 30, 0, End)[tongue], MotionTransform.From(rig.Bones[tongue].Reference)),
            "the save and the pose at a frame both close a mouth bone no base names");
        var late = Layer(Mouth(bases, (12, MouthShape.A, 1), (40, MouthShape.M, 1))) with { Start = 12 };
        var lateBaked = clip.Clone();
        MotionEvaluator.Apply(lateBaked, [late]);
        check(Enumerable.Range(0, End + 1).All(f => Same(lateBaked.Pose(f), MotionEvaluator.ApplyAt(rig, clip.Pose(f), [late], f, 0, End))) &&
              Same(lateBaked.Pose(12), Played(clip.Pose(12), rig, bases, Recipe(MouthShape.A), 1)) && Same(lateBaked.Pose(11), clip.Pose(11)),
            "a key on a later layer's start plays on its frame, in the save as at a frame");

        var waiting = layer with { Mouth = layer.Mouth! with { Bases = MouthBases.Empty } };
        var unplayed = clip.Clone();
        MotionEvaluator.Apply(unplayed, [waiting]);
        check(MotionEvaluator.Active(layer) && !MotionEvaluator.Active(waiting) && Enumerable.Range(0, End + 1).All(f => Same(unplayed.Pose(f), clip.Pose(f))) &&
              Same(Direct(rig, waiting, clip.Pose(30), 1, 30), clip.Pose(30)),
            "a layer waiting for its bases plays nothing, M included");
        check(!MotionEvaluator.Active(layer with { Amount = 0 }) && !MotionEvaluator.Active(layer with { Mouth = MotionMouths.Default }) &&
              !MotionEvaluator.Active(layer with { Mouth = Mouth(bases, (10, MouthShape.Rest, 1)) }) &&
              !MotionEvaluator.Active(layer with { Mouth = Mouth(bases, (10, MouthShape.A, 0)) }) &&
              !MotionEvaluator.Active(layer with { Components = PoseComponents.None }) && !MotionEvaluator.Active(layer with { Mouth = null }) &&
              MotionEvaluator.Active(layer with { Mouth = Mouth(bases with { Press = MouthBases.Empty.Press }, (10, MouthShape.M, 1)) }),
            "no keys, only Rest, Amount 0, Strength 0 or nothing ticked does nothing; M closes without Press");
    }

    /// <summary>The payload's compare, paste, fill and moved bones.</summary>
    private static void Payload(Action<bool, string> check, SkeletonDescription rig, MouthBases bases)
    {
        var mouth = Mouth(bases, (10, MouthShape.A, 1), (20, MouthShape.M, .5f));
        static ImmutableDictionary<string, ImmutableArray<float>> Copy(ImmutableDictionary<string, ImmutableArray<float>> changes) =>
            changes.ToImmutableDictionary(pair => pair.Key, pair => ImmutableArray.Create(pair.Value.ToArray()), StringComparer.Ordinal);
        var rebuilt = mouth with
        {
            Keys = [.. mouth.Keys.Select(key => key with { })],
            Bases = new(Copy(bases.Open), Copy(bases.Jaw), Copy(bases.Round), Copy(bases.Wide), Copy(bases.Press)),
        };
        check(MotionMouths.Same(mouth, rebuilt) && MotionMouths.Same(null, null) && !MotionMouths.Same(mouth, null) &&
              !MotionMouths.Same(mouth, mouth with { Blend = 5 }) && !MotionMouths.Same(mouth, mouth with { Side = MotionSide.Left }) &&
              !MotionMouths.Same(mouth, mouth with { Keys = mouth.Keys.SetItem(1, mouth.Keys[1] with { Shape = MouthShape.O }) }) &&
              !MotionMouths.Same(mouth, mouth with { Bases = bases with { Wide = bases.Round } }),
            "mouths compare by value");

        var unread = MotionMouths.Unread(mouth);
        check(MotionMouths.Waiting(unread) && !MotionMouths.Waiting(mouth) && unread.Keys == mouth.Keys && unread.Blend == mouth.Blend &&
              ReferenceEquals(MotionMouths.Unread(unread), unread) && MotionMouths.Waiting(MotionMouths.Default),
            "a pasted mouth keeps its keys and waits for its face's bases");
        check(ReferenceEquals(MotionMouths.Fill(unread, bases).Bases, bases) && ReferenceEquals(MotionMouths.Fill(mouth, Bases()), mouth) &&
              ReferenceEquals(MotionMouths.Fill(unread, MouthBases.Empty), unread),
            "a waiting mouth takes the bases read for its face; one with bases, or a read with none, is left as it is");
        check(!MotionMouths.Waiting(mouth with { Bases = bases with { Press = MouthBases.Empty.Press } }), "a face missing one base doesn't wait");

        var vowels = Layer(Mouth(bases, (10, MouthShape.A, 1)));
        check(MotionMouths.Moved(vowels).Order(StringComparer.Ordinal).SequenceEqual(["j_f_ago", "j_f_dlip_01", "j_f_ulip_01_l", "j_f_ulip_01_r"]) &&
              MotionMouths.Moved(vowels, rig).Order(StringComparer.Ordinal).SequenceEqual(MotionMouths.Moved(vowels).Order(StringComparer.Ordinal)),
            "a layer's bases move the bones of the bases its keys use");
        var closing = Layer(Mouth(bases, (10, MouthShape.M, 1)));
        check(MotionMouths.Moved(closing, rig).Order(StringComparer.Ordinal).SequenceEqual(["j_f_ago", "j_f_bero_01", "j_f_dlip_01", "j_f_ulip_01_l", "j_f_ulip_01_r"]) &&
              MotionMouths.Moved(closing with { Mouth = closing.Mouth! with { Side = MotionSide.Left } }, rig).Order(StringComparer.Ordinal)
                  .SequenceEqual(["j_f_ago", "j_f_bero_01", "j_f_dlip_01", "j_f_ulip_01_l"]) &&
              !MotionMouths.Moved(Layer(Mouth(bases, (10, MouthShape.Rest, 1))), rig).Any() && !MotionMouths.Moved(Layer(MotionMouths.Unread(closing.Mouth!)), rig).Any() &&
              !MotionMouths.Moved(vowels with { Mouth = null }, rig).Any(),
            "on a skeleton, M moves every mouth bone its side allows");
    }

    /// <summary>The checks a saved mouth passes before it plays, and the layer's kind and payload.</summary>
    private static void Checks(Action<bool, string> check, Action<Action, string> reject, MouthBases bases)
    {
        var mouth = Mouth(bases, (10, MouthShape.A, 1), (20, MouthShape.M, 2)) with { Side = MotionSide.Right };
        check(Passes(() => MotionMouths.Validate(MotionMouths.Default, "Mouth")) && Passes(() => MotionMouths.Validate(mouth, "Mouth")) &&
              Passes(() => MotionMouths.Validate(mouth with { Keys = [.. Enumerable.Range(0, MotionMouths.MaxKeys).Select(f => new MouthKey(f, MouthShape.E, 1))] }, "Mouth")) &&
              Passes(() => MotionMouths.Validate(mouth with { Blend = 1 }, "Mouth")) && Passes(() => MotionMouths.Validate(mouth with { Blend = 12 }, "Mouth")),
            "a readable mouth passes its checks");
        check(MotionMouths.Default is { Keys.IsEmpty: true, Blend: 4, Side: null } && MotionMouths.Waiting(MotionMouths.Default), "a new mouth has no keys, a 4-frame blend and both sides");
        reject(() => MotionMouths.Validate(mouth with { Keys = [new(10, MouthShape.A, 1), new(10, MouthShape.E, 1)] }, "Mouth"), "two keys on one frame are refused");
        reject(() => MotionMouths.Validate(mouth with { Keys = [new(20, MouthShape.A, 1), new(10, MouthShape.E, 1)] }, "Mouth"), "keys out of order are refused");
        reject(() => MotionMouths.Validate(mouth with { Keys = [new(10, (MouthShape)7, 1)] }, "Mouth"), "a shape that isn't defined is refused");
        reject(() => MotionMouths.Validate(mouth with { Keys = [new(-1, MouthShape.A, 1)] }, "Mouth"), "a key before frame 0 is refused");
        reject(() => MotionMouths.Validate(mouth with { Keys = [new(TimelineDocument.MaxFrames + 1, MouthShape.A, 1)] }, "Mouth"), "a key past the last frame a document has is refused");
        foreach (var amount in new[] { float.NaN, float.PositiveInfinity, -.1f, 2.01f })
            reject(() => MotionMouths.Validate(mouth with { Keys = [new(10, MouthShape.A, amount)] }, "Mouth"), $"an Amount of {amount} is refused");
        foreach (var blend in new[] { 0, 13, -4 })
            reject(() => MotionMouths.Validate(mouth with { Blend = blend }, "Mouth"), $"a Blend of {blend} is refused");
        reject(() => MotionMouths.Validate(mouth with { Keys = [.. Enumerable.Range(0, MotionMouths.MaxKeys + 1).Select(f => new MouthKey(f, MouthShape.E, 1))] }, "Mouth"),
            "more keys than a layer holds are refused");
        reject(() => MotionMouths.Validate(mouth with { Side = (MotionSide)5 }, "Mouth"), "an unknown side is refused");
        reject(() => MotionMouths.Validate(mouth with { Keys = [null!] }, "Mouth"), "a missing key is refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = null! }, "Mouth"), "missing bases are refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = bases with { Round = null! } }, "Mouth"), "a missing base is refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = bases with { Jaw = bases.Jaw.SetItem("j_f_ago", [0, 0, 0, 1, 0, 0, 0, 1, 1]) } }, "Mouth"),
            "a change without ten values is refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = bases with { Open = bases.Open.SetItem("j_f_dlip_01", [0, 0, 0, 1, float.NaN, 0, 0, 1, 1, 1]) } }, "Mouth"),
            "a change that isn't a number is refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = bases with { Press = bases.Press.SetItem("j_f_dlip_01", [0, 0, 0, 1, 0, 0, 0, 1, 0, 1]) } }, "Mouth"),
            "a change scaling by 0 is refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = bases with { Wide = bases.Wide.SetItem("j_f_dlip_01", [0, 0, 0, 0, 0, 0, 0, 1, 1, 1]) } }, "Mouth"),
            "a change without a turn is refused");
        reject(() => MotionMouths.Validate(mouth with { Bases = bases with { Wide = bases.Wide.SetItem("", [0, 0, 0, 1, 0, 0, 0, 1, 1, 1]) } }, "Mouth"),
            "a change on a bone without a name is refused");

        var layer = Layer(mouth);
        check(Passes(() => MotionEvaluator.Validate(layer)) && Passes(() => MotionEvaluator.Validate(layer with { Amount = 2 })) &&
              Passes(() => MotionEvaluator.Validate(Layer(MotionMouths.Default))),
            "a mouth shapes layer passes the layer checks, at 200% too");
        reject(() => MotionEvaluator.Validate(layer with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty)] }), "a mouth shapes layer has no bone keys");
        reject(() => MotionEvaluator.Validate(layer with { Mouth = mouth with { Blend = 0 } }), "the layer checks refuse an unreadable mouth");
        var pose = new MotionLayer("p1", MotionLayerKind.Pose, "Pose 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Mouth: mouth);
        reject(() => MotionEvaluator.Validate(pose), "a pose layer can't have mouth shapes");
        reject(() => MotionEvaluator.Validate(layer with { Mouth = null }), "a mouth shapes layer without its mouth is refused");
        reject(() => MotionEvaluator.Validate(layer with { Kind = Enum.GetValues<MotionLayerKind>().Max() + 1 }),
            "a kind number this build doesn't know (as an older build reads 19) can't be read");
        check((byte)MotionLayerKind.MouthShapes == 19 && Layer(mouth).Mouth == mouth &&
              new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear).Mouth == null &&
              (byte)MouthShape.Rest == 0 && (byte)MouthShape.M == 6,
            "a mouth shapes layer is kind 19 and carries its mouth; shapes save as numbers");
    }

    private static bool Passes(Action action)
    {
        try { action(); return true; }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>
    /// A face: its root, the jaw (turned at rest), both upper lips, a lower lip in the middle, the tongue (in no base) and a brow.
    /// </summary>
    private static SkeletonDescription Rig() => new("mouth-rig", "mouth-rig-fingerprint",
    [
        new("j_f_face", -1, 0, new BoneTransform(new Vector3(0, .06f, .01f), Quaternion.Identity, Vector3.One)),
        new("j_f_ago", 0, 0, new BoneTransform(new Vector3(.004f, -.05f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(30)), Vector3.One)),
        new("j_f_ulip_01_l", 0, 0, new BoneTransform(new Vector3(.01f, -.03f, .04f), Quaternion.Identity, Vector3.One)),
        new("j_f_ulip_01_r", 0, 0, new BoneTransform(new Vector3(-.01f, -.03f, .04f), Quaternion.Identity, Vector3.One)),
        new("j_f_dlip_01", 1, 0, new BoneTransform(new Vector3(0, -.01f, .03f), Quaternion.Identity, Vector3.One)),
        new("j_f_bero_01", 1, 0, new BoneTransform(new Vector3(0, .005f, .01f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(-10)), Vector3.One)),
        new("j_f_mayu_l", 0, 0, new BoneTransform(new Vector3(.02f, .04f, .05f), Quaternion.Identity, Vector3.One)),
    ], [], [], []);

    /// <summary>Stand-in bases: Open turns the upper lips and drops the lower one, Jaw turns the jaw, Round narrows, Wide widens, Press closes the lips.</summary>
    private static MouthBases Bases()
    {
        var none = Vector3.Zero;
        return new(
            Changes(("j_f_ulip_01_l", Change(Turn(Vector3.UnitZ, 10), none, Vector3.One)), ("j_f_ulip_01_r", Change(Turn(Vector3.UnitZ, -10), none, Vector3.One)),
                ("j_f_dlip_01", Change(Quaternion.Identity, new(0, -.002f, 0), Vector3.One))),
            Changes(("j_f_ago", Change(Turn(Vector3.UnitX, 20), new(0, -.004f, .002f), Vector3.One))),
            Changes(("j_f_ulip_01_l", Change(Turn(Vector3.UnitY, 5), new(-.002f, 0, .001f), new(.95f, 1, 1))),
                ("j_f_ulip_01_r", Change(Turn(Vector3.UnitY, -5), new(.002f, 0, .001f), new(.95f, 1, 1)))),
            Changes(("j_f_ulip_01_l", Change(Quaternion.Identity, new(.003f, 0, 0), Vector3.One)), ("j_f_ulip_01_r", Change(Quaternion.Identity, new(-.003f, 0, 0), Vector3.One))),
            Changes(("j_f_ulip_01_l", Change(Quaternion.Identity, new(0, -.001f, 0), Vector3.One)), ("j_f_ulip_01_r", Change(Quaternion.Identity, new(0, -.001f, 0), Vector3.One)),
                ("j_f_dlip_01", Change(Turn(Vector3.UnitX, -3), new(0, .001f, 0), Vector3.One))));
    }

    private static ImmutableDictionary<string, ImmutableArray<float>> Changes(params (string Bone, ImmutableArray<float> Change)[] changes) =>
        changes.ToImmutableDictionary(pair => pair.Bone, pair => pair.Change, StringComparer.Ordinal);

    private static ImmutableArray<float> Change(Quaternion q, Vector3 p, Vector3 s) => [q.X, q.Y, q.Z, q.W, p.X, p.Y, p.Z, s.X, s.Y, s.Z];

    private static Quaternion Turn(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, Radians(degrees));

    /// <summary>A face with its mouth open: the jaw dropped and turned, the lips and tongue moved off their reference, and the brow raised.</summary>
    private static BoneTransform Opened(SkeletonBone bone)
    {
        var r = bone.Reference;
        return bone.Name switch
        {
            "j_f_face" => r with { Position = r.Position + new Vector3(0, 0, .001f) },
            "j_f_ago" => r with { Rotation = Turn(Vector3.UnitX, 25) * r.Rotation, Position = r.Position + new Vector3(0, -.006f, 0) },
            "j_f_ulip_01_l" => r with { Rotation = Turn(Vector3.UnitZ, 12) * r.Rotation, Scale = new Vector3(1.04f, 1, 1) },
            "j_f_ulip_01_r" => r with { Rotation = Turn(Vector3.UnitZ, -12) * r.Rotation, Position = r.Position + new Vector3(0, .002f, 0) },
            "j_f_dlip_01" => r with { Position = r.Position + new Vector3(0, -.003f, .001f) },
            "j_f_bero_01" => r with { Rotation = Turn(Vector3.UnitX, 15) * r.Rotation, Position = r.Position + new Vector3(0, -.002f, .004f) },
            "j_f_mayu_l" => r with { Position = r.Position + new Vector3(0, .003f, 0) },
            _ => r,
        };
    }

    private static MotionTransform[] Opened(SkeletonDescription rig) => [.. rig.Bones.Select(bone => MotionTransform.From(Opened(bone)))];

    /// <summary>A clip of <paramref name="samples"/> frames holding one face.</summary>
    private static MotionClip Held(SkeletonDescription rig, Func<SkeletonBone, BoneTransform> pose, int samples)
    {
        var frame = rig.Bones.Select(pose).ToArray();
        return MotionClip.FromPoses(rig, (samples - 1) / (float)TimelineDocument.Fps, [.. Enumerable.Repeat(frame, samples)]);
    }

    private static MotionMouth Mouth(MouthBases bases, params (int Frame, MouthShape Shape, float Amount)[] keys) =>
        MotionMouths.Default with { Keys = [.. keys.Select(key => new MouthKey(key.Frame, key.Shape, key.Amount))], Bases = bases };

    private static MotionLayer Layer(MotionMouth mouth) =>
        new("m1", MotionLayerKind.MouthShapes, "Mouth shapes 1", 0, End, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Mouth: mouth);

    /// <summary><paramref name="mouth"/> played at <paramref name="weight"/> and <paramref name="frame"/> onto a copy of <paramref name="start"/>.</summary>
    private static MotionTransform[] Direct(SkeletonDescription rig, MotionMouth mouth, MotionTransform[] start, float weight, float frame) =>
        Direct(rig, Layer(mouth), start, weight, frame);

    private static MotionTransform[] Direct(SkeletonDescription rig, MotionLayer layer, MotionTransform[] start, float weight, float frame)
    {
        MotionTransform[] pose = [.. start];
        MotionMouths.Apply(pose, layer, rig, Index(rig), weight, frame);
        return pose;
    }

    /// <summary>The bases played by hand onto a copy of <paramref name="start"/>: each in order at its part of <paramref name="vector"/> times <paramref name="weight"/>.</summary>
    private static MotionTransform[] Played(MotionTransform[] start, SkeletonDescription rig, MouthBases bases, float[] vector, float weight)
    {
        MotionTransform[] pose = [.. start];
        var index = Index(rig);
        ImmutableDictionary<string, ImmutableArray<float>>[] order = [bases.Open, bases.Jaw, bases.Round, bases.Wide, bases.Press];
        for (var i = 0; i < order.Length; i++)
            if (vector[MouthRecipes.Open + i] * weight is var k and > 0)
                foreach (var (bone, c) in order[i])
                    pose[index[bone]] = MotionExpressionMixes.ApplyDelta(pose[index[bone]], c.AsSpan(), k);
        return pose;
    }

    private static float[] Recipe(MouthShape shape, float amount = 1) => [.. Enumerable.Range(0, MouthRecipes.Parts).Select(part => MouthRecipes.Weight(shape, part) * amount)];

    private static float[] Scaled(float[] vector, float k) => [.. vector.Select(value => value * k)];

    private static float[] Lerp(float[] a, float[] b, float t) => [.. a.Zip(b, (x, y) => x + (y - x) * t)];

    private static bool Near(float[] a, float[] b) => a.Length == b.Length && a.Zip(b).All(pair => MathF.Abs(pair.First - pair.Second) < 1e-5f);

    private static MotionTransform Toward(MotionTransform from, MotionTransform to, float t) =>
        new(Vector3.Lerp(from.Position, to.Position, t), MotionEvaluator.Slerp(from.Rotation, to.Rotation, t), Vector3.Lerp(from.Scale, to.Scale, t));

    private static MotionTransform[] Rest(SkeletonDescription rig) => [.. rig.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static Dictionary<string, int> Index(SkeletonDescription rig) =>
        rig.Bones.Select((bone, b) => (bone.Name, b)).ToDictionary(pair => pair.Name, pair => pair.b, StringComparer.Ordinal);

    private static bool Moved(SkeletonDescription rig, MotionTransform[] pose, MotionTransform[] start, string bone) =>
        !Close(pose[Index(rig)[bone]], start[Index(rig)[bone]]);

    private static bool Same(MotionTransform[] a, MotionTransform[] b) => a.Length == b.Length && a.Zip(b).All(pair => Close(pair.First, pair.Second));

    private static bool Close(MotionTransform a, MotionTransform b) =>
        Degrees(a.Rotation, b.Rotation) < .01f && Vector3.Distance(a.Position, b.Position) < 1e-5f && Vector3.Distance(a.Scale, b.Scale) < 1e-5f;

    private static float Degrees(Quaternion a, Quaternion b)
    {
        var d = Quaternion.Normalize(a) * Quaternion.Inverse(Quaternion.Normalize(b));
        return 2 * MathF.Atan2(new Vector3(d.X, d.Y, d.Z).Length(), MathF.Abs(d.W)) * 180 / MathF.PI;
    }

    private static float Radians(float degrees) => degrees * MathF.PI / 180;
}
