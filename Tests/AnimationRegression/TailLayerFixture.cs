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
/// Tail layers: the tail trails the body's motion, each bone behind the one above it, the whole chain about as far behind whatever its
/// bone count, swinging on past a stop and settling as Settle says, seamless round a loop, within its limits, turning only the tail;
/// their validation and journals.
/// </summary>
internal static class TailLayerFixture
{
    private const string Hara = "n_hara", Waist = "j_kosi", Spine = "j_sebo_a";

    // The tail's whole length, from its top bone's head to its tip (metres).
    private const float Length = .6f;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Validation(check, reject);
        Journals(check);
        Still(check);
        Steady(check);
        Lag(check);
        Stop(check);
        Trail(check);
        BoneCount(check);
        Seam(check);
        Amount(check);
        Span(check);
        RestTurns(check);
        Keyed(check);
        TurnsOnly(check);
        Long(check);
        SinglePose(check);
        Views(check);
    }

    private static void Validation(Action<bool, string> check, Action<Action, string> reject)
    {
        var layer = Tail(new MotionTail(), 60);
        MotionEvaluator.Validate(layer);
        void Refused(MotionLayer refused, string what) => reject(() => MotionEvaluator.Validate(refused), what);
        Refused(Tail(new MotionTail(Trail: -.1f), 60), "a negative trail is refused");
        Refused(Tail(new MotionTail(Trail: 1.1f), 60), "a trail past 100% is refused");
        Refused(Tail(new MotionTail(Trail: float.NaN), 60), "a NaN trail is refused");
        Refused(Tail(new MotionTail(Settle: -.1f), 60), "a negative settle is refused");
        Refused(Tail(new MotionTail(Settle: 1.1f), 60), "a settle past 100% is refused");
        Refused(Tail(new MotionTail(Settle: float.NaN), 60), "a NaN settle is refused");
        Refused(layer with { Tail = null }, "a tail layer without its settings is refused");
        Refused(new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Tail: new MotionTail()), "tail settings on an offset layer are refused");
        Refused(layer with { Bones = [TailBone(0)] }, "a tail layer listing bones is refused: it finds its own");
        Refused(layer with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(TailBone(0), Rest()))] }, "a tail layer with keys is refused");
        MotionEvaluator.Validate(layer with { Amount = 2 });
        check(!MotionEvaluator.BlendsAtMostFully(MotionLayerKind.Tail) && MotionEdits.MaxAmount(MotionLayerKind.Tail) == 2,
            "a tail's amount goes up to 200%");
        check(new MotionTail() is { Trail: MotionTails.DefaultTrail, Settle: MotionTails.DefaultSettle } && MotionTails.DefaultTrail == .5f &&
              MotionTails.DefaultSettle == .5f, "a new tail trails 50% and settles 50%");
        check(MotionEvaluator.Active(layer) && !MotionEvaluator.Active(layer with { Amount = 0 }) && !MotionEvaluator.Active(layer with { Enabled = false }),
            "a tail layer is active with some amount");
        check(MotionEvaluator.Active(layer with { Components = PoseComponents.Scale }) && MotionEvaluator.Active(layer with { Components = PoseComponents.None }),
            "a tail layer turns whatever its components say");
        check(MathF.Abs(MotionTails.Frequency(0) - 3 * MathF.Sqrt(.2f)) < 1e-5f && MathF.Abs(MotionTails.Frequency(1) - .6f) < 1e-5f &&
              MathF.Abs(MotionTails.Damping(0) - .55f) < 1e-6f && MathF.Abs(MotionTails.Damping(1) - 1) < 1e-6f,
            "Trail sets the chain's rate from 1.34 to 0.6 a second, Settle its damping from 0.55 to 1");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-tail-layer-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/dance01.pap", "dance01.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "dance", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var settings = new MotionTail(.8f, .1f);
            var layer = Tail(settings, 60) with { Weights = [new MotionWeight(10, .5f)] };
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(true, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 1 && MotionEdits.Same(loaded[0], layer) && MotionTails.Same(loaded[0].Tail, settings) && loaded[0].Jiggle == null,
                "a journal keeps a tail's trail and settle");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json["Request"]!["Timeline"]!["Motion"]![0]!.AsObject().Remove("Tail"), "a journal stores a layer's tail as Tail");
            File.WriteAllText(path, json.ToJsonString());
            var older = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0];
            var refused = false;
            try { MotionEvaluator.Validate(older); }
            catch (InvalidDataException) { refused = true; }
            check(older.Tail == null && refused && !MotionEvaluator.Active(older), "a tail layer without Tail loads with none and is refused");
        }
        finally { Directory.Delete(temp, true); }

        var a = Tail(new MotionTail(), 60);
        check(MotionEdits.Same(a, a with { Tail = new MotionTail() }) && !MotionEdits.Same(a, a with { Tail = new MotionTail(Trail: .6f) }) &&
              !MotionEdits.Same(a, a with { Tail = new MotionTail(Settle: .6f) }) && !MotionEdits.Same(a, a with { Tail = null }) &&
              MotionTails.Same(null, null) && !MotionTails.Same(new MotionTail(), null),
            "layers differ by their tail's settings");
        var fitted = MotionTails.Fitted(new MotionTail(9, float.NaN));
        var kept = new MotionTail(.2f, .9f);
        check(fitted == new MotionTail(1, MotionTails.DefaultSettle) && MotionTails.Fitted(new MotionTail(-1, 2)) == new MotionTail(0, 1) &&
              ReferenceEquals(MotionTails.Fitted(kept), kept), "a tail is kept valid: values in range, one that isn't a number at its default");
    }

    private static void Still(Action<bool, string> check)
    {
        var rig = Rig(5);
        var still = Clip(rig, 61, 2, _ => Vector3.Zero);
        check(Identical(Applied(still, Tail(new MotionTail(), 60)), still), "a still pose leaves every sample as it was");
        var looped = Clip(rig, 61, 2, _ => Vector3.Zero, true);
        check(Identical(Applied(looped, Tail(new MotionTail(), 60)), looped), "a still loop leaves every sample as it was");
        // A pose held turned: the waist bent forward and the tail's own joints bent, all still.
        var bent = Clip(rig, 61, 2, _ => Vector3.Zero, false, (bone, value) => bone == Waist || bone.StartsWith("n_sippo_", StringComparison.Ordinal)
            ? value with { Rotation = Quaternion.CreateFromYawPitchRoll(.3f, .4f, .2f) } : value);
        check(Identical(Applied(bent, Tail(new MotionTail(), 60)), bent), "a still turned pose leaves every sample as it was");
    }

    private static void Steady(Action<bool, string> check)
    {
        // The hips travel sideways at a steady 0.5 m/s for three seconds.
        var rig = Rig(5);
        var clip = Clip(rig, 91, 3, t => new Vector3(.5f * t, 0, 0));
        var moved = Applied(clip, Tail(new MotionTail(), 90));
        var late = Enumerable.Range(0, 91).Where(i => clip.Time(i) >= 2).ToArray();
        var spread = Enumerable.Range(0, 5).Max(k =>
        {
            var bends = late.Select(i => Bend(moved, clip, i, k)).ToArray();
            return bends.Max() - bends.Min();
        });
        var end = Enumerable.Range(0, 5).Select(k => Bend(moved, clip, 90, k)).ToArray();
        var trail = TipOf(moved, 90, 4, 5).X - TipOf(clip, 90, 4, 5).X;
        check(spread < .05f && end.All(bend => bend is > .1f and < 30) && trail < 0,
            $"on steady travel the tail settles into a constant small trail ({Degrees(end)} degrees, tip {trail * 100:0.#} cm behind, " +
            $"{spread:0.###} degrees of change over the last second)");
    }

    private static void Lag(Action<bool, string> check)
    {
        foreach (var hz in new[] { 1f, 2f })
        {
            // The hips sway 13 cm to each side, three times round a loop.
            var rig = Rig(5);
            var clip = Sway(rig, hz);
            var moved = Applied(clip, Tail(new MotionTail(), End(clip)));
            var samples = clip.Samples;
            float Hips(int i) => Model(clip, i, Hara).Position.X;
            var top = LagOf(clip, hz, Hips, i => TipOf(moved, i, 0, 5).X);
            var tip = LagOf(clip, hz, Hips, i => TipOf(moved, i, 4, 5).X);
            var peaks = Enumerable.Range(0, 5).Select(k => Enumerable.Range(0, samples).Max(i => Bend(moved, clip, i, k))).ToArray();
            var numbers = $"peak bends {Degrees(peaks)} degrees from the top joint down, the top's tip {top:0.###} s and the tail's tip {tip:0.###} s behind the hips";
            check(top > 0 && tip > top, $"at {hz} Hz the tip's sway trails the top's ({numbers})");
            check(peaks.All(peak => peak > .5f && peak <= MotionTails.MaxLag + .01f), $"at {hz} Hz every joint bends, within the {MotionTails.MaxLag} degree cone");
            // The upper joints carry the bend: the last one doesn't whip round on its own.
            check(peaks[^1] <= 2.5f * peaks[0], $"at {hz} Hz the last joint bends at most 2.5 times the top one ({peaks[^1] / peaks[0]:0.##} times)");
            // At 1 Hz each bone points away from where the hips are heading; at 2 Hz the lower bones trail by more than a quarter sway.
            if (hz != 1)
                continue;
            var against = Enumerable.Range(0, 5).Select(k => Enumerable.Range(1, samples - 2)
                .Sum(i => Vector3.Transform(-Vector3.UnitZ, Model(moved, i, TailBone(k)).Rotation).X * (Hips(i + 1) - Hips(i - 1)))).ToArray();
            check(against.All(sum => sum < 0), "at 1 Hz every tail bone leans against the hips' motion");
        }
    }

    private static void Stop(Action<bool, string> check)
    {
        // Still, then sideways at 0.5 m/s for half a second, then held.
        var rig = Rig(5);
        var clip = Clip(rig, 121, 4, t => new Vector3(.5f * Math.Clamp(t - .3f, 0, .5f), 0, 0));
        var stop = Enumerable.Range(0, 121).First(i => clip.Time(i) >= .8f);
        float[] Sideways(MotionTail tail)
        {
            var moved = Applied(clip, Tail(tail, 120));
            return [.. Enumerable.Range(0, 121).Select(i => TipOf(moved, i, 4, 5).X - TipOf(clip, i, 4, 5).X)];
        }
        // The time after the stop until the tip stays within a millimetre of where it hangs.
        float Settles(float[] sideways)
        {
            var last = Enumerable.Range(stop, 121 - stop).LastOrDefault(i => MathF.Abs(sideways[i]) > .001f, stop);
            return clip.Time(last) - clip.Time(stop);
        }
        var (bouncy, calm) = (Sideways(new MotionTail(Settle: 0)), Sideways(new MotionTail(Settle: 1)));
        var behind = calm[..stop].Min();
        var on = MathF.Abs(calm[Math.Min(120, stop + 3)] - calm[stop]);
        check(behind < -.005f && on > .002f, $"the tail trails the move and swings on after the stop ({behind * 100:0.#} cm behind, then {on * 1000:0.#} mm on in 0.1 s)");
        var past = bouncy[stop..].Max();
        check(past > .005f, $"at Settle 0 the tail swings past where it hangs ({past * 1000:0.#} mm)");
        var (slow, quick) = (Settles(bouncy), Settles(calm));
        check(quick <= .75f * slow, $"Settle 100% settles clearly sooner than Settle 0 ({quick:0.##} s and {slow:0.##} s)");
        var over = calm[stop..].Max();
        check(over < .05f * -behind, $"at Settle 100% the tail doesn't swing past ({over * 1000:0.##} mm past, of {-behind * 1000:0.#} mm behind)");
    }

    private static void Trail(Action<bool, string> check)
    {
        var rig = Rig(5);
        var clip = Sway(rig, 1);
        float Hips(int i) => Model(clip, i, Hara).Position.X;
        float TipLag(float trail)
        {
            var moved = Applied(clip, Tail(new MotionTail(trail), End(clip)));
            return LagOf(clip, 1, Hips, i => TipOf(moved, i, 4, 5).X);
        }
        var (little, much) = (TipLag(.2f), TipLag(.8f));
        check(much > little && little > 0, $"more Trail leaves the tip further behind ({little:0.###} s at 20%, {much:0.###} s at 80%)");

        // Settle calms the swing without adding trail: the upper joints bend no more at Settle 100% than at 0.
        float[] Rms(float settle)
        {
            var moved = Applied(clip, Tail(new MotionTail(Settle: settle), End(clip)));
            return [.. Enumerable.Range(0, 3).Select(k => MathF.Sqrt(Enumerable.Range(0, clip.Samples - 1).Average(i => Bend(moved, clip, i, k) * Bend(moved, clip, i, k))))];
        }
        var (loose, firm) = (Rms(0), Rms(1));
        check(Enumerable.Range(0, 3).All(k => firm[k] <= loose[k]),
            $"Settle adds no trail: the upper joints bend no more at 100% than at 0 ({Degrees(firm)} degrees RMS against {Degrees(loose)})");
    }

    private static void BoneCount(Action<bool, string> check)
    {
        // Tails of 3, 5 and 8 bones, each 60 cm in all, under the same sway: about as far behind, none flailing. A longer tail stiffens
        // toward its tip over more bones, so its tip lags and swings somewhat further; a tail has five bones, so that mild growth is fine.
        int[] counts = [3, 5, 8];
        var lags = new float[counts.Length];
        var travels = new float[counts.Length];
        for (var c = 0; c < counts.Length; c++)
        {
            var n = counts[c];
            var rig = Rig(n);
            var clip = Sway(rig, 1);
            var moved = Applied(clip, Tail(new MotionTail(), End(clip)));
            lags[c] = LagOf(clip, 1, i => Model(clip, i, Hara).Position.X, i => TipOf(moved, i, n - 1, n).X);
            travels[c] = Enumerable.Range(0, clip.Samples).Max(i => MathF.Abs(TipOf(moved, i, n - 1, n).X - TipOf(clip, i, n - 1, n).X));
        }
        check(lags.Min() > 0 && lags.Max() <= 1.4f * lags.Min(),
            $"the tip trails about as far behind with 3, 5 or 8 bones ({string.Join(", ", lags.Select(lag => lag.ToString("0.###")))} s)");
        check(travels.Skip(1).All(travel => travel <= 1.75f * travels[0]),
            $"a longer chain's tip swings no more than three quarters as far again as a 3-bone one's ({string.Join(", ", travels.Select(travel => (travel * 100).ToString("0.#")))} cm)");

        var branched = Rig(5, branch: true);
        var swayed = Sway(branched, 1);
        var split = Applied(swayed, Tail(new MotionTail(), End(swayed)));
        var index = MotionEvaluator.Index(branched);
        check(MotionTails.Plan(branched).Length == 6 && new[] { TailBone(1), Branch }.All(bone =>
                  Enumerable.Range(0, swayed.Samples).Any(i => split.Get(i, index[bone]).Rotation != swayed.Get(i, index[bone]).Rotation)) &&
              Enumerable.Range(0, swayed.Samples).All(i => float.IsFinite(split.Get(i, index[Branch]).Rotation.W)),
            "a tail that branches swings each branch");
    }

    private static void Seam(Action<bool, string> check)
    {
        // 0.05 mm between laps on a 12 cm bone turns it less than 0.0005 radians; each joint's turn as a quaternion half that.
        const float tolerance = 1e-3f;
        foreach (var (hz, cycles) in new[] { (1f, 3f), (1f, 1f) })
        {
            var rig = Rig(5);
            var clip = Sway(rig, hz, cycles);
            var moved = Applied(clip, Tail(new MotionTail(1, 0), End(clip)));
            var last = clip.Samples - 1;
            var index = MotionEvaluator.Index(rig);
            var gap = Enumerable.Range(0, 5).Max(k => Gap(moved.Get(0, index[TailBone(k)]).Rotation, moved.Get(last, index[TailBone(k)]).Rotation));
            var moves = Enumerable.Range(0, 5).Any(k => Bend(moved, clip, 0, k) > 1);
            check(gap <= tolerance && moves, $"a {cycles / hz:0.#} s loop's first and last samples match on every tail bone ({gap:0.######} apart), and it moves");
        }
    }

    private static void Amount(Action<bool, string> check)
    {
        var rig = Rig(5);
        var clip = Sway(rig, 1);
        var layer = Tail(new MotionTail(), End(clip));
        check(Identical(Applied(clip, layer with { Amount = 0 }), clip), "a tail at 0% changes nothing");
        var full = Applied(clip, layer);
        var twice = Applied(clip, layer with { Amount = 2 });
        float Peak(MotionClip moved, int k) => Enumerable.Range(0, clip.Samples).Max(i => Bend(moved, clip, i, k));
        check(Enumerable.Range(0, 5).All(k => Peak(twice, k) > 1.9f * Peak(full, k)), "a tail at 200% bends each joint twice as far");

        // At 15 of a 30-frame fade in, half the bend.
        var faded = Applied(clip, layer with { FadeIn = 30 });
        var ratios = Enumerable.Range(0, 5).Select(k => Bend(faded, clip, 15, k) / Bend(full, clip, 15, k)).ToArray();
        check(ratios.All(ratio => MathF.Abs(ratio - .5f) < .01f) && Enumerable.Range(0, 5).All(k => Bend(faded, clip, 0, k) < 1e-3f),
            $"a fade scales the bend ({string.Join(", ", ratios.Select(ratio => ratio.ToString("0.###")))} halfway in)");

        // A metre's sway three times a second, at 200%: far past anything a body does.
        var wild = Clip(rig, 91, 3, t => new Vector3(MathF.Sin(2 * MathF.PI * 3 * t), 0, 0));
        var flung = Applied(wild, Tail(new MotionTail(1, 0), 90) with { Amount = 2 });
        var hard = Applied(wild, Tail(new MotionTail(1, 0), 90));
        var widest = Enumerable.Range(0, 5).Max(k => Enumerable.Range(0, 91).Max(i => Bend(hard, wild, i, k)));
        check(widest <= MotionTails.MaxLag + .01f && widest > MotionTails.MaxLag - 1,
            $"at 100% no joint bends past the {MotionTails.MaxLag} degree cone ({widest:0.##})");
        var most = Enumerable.Range(0, 5).Max(k => Enumerable.Range(0, 91).Max(i => Bend(flung, wild, i, k)));
        check(most <= MotionTails.MaxBend + .01f && most > MotionTails.MaxBend - 1, $"a joint bends at most {MotionTails.MaxBend} degrees ({most:0.##})");
        check(Enumerable.Range(0, 5).All(k => Enumerable.Range(0, 91).All(i => float.IsFinite(flung.Get(i, Index(rig, TailBone(k))).Rotation.W))),
            "a flung tail stays finite");
    }

    private static void Span(Action<bool, string> check)
    {
        var rig = Rig(5);
        var clip = Sway(rig, 1);
        var layer = Tail(new MotionTail(), End(clip));
        var whole = Applied(clip, layer);
        // Frames 30 to 60, fading in and out over 10 frames each: halfway through each fade, half the bend.
        var part = Applied(clip, layer with { Start = 30, End = 60, FadeIn = 10, FadeOut = 10 });
        check(Enumerable.Range(0, clip.Samples).Where(i => i <= 30 || i >= 60).All(i => Enumerable.Range(0, clip.Bones).All(b => part.Get(i, b) == clip.Get(i, b))),
            "a tail over part of the clip leaves every sample outside it as it was");
        var edges = new[] { 35, 55 }.SelectMany(i => Enumerable.Range(0, 5).Select(k => Bend(part, clip, i, k) / Bend(whole, clip, i, k))).ToArray();
        check(edges.All(ratio => MathF.Abs(ratio - .5f) < .01f), $"its fades scale the bend at its edges ({string.Join(", ", edges.Select(ratio => ratio.ToString("0.###")))})");
        var weighted = Applied(clip, layer with { Weights = [new MotionWeight(45, .5f)] });
        var points = Enumerable.Range(0, 5).Select(k => Bend(weighted, clip, 45, k) / Bend(whole, clip, 45, k)).ToArray();
        check(points.All(ratio => MathF.Abs(ratio - .5f) < .01f), $"a weight point scales the bend ({string.Join(", ", points.Select(ratio => ratio.ToString("0.###")))} at a 50% point)");
    }

    private static void RestTurns(Action<bool, string> check)
    {
        // The same straight tail with each bone's rest turn its own: each joint bends as on the plain one.
        var (plainRig, turnedRig) = (Rig(5), Rig(5, turned: true));
        var (plain, turned) = (Sway(plainRig, 1), Sway(turnedRig, 1));
        var (upright, offLine) = (Applied(plain, Tail(new MotionTail(), End(plain))), Applied(turned, Tail(new MotionTail(), End(turned))));
        var peaks = Enumerable.Range(0, 5).Select(k => (Plain: Enumerable.Range(0, plain.Samples).Max(i => Bend(upright, plain, i, k)),
            Turned: Enumerable.Range(0, turned.Samples).Max(i => Bend(offLine, turned, i, k)))).ToArray();
        check(peaks.All(peak => peak.Plain > .5f && MathF.Abs(peak.Turned - peak.Plain) < .1f),
            $"tail bones with their own rest turns bend as plain ones ({Degrees(peaks.Select(peak => peak.Turned))} degrees against {Degrees(peaks.Select(peak => peak.Plain))})");
        var still = Clip(turnedRig, 61, 2, _ => Vector3.Zero);
        check(Identical(Applied(still, Tail(new MotionTail(), 60)), still), "a still tail with its own rest turns leaves every sample as it was");
    }

    private static void Keyed(Action<bool, string> check)
    {
        // The clip itself swings one tail bone 20 degrees to each side once a second, the hips still.
        static Func<string, float, BoneTransform, BoneTransform> Swinging(string swung) => (bone, t, value) => bone == swung
            ? value with { Rotation = Quaternion.Normalize(value.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, .35f * MathF.Sin(2 * MathF.PI * t))) }
            : value;
        static float Side(MotionClip clip, int sample, string bone) => Vector3.Transform(-Vector3.UnitZ, Model(clip, sample, bone).Rotation).X;
        static float Reach(MotionClip clip, string bone) => Enumerable.Range(0, clip.Samples).Max(i => MathF.Abs(Side(clip, i, bone)));
        static bool Finite(MotionClip clip) => Enumerable.Range(0, clip.Samples).All(i => Enumerable.Range(0, clip.Bones).All(b => float.IsFinite(clip.Get(i, b).Rotation.W)));

        var rig = Rig(5);
        var last = TailBone(4);
        var clip = Clip(rig, 91, 3, _ => Vector3.Zero, true, motion: Swinging(last));
        var moved = Applied(clip, Tail(new MotionTail(), 90));
        var bend = Enumerable.Range(0, 91).Max(i => Bend(moved, clip, i, 4));
        var kept = Reach(moved, last) / Reach(clip, last);
        var above = Enumerable.Range(0, 4).All(k => Enumerable.Range(0, 91).All(i => moved.Get(i, Index(rig, TailBone(k))) == clip.Get(i, Index(rig, TailBone(k)))));
        check(bend > .5f && bend <= MotionTails.MaxLag + .01f && kept > .5f && above && Finite(moved),
            $"the last tail bone, which has no child, keeps the clip's swing and trails it ({bend:0.#} degrees at most, {kept * 100:0}% of its swing)");

        var upper = Clip(rig, 91, 3, _ => Vector3.Zero, true, motion: Swinging(TailBone(3)));
        var swung = Applied(upper, Tail(new MotionTail(), 90));
        var lag = LagOf(upper, 1, i => Side(upper, i, TailBone(3)), i => Side(swung, i, last));
        var childBend = Enumerable.Range(0, 91).Max(i => Bend(swung, upper, i, 4));
        check(lag > 0 && childBend > 1 && Finite(swung), $"the clip swinging a tail bone makes its child trail ({childBend:0.#} degrees, {lag:0.###} s behind)");

        var single = Rig(1);
        var own = Clip(single, 91, 3, _ => Vector3.Zero, true, motion: Swinging(TailBone(0)));
        var alone = Applied(own, Tail(new MotionTail(), 90));
        var ownBend = Enumerable.Range(0, 91).Max(i => Bend(alone, own, i, 0));
        var ownKept = Reach(alone, TailBone(0)) / Reach(own, TailBone(0));
        var ownLag = LagOf(own, 1, i => Side(own, i, TailBone(0)), i => Side(alone, i, TailBone(0)));
        check(ownBend > .5f && ownBend <= MotionTails.MaxLag + .01f && ownKept is > .5f and < 2 && ownLag is > 0 and < .25f && Finite(alone),
            $"a one-bone tail the clip swings keeps its swing, less than a quarter swing behind ({ownBend:0.#} degrees at most, {ownKept * 100:0}% of its swing, {ownLag:0.###} s behind)");
        var hipsSwayed = Sway(single, 1);
        var trailed = Applied(hipsSwayed, Tail(new MotionTail(), End(hipsSwayed)));
        var hipsBend = Enumerable.Range(0, hipsSwayed.Samples).Max(i => Bend(trailed, hipsSwayed, i, 0));
        check(hipsBend > .5f, $"a one-bone tail trails the hips' sway ({hipsBend:0.#} degrees at most)");
    }

    private static void Long(Action<bool, string> check)
    {
        // Two minutes of looping sway sampled 60 times a second, timed through the layer.
        var rig = Rig(5);
        var clip = Clip(rig, 120 * 60 + 1, 120, t => new Vector3(.13f * MathF.Sin(2 * MathF.PI * t), 0, 0), true);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var moved = Applied(clip, Tail(new MotionTail(), End(clip)));
        watch.Stop();
        var tail = Enumerable.Range(0, 5).Select(k => Index(rig, TailBone(k))).ToArray();
        check(tail.All(b => Enumerable.Range(0, clip.Samples).All(i => float.IsFinite(moved.Get(i, b).Rotation.W))) &&
              tail.All(b => Enumerable.Range(0, clip.Samples).Any(i => moved.Get(i, b).Rotation != clip.Get(i, b).Rotation)),
            $"a two-minute 60 fps loop trails its tail ({watch.ElapsedMilliseconds} ms)");
    }

    private static void TurnsOnly(Action<bool, string> check)
    {
        var rig = Rig(5);
        var clip = Clip(rig, 61, 2, t => new Vector3(.13f * MathF.Sin(2 * MathF.PI * t), .02f * t, 0), false,
            (bone, value) => bone.StartsWith("n_sippo_", StringComparison.Ordinal) ? value with { Scale = new Vector3(1.2f) } : value);
        var moved = Applied(clip, Tail(new MotionTail(), 60));
        var tail = Enumerable.Range(0, 5).Select(k => Index(rig, TailBone(k))).ToHashSet();
        check(Enumerable.Range(0, 61).All(i => Enumerable.Range(0, clip.Bones).All(b =>
                  moved.Get(i, b).Position == clip.Get(i, b).Position && moved.Get(i, b).Scale == clip.Get(i, b).Scale &&
                  (tail.Contains(b) || moved.Get(i, b).Rotation == clip.Get(i, b).Rotation))) &&
              tail.All(b => Enumerable.Range(0, 61).Any(i => moved.Get(i, b).Rotation != clip.Get(i, b).Rotation)),
            "a tail turns its tail bones only, never moving or scaling them, and leaves every other bone");
        var scaled = Applied(clip, Tail(new MotionTail(), 60) with { Components = PoseComponents.Scale | PoseComponents.Position });
        check(Identical(scaled, moved), "a tail turns the same whatever its components say");

        // The same sway with the whole body turned: each joint bends the same in its own space.
        var sway = Sway(rig, 1);
        var turnedBody = Clip(rig, sway.Samples, sway.Duration, t => new Vector3(.13f * MathF.Sin(2 * MathF.PI * t), 0, 0), true,
            (bone, value) => bone == "n_root" ? value with { Rotation = Quaternion.CreateFromYawPitchRoll(.7f, .4f, .3f) } : value);
        var (straight, turned) = (Applied(sway, Tail(new MotionTail(), End(sway))), Applied(turnedBody, Tail(new MotionTail(), End(sway))));
        var apart = tail.Max(b => Enumerable.Range(0, sway.Samples).Max(i => Gap(straight.Get(i, b).Rotation, turned.Get(i, b).Rotation)));
        check(apart < 1e-3f && tail.All(b => Enumerable.Range(0, sway.Samples).Any(i => turned.Get(i, b).Rotation != turnedBody.Get(i, b).Rotation)),
            $"a turned body's tail bends each joint as an upright one's ({apart:0.######} apart)");

        var plain = Rig(0);
        var body = Clip(plain, 61, 2, t => new Vector3(.13f * MathF.Sin(2 * MathF.PI * t), 0, 0));
        var layer = Tail(new MotionTail(), 60);
        check(Identical(Applied(body, layer), body) && MotionTails.Plan(plain).Length == 0 && LayerPanel.Summary(layer, skeleton: plain) == "This skeleton has no tail.",
            "a skeleton without a tail is left alone, and the panel says it has none");
    }

    private static void SinglePose(Action<bool, string> check)
    {
        var rig = Rig(5);
        var clip = Sway(rig, 1);
        var local = Enumerable.Range(0, clip.Bones).Select(b => clip.Get(30, b)).ToArray();
        var at = MotionEvaluator.ApplyAt(rig, local, [Tail(new MotionTail(), End(clip))], 30, 0, End(clip));
        check(Enumerable.Range(0, clip.Bones).All(b => at[b] == local[b]), "one pose leaves a tail out: it needs the motion round it");
        var animated = MotionSymmetry.Animated(rig, [0], [Tail(new MotionTail(), End(clip))], 1);
        check(animated != null && Enumerable.Range(0, 5).All(k => animated.Contains(Index(rig, TailBone(k)))),
            "a symmetry after a tail counts the tail bones as moving");
    }

    private static void Views(Action<bool, string> check)
    {
        var empty = new TimelineDocument(100, 100, null, [], 1);
        var doc = MotionEdits.Add(empty, MotionLayerKind.Tail, 0, 100, out var key, out var error);
        var layer = MotionEdits.Find(doc, key);
        check(error == null && layer is { Name: "Tail 1", Amount: 1, Components: PoseComponents.Rotation, Bones.IsEmpty: true, Keys.IsEmpty: true, Jiggle: null } &&
              MotionTails.Same(layer.Tail, new MotionTail()), "a new tail layer trails at the default settings, at full strength, turning only");
        var tailed = layer!;
        var rest = new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        check(ReferenceEquals(MotionEdits.SetKey(doc, key, 10, TailBone(0), rest), doc) && ReferenceEquals(MotionEdits.SetBones(doc, key, [TailBone(0)]), doc) &&
              !TimelineLayout.Unfolds(tailed), "a tail layer takes no keys or bones and has no bone rows");
        var replaced = MotionEdits.Replace(doc, tailed with { Tail = new MotionTail(5, -1), Amount = 3 });
        check(MotionEdits.Find(replaced, key) is { Tail: { Trail: 1, Settle: 0 }, Amount: 2 }, "an edit keeps the trail, settle and amount in range");

        var kinds = TimelineWindowViews.LayerKinds;
        check(kinds.IndexOf(MotionLayerKind.Tail) == kinds.IndexOf(MotionLayerKind.Jiggle) + 1 && LayerMenu.KindOf(LayerMenuItem.Tail) == MotionLayerKind.Tail &&
              !TimelineWindowViews.FaceLayerKinds.Contains(MotionLayerKind.Tail) && !LayerMenu.Items(false, true).Contains(LayerMenuItem.Tail) &&
              !LayerMenu.Items(true).Contains(LayerMenuItem.Tail) && !TimelineFace.Allows(MotionLayerKind.Tail, null),
            "the layer menu offers Tail right after Jiggle, and a face's or a prop's doesn't");
        check(MotionEdits.KindName(MotionLayerKind.Tail) == "Tail" &&
              TimelineWindowViews.LayerKindHint(MotionLayerKind.Tail) == "Make the tail trail the body's motion." &&
              Enum.GetValues<MotionLayerKind>().Where(kind => kind != MotionLayerKind.Tail).All(kind =>
                  TimelineUi.LayerIcon(kind) != TimelineUi.LayerIcon(MotionLayerKind.Tail) &&
                  TimelineWindowViews.LayerColour(kind) != TimelineWindowViews.LayerColour(MotionLayerKind.Tail)) &&
              TimelineUi.LayerIcons.Length == (int)MotionLayerKind.Tail + 1,
            "a tail layer has its own hint, icon and colour");

        check(LayerPanel.Summary(tailed, skeleton: Rig(5)) == "Trails 5 tail bones" && LayerPanel.Summary(tailed, skeleton: Rig(1)) == "Trails 1 tail bone" &&
              LayerPanel.Summary(tailed, skeleton: Rig(0)) == "This skeleton has no tail." && LayerPanel.Summary(tailed) == null,
            "the panel counts the tail bones a tail trails on the skeleton");
        check(TimelineWindowViews.LayerContent(tailed) == "Trail 50%, settle 50%" &&
              TimelineWindowViews.LayerContent(tailed with { Tail = new MotionTail(1, 0) }) == "Trail 100%, settle 0%",
            "a tail's line gives its trail and settle");

        check(BonePosing.TakesWholeClip([tailed]) && !BonePosing.TakesWholeClip([tailed with { Amount = 0 }]),
            "the Bones window reads a tail from the bake: one pose leaves it out");
        var rig = Rig(5);
        var bones = BonePosing.LayerBones(tailed, rig);
        check(bones.Changed.SetEquals(Enumerable.Range(0, 5).Select(TailBone)) &&
              BonePosing.StateOf(TailBone(2), tailed, 10, null, bones) == BoneState.Changed && BonePosing.StateOf(Spine, tailed, 10, null, bones) == BoneState.Animated &&
              BonePosing.StateText(BoneState.Changed, tailed) == "This layer makes it trail." &&
              TimelineWindowViews.LinkedBones(tailed, rig).SequenceEqual(Enumerable.Range(0, 5).Select(TailBone)) &&
              MotionTails.Moved(rig, tailed).SequenceEqual(Enumerable.Range(0, 5).Select(k => Index(rig, TailBone(k)))) &&
              MotionTails.Moved(rig, Tail(new MotionTail(), 60) with { Kind = MotionLayerKind.Swing }).IsEmpty,
            "the Bones window marks the tail bones a tail trails");
    }

    private const string Branch = "n_sippo_x";

    /// <summary>The <paramref name="k"/>th tail bone from the top: n_sippo_a, n_sippo_b and on.</summary>
    private static string TailBone(int k) => "n_sippo_" + (char)('a' + k);

    /// <summary>
    /// A small body: hips, waist, spine and a tail of <paramref name="bones"/> bones hanging back from the waist, <see cref="Length"/>
    /// from the top bone's head to the tip, each bone pointing along its own -Z; with <paramref name="branch"/> a second tail bone hangs
    /// from the top one beside the first. Every bone at rest, unturned; with <paramref name="turned"/> each tail bone's rest turn is its
    /// own, off the tail's line, while the tail still hangs in the same straight line.
    /// </summary>
    internal static SkeletonDescription Rig(int bones, bool branch = false, bool turned = false)
    {
        var segment = bones > 0 ? Length / bones : 0;
        var list = new List<(string Name, short Parent, Vector3 At, Quaternion Turn)>
        {
            ("n_root", -1, Vector3.Zero, Quaternion.Identity), (Hara, 0, Vector3.Zero, Quaternion.Identity), (Waist, 1, new(0, 1, 0), Quaternion.Identity),
            (Spine, 2, new(0, .1f, 0), Quaternion.Identity),
        };
        // Each tail bone's turn in the character's space; its rest turn and place are taken under its parent's.
        var above = Quaternion.Identity;
        for (var k = 0; k < bones; k++)
        {
            var model = turned ? Quaternion.CreateFromYawPitchRoll(.3f * k + .2f, .5f, -.4f + .2f * k) : Quaternion.Identity;
            var along = k == 0 ? new Vector3(0, 0, -.1f) : new Vector3(0, 0, -segment);
            var parentTurn = Quaternion.Inverse(above);
            list.Add((TailBone(k), (short)(k == 0 ? 2 : list.Count - 1), Vector3.Transform(along, parentTurn), Quaternion.Normalize(parentTurn * model)));
            above = model;
        }
        if (branch && bones > 0)
            list.Add((Branch, 4, new Vector3(.03f, 0, -segment), Quaternion.Identity));
        return new SkeletonDescription("tail", "", [.. list.Select(b => new SkeletonBone(b.Name, b.Parent, 0,
            new BoneTransform(b.At, b.Turn, Vector3.One)))], [], [], []);
    }

    /// <summary>
    /// A clip <paramref name="seconds"/> long on <paramref name="rig"/> whose <c>n_hara</c> sits at <paramref name="hara"/>(time in seconds),
    /// every other bone at rest or as <paramref name="pose"/> sets it, then as <paramref name="motion"/>(bone, time, value) moves it.
    /// </summary>
    private static MotionClip Clip(SkeletonDescription rig, int samples, float seconds, Func<float, Vector3> hara, bool loops = false,
        Func<string, BoneTransform, BoneTransform>? pose = null, Func<string, float, BoneTransform, BoneTransform>? motion = null)
    {
        var poses = Enumerable.Range(0, samples).Select(i =>
        {
            var t = seconds * i / (samples - 1);
            return rig.Bones.Select(bone =>
            {
                var value = bone.Name == Hara ? bone.Reference with { Position = hara(t) } : pose?.Invoke(bone.Name, bone.Reference) ?? bone.Reference;
                return motion?.Invoke(bone.Name, t, value) ?? value;
            }).ToArray();
        }).ToArray();
        var made = MotionClip.FromPoses(rig, seconds, poses);
        var clip = new MotionClip(rig, made.Duration, made.Samples) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    /// <summary>A loop of <paramref name="cycles"/> sways of the hips <paramref name="size"/> metres to each side, <paramref name="hz"/> a second.</summary>
    private static MotionClip Sway(SkeletonDescription rig, float hz, float cycles = 3, float size = .13f)
    {
        var seconds = cycles / hz;
        return Clip(rig, (int)MathF.Round(seconds * TimelineDocument.Fps) + 1, seconds, t => new Vector3(size * MathF.Sin(2 * MathF.PI * hz * t), 0, 0), true);
    }

    private static int End(MotionClip clip) => (int)MathF.Round(clip.Frame(clip.Samples - 1));

    private static MotionClip Applied(MotionClip source, MotionLayer layer)
    {
        var clip = source.Clone();
        MotionEvaluator.Apply(clip, [layer]);
        return clip;
    }

    private static int Index(SkeletonDescription rig, string bone) => MotionEvaluator.Index(rig)[bone];

    private static MotionTransform Model(MotionClip clip, int sample, string bone) =>
        MotionEvaluator.ModelSpace(clip.Skeleton, Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b)).ToArray())[Index(clip.Skeleton, bone)];

    /// <summary>The tip of tail bone <paramref name="k"/> of <paramref name="count"/>: the next one's head, or the last one's length on along its own -Z.</summary>
    private static Vector3 TipOf(MotionClip clip, int sample, int k, int count)
    {
        if (k < count - 1)
            return Model(clip, sample, TailBone(k + 1)).Position;
        var last = Model(clip, sample, TailBone(k));
        return last.Position + Vector3.Transform(new Vector3(0, 0, -Length / count), last.Rotation);
    }

    /// <summary>
    /// How long <paramref name="follow"/> trails <paramref name="lead"/> round a loop swaying <paramref name="hz"/> times a second (seconds), from
    /// their phases at that rate; the loop's last sample, its first again, left out.
    /// </summary>
    private static float LagOf(MotionClip clip, float hz, Func<int, float> lead, Func<int, float> follow)
    {
        double Phase(Func<int, float> value)
        {
            double sin = 0, cos = 0;
            for (var i = 0; i < clip.Samples - 1; i++)
            {
                var angle = 2 * Math.PI * hz * clip.Time(i);
                sin += value(i) * Math.Sin(angle);
                cos += value(i) * Math.Cos(angle);
            }
            return Math.Atan2(cos, sin);
        }
        var lag = Phase(lead) - Phase(follow);
        lag = Math.IEEERemainder(lag, 2 * Math.PI);
        return (float)(lag / (2 * Math.PI * hz));
    }

    /// <summary>How far tail bone <paramref name="k"/>'s own turn differs from <paramref name="clip"/>'s at <paramref name="sample"/> (degrees).</summary>
    private static float Bend(MotionClip moved, MotionClip clip, int sample, int k)
    {
        var bone = Index(clip.Skeleton, TailBone(k));
        return Degrees(moved.Get(sample, bone).Rotation, clip.Get(sample, bone).Rotation);
    }

    private static string Degrees(IEnumerable<float> angles) => string.Join(", ", angles.Select(angle => angle.ToString("0.#")));

    // From the turn between them, its axis part against its angle part: exact for small bends too, where an arc cosine rounds them off.
    private static float Degrees(Quaternion a, Quaternion b)
    {
        var between = Quaternion.Inverse(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        return 2 * MathF.Atan2(new Vector3(between.X, between.Y, between.Z).Length(), MathF.Abs(between.W)) * 180 / MathF.PI;
    }

    /// <summary>How far apart two turns' quaternions are, the nearer sign.</summary>
    private static float Gap(Quaternion a, Quaternion b) => (Quaternion.Dot(a, b) >= 0 ? a - b : a + b).Length();

    private static bool Identical(MotionClip a, MotionClip b) =>
        Enumerable.Range(0, a.Samples).All(i => Enumerable.Range(0, a.Bones).All(bone => a.Get(i, bone) == b.Get(i, bone)));

    private static BoneTransform Rest() => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private static MotionLayer Tail(MotionTail tail, int end) =>
        new("m1", MotionLayerKind.Tail, "Tail 1", 0, end, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear, Tail: tail);
}
