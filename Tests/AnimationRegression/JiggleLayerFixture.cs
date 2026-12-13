using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Jiggle layers: the body's soft areas trail its motion on a spring, about a fifth of a second behind at a thrust's beat, still for
/// still or steady motion, carried on past a stop and settling as Settle says, seamless round a loop, within their limits, only on the
/// areas ticked; their validation and journals.
/// </summary>
internal static class JiggleLayerFixture
{
    private const string Hara = "n_hara", Breast = "j_mune_l", Nipple = "iv_c_mune_l", Butt = "iv_shiri_l", Belly = "iv_fukubu_phys";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Validation(check, reject);
        Journals(check);
        Still(check);
        Steady(check);
        Stop(check);
        Settle(check);
        Along(check);
        Lag(check);
        Seam(check);
        Strength(check);
        Parts(check);
        Components(check);
        Limits(check);
        SinglePose(check);
        Views(check);
        RaceCopiesHold(check);
    }

    /// <summary>An All races save: a copy picks a standard that holds the bones a jiggle bounces, though the layer lists none.</summary>
    private static void RaceCopiesHold(Action<bool, string> check)
    {
        var layer = Jiggle(new MotionJiggle(), 60);
        check(RaceCopies.MovedBones([], [layer], []).SequenceEqual([Belly, Butt, "iv_shiri_r", Breast, "j_mune_r"]) &&
              RaceCopies.MovedBones([], [layer with { Jiggle = MotionJiggles.WithPart(new MotionJiggle(), new JigglePart(JiggleArea.Butt, false)) }], [])
                  .SequenceEqual([Belly, Breast, "j_mune_r"]) &&
              RaceCopies.MovedBones([], [layer with { Jiggle = new MotionJiggle([new JigglePart(JiggleArea.Butt), new JigglePart(JiggleArea.Belly, true, 0)]) }], [])
                  .SequenceEqual([Butt, "iv_shiri_r"]) &&
              RaceCopies.MovedBones([], [layer with { Jiggle = new MotionJiggle([null!, new JigglePart(JiggleArea.Breasts)]) }], []).SequenceEqual([Breast, "j_mune_r"]) &&
              RaceCopies.MovedBones([], [layer], [Butt]).SequenceEqual([Belly, "iv_shiri_r", Breast, "j_mune_r"]) &&
              RaceCopies.MovedBones([], [layer with { Enabled = false }], []).IsEmpty,
            "jiggle race copies: a copy's standard holds the bones of the parts the layer bounces, less the bones left out");
    }

    private static void Views(Action<bool, string> check)
    {
        var empty = new TimelineDocument(100, 100, null, [], 1);
        var doc = MotionEdits.Add(empty, MotionLayerKind.Jiggle, 0, 100, out var key, out var error);
        var layer = MotionEdits.Find(doc, key);
        check(error == null && layer is { Name: "Jiggle 1", Amount: 1, Components: PoseComponents.Rotation | PoseComponents.Position, Bones.IsEmpty: true, Keys.IsEmpty: true } &&
              MotionJiggles.Same(layer.Jiggle, new MotionJiggle()) && MotionEdits.MaxAmount(MotionLayerKind.Jiggle) == MotionEvaluator.MaxAmount,
            "a new jiggle layer bounces every part at full strength, turning and moving, up to 400%");
        var jiggled = layer!;
        var rest = new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        check(ReferenceEquals(MotionEdits.SetKey(doc, key, 10, Breast, rest), doc) && ReferenceEquals(MotionEdits.SetBones(doc, key, [Breast]), doc) &&
              !TimelineLayout.Unfolds(jiggled), "a jiggle layer takes no keys or bones and has no bone rows");

        var kinds = TimelineWindowViews.LayerKinds;
        check(kinds.IndexOf(MotionLayerKind.Jiggle) == kinds.IndexOf(MotionLayerKind.Noise) + 1 && LayerMenu.KindOf(LayerMenuItem.Jiggle) == MotionLayerKind.Jiggle &&
              !TimelineWindowViews.FaceLayerKinds.Contains(MotionLayerKind.Jiggle) && !LayerMenu.Items(false, true).Contains(LayerMenuItem.Jiggle),
            "the layer menu offers Jiggle right after Noise, and a face's or a prop's doesn't");
        check(MotionEdits.KindName(MotionLayerKind.Jiggle) == "Jiggle" &&
              TimelineWindowViews.LayerKindHint(MotionLayerKind.Jiggle) == "Make breasts, butt and belly bounce as the body moves." &&
              Enum.GetValues<MotionLayerKind>().Where(kind => kind != MotionLayerKind.Jiggle).All(kind =>
                  TimelineUi.LayerIcon(kind) != TimelineUi.LayerIcon(MotionLayerKind.Jiggle) &&
                  TimelineWindowViews.LayerColour(kind) != TimelineWindowViews.LayerColour(MotionLayerKind.Jiggle)),
            "a jiggle layer has its own hint, icon and colour");

        var rig = Rig(true);
        check(LayerPanel.Summary(jiggled, skeleton: rig) == "Jiggles 5 bones" && LayerPanel.Summary(jiggled, skeleton: Rig(false)) == "Jiggles 2 bones" &&
              LayerPanel.Summary(jiggled) == null, "the panel counts the bones a jiggle bounces on the skeleton");
        check(TimelineWindowViews.LayerContent(jiggled) == "Breasts, butt and belly" &&
              TimelineWindowViews.LayerContent(jiggled with { Jiggle = MotionJiggles.WithPart(new MotionJiggle(), new JigglePart(JiggleArea.Butt, false)) }) == "Breasts and belly" &&
              TimelineWindowViews.LayerContent(jiggled with { Jiggle = new MotionJiggle([new JigglePart(JiggleArea.Belly)]) }) == "Belly" &&
              TimelineWindowViews.LayerContent(jiggled with { Jiggle = new MotionJiggle([]) }) == "No parts",
            "a jiggle's line names the parts it bounces");
        check(BodyJiggleBones.Has(rig, JiggleArea.Butt) && !BodyJiggleBones.Has(Rig(false), JiggleArea.Butt) && !BodyJiggleBones.Has(Rig(false), JiggleArea.Belly) &&
              BodyJiggleBones.Has(Rig(false), JiggleArea.Breasts), "a skeleton without butt or belly bones has no bones for those parts");

        var fitted = MotionJiggles.Fitted(new MotionJiggle([new JigglePart(JiggleArea.Belly, true, 9), new JigglePart(JiggleArea.Breasts, true, float.NaN)], float.NaN));
        check(fitted.Parts.SequenceEqual([new JigglePart(JiggleArea.Breasts, true, 1), new JigglePart(JiggleArea.Butt, false), new JigglePart(JiggleArea.Belly, true, MotionJiggles.MaxPart)]) &&
              fitted.Settle == MotionJiggles.DefaultSettle, "a jiggle is kept valid: one part per area in order, a missing one unticked, values in range");
        var settings = new MotionJiggle();
        check(ReferenceEquals(MotionJiggles.Fitted(settings), settings) &&
              MotionJiggles.WithPart(settings, new JigglePart(JiggleArea.Butt, true, 2)).Parts.SequenceEqual(
                  [new JigglePart(JiggleArea.Breasts), new JigglePart(JiggleArea.Butt, true, 2), new JigglePart(JiggleArea.Belly)]),
            "changing one part keeps the others in their place");
        var replaced = MotionEdits.Replace(doc, jiggled with { Jiggle = new MotionJiggle(Settle: 5) });
        check(MotionEdits.Find(replaced, key)!.Jiggle!.Settle == 1, "an edit keeps the settle in range");

        check(BonePosing.TakesWholeClip([jiggled]) && !BonePosing.TakesWholeClip([jiggled with { Amount = 0 }]),
            "the Bones window reads a jiggle from the bake: one pose leaves it out");
        var bones = BonePosing.LayerBones(jiggled, rig);
        check(bones.Changed.SetEquals([Breast, "j_mune_r", Butt, "iv_shiri_r", Belly]) &&
              BonePosing.StateOf(Breast, jiggled, 10, null, bones) == BoneState.Changed && BonePosing.StateOf("j_kosi", jiggled, 10, null, bones) == BoneState.Animated &&
              BonePosing.StateText(BoneState.Changed, jiggled) == "This layer bounces it.",
            "the Bones window marks the bones a jiggle bounces");
    }

    private static void Validation(Action<bool, string> check, Action<Action, string> reject)
    {
        var layer = Jiggle(new MotionJiggle(), 60);
        MotionEvaluator.Validate(layer);
        void Refused(MotionLayer refused, string what) => reject(() => MotionEvaluator.Validate(refused), what);
        Refused(Jiggle(new MotionJiggle(Settle: -.1f), 60), "a negative settle is refused");
        Refused(Jiggle(new MotionJiggle(Settle: 1.1f), 60), "a settle past 100% is refused");
        Refused(Jiggle(new MotionJiggle(Settle: float.NaN), 60), "a NaN settle is refused");
        Refused(Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, -1)]), 60), "a negative part strength is refused");
        Refused(Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, MotionJiggles.MaxPart + .1f)]), 60), "a part strength past its most is refused");
        Refused(Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, float.NaN)]), 60), "a NaN part strength is refused");
        Refused(Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Thighs)]), 60), "a thigh part is refused: the game mutes the thigh jiggle bones");
        Refused(Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts), new JigglePart(JiggleArea.Breasts, false)]), 60), "a part listed twice is refused");
        Refused(Jiggle(new MotionJiggle([new JigglePart((JiggleArea)9)]), 60), "a part that can't be read is refused");
        Refused(Jiggle(new MotionJiggle([null!, new JigglePart(JiggleArea.Breasts)]), 60), "an empty part is refused");
        check(MotionEvaluator.Active(Jiggle(new MotionJiggle([null!, new JigglePart(JiggleArea.Breasts)]), 60)) &&
              MotionJiggles.Moved(Rig(true), Jiggle(new MotionJiggle([null!, new JigglePart(JiggleArea.Breasts)]), 60)).Length == 2,
            "an empty part from a hand-edited journal is passed over until the layer checks refuse it");
        Refused(layer with { Jiggle = null }, "a jiggle layer without its settings is refused");
        Refused(new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Jiggle: new MotionJiggle()), "jiggle settings on an offset layer are refused");
        Refused(layer with { Bones = [Breast] }, "a jiggle layer listing bones is refused: it picks its own");
        Refused(layer with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(Breast, Rest()))] }, "a jiggle layer with keys is refused");
        MotionEvaluator.Validate(layer with { Amount = MotionEvaluator.MaxAmount });
        check(!MotionEvaluator.BlendsAtMostFully(MotionLayerKind.Jiggle), "a jiggle's strength goes past 100%");
        check(new MotionJiggle().Parts.Select(part => part.Area).SequenceEqual([JiggleArea.Breasts, JiggleArea.Butt, JiggleArea.Belly]) &&
              new MotionJiggle().Parts.All(part => part is { On: true, Strength: 1 }) && new MotionJiggle().Settle == MotionJiggles.DefaultSettle,
            "a new jiggle bounces breasts, butt and belly at full strength");

        check(MotionEvaluator.Active(layer), "a jiggle with a part ticked is active");
        check(!MotionEvaluator.Active(layer with { Amount = 0 }), "a jiggle at 0% does nothing");
        check(!MotionEvaluator.Active(Jiggle(new MotionJiggle([.. MotionJiggles.DefaultParts.Select(part => part with { On = false })]), 60)), "a jiggle with no part ticked does nothing");
        check(!MotionEvaluator.Active(Jiggle(new MotionJiggle([.. MotionJiggles.DefaultParts.Select(part => part with { Strength = 0 })]), 60)), "a jiggle whose parts are all at 0% does nothing");
        check(!MotionEvaluator.Active(layer with { Components = PoseComponents.Scale }) && MotionEvaluator.Active(layer with { Components = PoseComponents.Position }) &&
              MotionEvaluator.Active(layer with { Components = PoseComponents.Rotation }), "a jiggle needs Turn or Move");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-jiggle-layer-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/dance01.pap", "dance01.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "dance", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var settings = new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, 1.5f), new JigglePart(JiggleArea.Butt, false, 2), new JigglePart(JiggleArea.Belly, true, .5f)], .7f);
            var layer = Jiggle(settings, 60) with { Weights = [new MotionWeight(10, .5f)] };
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(true, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 1 && MotionEdits.Same(loaded[0], layer) && MotionJiggles.Same(loaded[0].Jiggle, settings) && loaded[0].Noise == null,
                "a journal keeps a jiggle's parts and settle");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json["Request"]!["Timeline"]!["Motion"]![0]!.AsObject().Remove("Jiggle"), "a journal stores a layer's jiggle as Jiggle");
            File.WriteAllText(path, json.ToJsonString());
            var older = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0];
            var refused = false;
            try { MotionEvaluator.Validate(older); }
            catch (InvalidDataException) { refused = true; }
            check(older.Jiggle == null && refused && !MotionEvaluator.Active(older), "a jiggle layer without Jiggle loads with none and is refused");
        }
        finally { Directory.Delete(temp, true); }

        var a = Jiggle(new MotionJiggle(), 60);
        check(MotionEdits.Same(a, a with { Jiggle = new MotionJiggle() }) && !MotionEdits.Same(a, a with { Jiggle = new MotionJiggle(Settle: .5f) }) &&
              !MotionEdits.Same(a, a with { Jiggle = new MotionJiggle([new JigglePart(JiggleArea.Breasts)]) }) && !MotionEdits.Same(a, a with { Jiggle = null }),
            "layers differ by their jiggle's settings");
    }

    private static void Still(Action<bool, string> check)
    {
        var still = Clip(61, 2, _ => Vector3.Zero);
        check(Same(Applied(still, Jiggle(new MotionJiggle(), 60)), still, 1e-6f), "a still pose doesn't jiggle");
        var looped = Clip(61, 2, _ => Vector3.Zero, true);
        check(Same(Applied(looped, Jiggle(new MotionJiggle(), 60)), looped, 1e-6f), "a still loop doesn't jiggle");
    }

    private static void Steady(Action<bool, string> check)
    {
        // The body walks forward at a steady 1 m/s the whole clip: no change of speed, nothing to trail.
        var walking = Clip(61, 2, t => new Vector3(0, 0, t));
        check(Same(Applied(walking, Jiggle(new MotionJiggle(), 60)), walking, 1e-5f), "steady motion doesn't jiggle");
    }

    private static void Stop(Action<bool, string> check)
    {
        // Still, then up at 1 m/s for half a second, then held.
        var clip = Clip(121, 4, StartStop);
        var moved = Applied(clip, Jiggle(new MotionJiggle(), 120) with { Components = PoseComponents.Position });
        var afterStop = Enumerable.Range(0, 121).First(i => clip.Time(i) >= .9f);
        var trail = Model(moved, afterStop, Breast).Position - Model(clip, afterStop, Breast).Position;
        check(trail.Y > .005f, $"after the body stops, the breast carries on up ({trail.Y * 1000:0.#} mm)");
        var duringRise = Enumerable.Range(0, 121).First(i => clip.Time(i) >= .45f);
        var behind = Model(moved, duringRise, Breast).Position - Model(clip, duringRise, Breast).Position;
        check(behind.Y < -.005f, $"as the body starts up, the breast is left behind ({behind.Y * 1000:0.#} mm)");
        var turned = Applied(clip, Jiggle(new MotionJiggle(), 120) with { Components = PoseComponents.Rotation });
        var tip = Model(turned, afterStop, Nipple).Position - Model(clip, afterStop, Nipple).Position;
        check(tip.Y > .005f && Vector3.Distance(Model(turned, afterStop, Breast).Position, Model(clip, afterStop, Breast).Position) < 1e-5f,
            $"the breast turns its tip toward the trail without moving ({tip.Y * 1000:0.#} mm)");
        check(Enumerable.Range(0, 121).All(i => Model(moved, i, Nipple).Scale == Model(clip, i, Nipple).Scale) &&
              Enumerable.Range(0, 121).All(i => moved.Get(i, Index(Nipple)) == clip.Get(i, Index(Nipple))),
            "a jiggle never scales, and the bones under a jiggled one ride along unwritten");
    }

    private static Vector3 StartStop(float t) => new(0, Math.Clamp(t - .3f, 0, .5f), 0);

    private static void Along(Action<bool, string> check)
    {
        // The breast's lever points up the body and the body moves up and stops: the lag runs along the bone, at the most strength.
        var rig = Rig(true, turned: true);
        var clip = Clip(121, 4, StartStop, false, rig);
        var b = Index(Breast);
        var strong = Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, MotionJiggles.MaxPart)]), 120) with { Amount = MotionEvaluator.MaxAmount };
        var turned = Applied(clip, strong with { Components = PoseComponents.Rotation });
        var turn = Enumerable.Range(0, 121).Max(i => Degrees(turned.Get(i, b).Rotation, clip.Get(i, b).Rotation));
        check(turn < .5f, $"a lag along the bone doesn't turn it ({turn:0.##} degrees)");
        var moved = Applied(clip, Jiggle(new MotionJiggle(), 120) with { Components = PoseComponents.Position });
        var afterStop = Enumerable.Range(0, 121).First(i => clip.Time(i) >= .9f);
        var trail = Model(moved, afterStop, Breast).Position - Model(clip, afterStop, Breast).Position;
        check(trail.Y > .005f && MathF.Abs(trail.X) < 1e-4f, $"under a turned parent the breast still carries on up after a stop ({trail.Y * 1000:0.#} mm)");
        // A few millimetres of sway across the bone on top: the turn follows the sway, never flipping side.
        var swaying = Clip(121, 4, t => StartStop(t) + new Vector3(.003f * MathF.Sin(2 * MathF.PI * 1.5f * t), 0, 0), false, rig);
        var swayed = Applied(swaying, strong with { Components = PoseComponents.Rotation });
        var step = Enumerable.Range(1, 120).Max(i => Degrees(swayed.Get(i, b).Rotation, swayed.Get(i - 1, b).Rotation));
        // A flip from one side's 75 degrees to the other's turns about 150 degrees in a frame.
        check(step < 30, $"a long lag along the bone with a little sway across never flips the bone ({step:0.#} degrees a frame at most)");
    }

    private static void Settle(Action<bool, string> check)
    {
        var clip = Clip(181, 6, StartStop);
        int Crossings(float settle)
        {
            var moved = Applied(clip, Jiggle(new MotionJiggle(Settle: settle), 180) with { Components = PoseComponents.Position });
            var after = Enumerable.Range(0, 181).Where(i => clip.Time(i) > .8f)
                .Select(i => Model(moved, i, Breast).Position.Y - Model(clip, i, Breast).Position.Y).Where(y => MathF.Abs(y) > 1e-4f).ToArray();
            return after.Zip(after.Skip(1)).Count(pair => MathF.Sign(pair.First) != MathF.Sign(pair.Second));
        }
        var (bouncy, settled) = (Crossings(0), Crossings(1));
        check(bouncy >= 4 && settled <= 1, $"Settle 0 bounces on and Settle 100% never swings past ({bouncy} and {settled} crossings)");
        check(MotionJiggles.Damping(0) < MotionJiggles.Damping(MotionJiggles.DefaultSettle) && MotionJiggles.Damping(1) == 1, "Settle sets the spring's damping");
    }

    private static void Lag(Action<bool, string> check)
    {
        foreach (var beat in new[] { 1.2f, 2f })
        {
            // Three beats round a loop, the body bouncing 5 cm; at strength 200% the bone moves by the whole trail.
            var seconds = 3 / beat;
            var clip = Clip(181, seconds, t => new Vector3(0, .05f * MathF.Sin(2 * MathF.PI * beat * t), 0), true);
            var moved = Applied(clip, Jiggle(new MotionJiggle(Settle: MotionJiggles.DefaultSettle), (int)MathF.Round(seconds * TimelineDocument.Fps)) with
                { Components = PoseComponents.Position, Amount = 1 / MotionJiggles.MoveShare });
            var body = Enumerable.Range(0, 180).Select(i => Model(clip, i, Breast).Position.Y).ToArray();
            var flesh = Enumerable.Range(0, 180).Select(i => Model(moved, i, Breast).Position.Y).ToArray();
            var best = Enumerable.Range(0, 180).MaxBy(k => Enumerable.Range(0, 180).Sum(i => flesh[(i + k) % 180] * body[i]));
            var lag = (best > 90 ? best - 180 : best) * seconds / 180;
            check(lag is > .08f and < .25f, $"at {beat} beats a second the breast trails the body by about a fifth of a second ({lag:0.###} s)");
        }
    }

    private static void Seam(Action<bool, string> check)
    {
        var clip = Clip(91, 1.5f, t => new Vector3(0, .05f * MathF.Sin(2 * MathF.PI * 2 * t), 0), true);
        var moved = Applied(clip, Jiggle(new MotionJiggle(Settle: 0), 45));
        check(Enumerable.Range(0, clip.Bones).All(b => NearValue(moved.Get(0, b), moved.Get(90, b), 2e-4f)) && !Same(moved, clip, 1e-3f),
            "a jiggle round a loop has the same first and last sample, and moves");
    }

    private static void Strength(Action<bool, string> check)
    {
        var clip = Clip(121, 4, StartStop);
        var layer = Jiggle(new MotionJiggle(), 120) with { Components = PoseComponents.Position };
        var sample = Enumerable.Range(0, 121).First(i => clip.Time(i) >= .9f);
        float Trail(MotionLayer with) => Model(Applied(clip, with), sample, Breast).Position.Y - Model(clip, sample, Breast).Position.Y;
        var full = Trail(layer);
        check(MathF.Abs(Trail(layer with { Amount = .5f }) / full - .5f) < .01f, "the layer's strength scales the trail");
        var twice = Trail(layer with { Jiggle = new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, 2)]) });
        check(MathF.Abs(twice / full - 2) < .02f, "a part's own strength scales its trail");
    }

    private static void Parts(Action<bool, string> check)
    {
        var clip = Clip(121, 4, StartStop);
        var breastsOnly = Applied(clip, Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts), new JigglePart(JiggleArea.Butt, false), new JigglePart(JiggleArea.Belly, false)]), 120));
        bool Untouched(MotionClip moved, string bone) => Enumerable.Range(0, 121).All(i => moved.Get(i, Index(bone)) == clip.Get(i, Index(bone)));
        check(!Untouched(breastsOnly, Breast) && Untouched(breastsOnly, Butt) && Untouched(breastsOnly, Belly), "only the ticked parts jiggle");
        var all = Applied(clip, Jiggle(new MotionJiggle(), 120));
        check(!Untouched(all, Breast) && !Untouched(all, Butt) && !Untouched(all, Belly), "every ticked part jiggles its bone");

        var vanilla = Rig(false);
        var plain = Clip(121, 4, StartStop, false, vanilla);
        var moved = plain.Clone();
        MotionEvaluator.Apply(moved, [Jiggle(new MotionJiggle(), 120)]);
        var index = MotionEvaluator.Index(vanilla);
        check(Enumerable.Range(0, 121).Any(i => moved.Get(i, index[Breast]) != plain.Get(i, index[Breast])),
            "on a skeleton without butt or belly bones the breasts still jiggle");
    }

    private static void Components(Action<bool, string> check)
    {
        var clip = Clip(121, 4, StartStop);
        var turned = Applied(clip, Jiggle(new MotionJiggle(), 120) with { Components = PoseComponents.Rotation });
        var moved = Applied(clip, Jiggle(new MotionJiggle(), 120) with { Components = PoseComponents.Position });
        var b = Index(Breast);
        check(Enumerable.Range(0, 121).All(i => turned.Get(i, b).Position == clip.Get(i, b).Position) && Enumerable.Range(0, 121).Any(i => turned.Get(i, b).Rotation != clip.Get(i, b).Rotation),
            "with Move unticked a jiggle only turns");
        check(Enumerable.Range(0, 121).All(i => moved.Get(i, b).Rotation == clip.Get(i, b).Rotation) && Enumerable.Range(0, 121).Any(i => moved.Get(i, b).Position != clip.Get(i, b).Position),
            "with Turn unticked a jiggle only moves");
    }

    private static void Limits(Action<bool, string> check)
    {
        // A metre's bounce three times a second, at the most strength: far past anything a body does.
        var clip = Clip(91, 3, t => new Vector3(0, MathF.Sin(2 * MathF.PI * 3 * t), 0));
        var layer = Jiggle(new MotionJiggle([new JigglePart(JiggleArea.Breasts, true, MotionJiggles.MaxPart)], 0), 90) with { Amount = MotionEvaluator.MaxAmount };
        var turned = Applied(clip, layer with { Components = PoseComponents.Rotation });
        var moved = Applied(clip, layer with { Components = PoseComponents.Position });
        var b = Index(Breast);
        var turn = Enumerable.Range(0, 91).Max(i => Degrees(turned.Get(i, b).Rotation, clip.Get(i, b).Rotation));
        var move = Enumerable.Range(0, 91).Max(i => Vector3.Distance(moved.Get(i, b).Position, clip.Get(i, b).Position));
        check(turn <= MotionJiggles.MaxTurn + .01f && turn > MotionJiggles.MaxTurn - 1, $"a jiggle turns at most {MotionJiggles.MaxTurn} degrees ({turn:0.##})");
        check(move <= MotionJiggles.MaxMove + 1e-5f && move > MotionJiggles.MaxMove - .001f, $"a jiggle moves at most {MotionJiggles.MaxMove * 100} cm ({move * 100:0.##})");
        check(Enumerable.Range(0, 91).All(i => float.IsFinite(turned.Get(i, b).Rotation.W) && float.IsFinite(moved.Get(i, b).Position.Y)), "a jiggle stays finite");
    }

    private static void SinglePose(Action<bool, string> check)
    {
        var clip = Clip(121, 4, StartStop);
        var local = Enumerable.Range(0, clip.Bones).Select(b => clip.Get(60, b)).ToArray();
        var at = MotionEvaluator.ApplyAt(Rig(true), local, [Jiggle(new MotionJiggle(), 120)], 60, 0, 120);
        check(Enumerable.Range(0, clip.Bones).All(b => at[b] == local[b]), "one pose leaves a jiggle out: it needs the motion round it");
        var animated = MotionSymmetry.Animated(Rig(true), [0], [Jiggle(new MotionJiggle(), 120)], 1);
        check(animated != null && animated.Contains(Index(Breast)) && animated.Contains(Index(Butt)) && animated.Contains(Index(Belly)),
            "a symmetry after a jiggle counts the jiggled bones as moving");
    }

    /// <summary>
    /// A small body: hips, spine, a breast with its child, a butt and a belly bone (<paramref name="modded"/>), all at rest unturned, or with
    /// the upper spine turned a quarter about Z (<paramref name="turned"/>) so the breasts' own X, their lever, points up the body.
    /// </summary>
    internal static SkeletonDescription Rig(bool modded, bool turned = false)
    {
        (string Name, short Parent, Vector3 At)[] bones =
        [
            ("n_root", -1, Vector3.Zero), (Hara, 0, Vector3.Zero), ("j_kosi", 1, new(0, 1, 0)), ("j_sebo_a", 2, new(0, .1f, 0)), ("j_sebo_b", 3, new(0, .15f, 0)),
            (Breast, 4, new(.05f, .1f, .05f)), ("j_mune_r", 4, new(-.05f, .1f, .05f)), (Nipple, 5, new(.1f, 0, 0)),
            .. modded ? new (string, short, Vector3)[] { (Butt, 2, new(.07f, -.05f, -.08f)), ("iv_shiri_r", 2, new(-.07f, -.05f, -.08f)), (Belly, 3, new(0, 0, .08f)) } : [],
        ];
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        return new SkeletonDescription("jiggle", "", [.. bones.Select(b => new SkeletonBone(b.Name, b.Parent, 0,
            new BoneTransform(b.At, turned && b.Name == "j_sebo_b" ? quarter : Quaternion.Identity, Vector3.One)))], [], [], []);
    }

    /// <summary>A clip <paramref name="seconds"/> long whose <c>n_hara</c> sits at <paramref name="hara"/>(time in seconds), every other bone at rest.</summary>
    private static MotionClip Clip(int samples, float seconds, Func<float, Vector3> hara, bool loops = false, SkeletonDescription? rig = null)
    {
        rig ??= Rig(true);
        var poses = Enumerable.Range(0, samples).Select(i =>
        {
            var t = seconds * i / (samples - 1);
            return rig.Bones.Select(bone => bone.Name == Hara ? bone.Reference with { Position = hara(t) } : bone.Reference).ToArray();
        }).ToArray();
        var made = MotionClip.FromPoses(rig, seconds, poses);
        var clip = new MotionClip(rig, made.Duration, made.Samples) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    private static MotionClip Applied(MotionClip source, MotionLayer layer)
    {
        var clip = source.Clone();
        MotionEvaluator.Apply(clip, [layer]);
        return clip;
    }

    private static int Index(string bone) => MotionEvaluator.Index(Rig(true))[bone];

    private static MotionTransform Model(MotionClip clip, int sample, string bone) =>
        MotionEvaluator.ModelSpace(clip.Skeleton, Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b)).ToArray())[MotionEvaluator.Index(clip.Skeleton)[bone]];

    private static bool Same(MotionClip a, MotionClip b, float tolerance) =>
        Enumerable.Range(0, a.Samples).All(i => Enumerable.Range(0, a.Bones).All(bone => NearValue(a.Get(i, bone), b.Get(i, bone), tolerance)));

    private static bool NearValue(MotionTransform a, MotionTransform b, float tolerance) =>
        Vector3.Distance(a.Position, b.Position) <= tolerance &&
        (Quaternion.Dot(a.Rotation, b.Rotation) >= 0 ? a.Rotation - b.Rotation : a.Rotation + b.Rotation).Length() <= tolerance;

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static BoneTransform Rest() => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private static MotionLayer Jiggle(MotionJiggle jiggle, int end) =>
        new("m1", MotionLayerKind.Jiggle, "Jiggle 1", 0, end, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear,
            Jiggle: jiggle);
}
