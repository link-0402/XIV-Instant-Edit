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
/// The Close loop fix layer: blends a looping clip's end into its start after every other layer. Its validation and
/// journals here; the test clip, rig and layer helpers are shared by the later sections.
/// </summary>
internal static class CloseLoopFixture
{
    private const string B1 = "j_b1", B2 = "j_b2";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Validation(check, reject);
        Journals(check);
        Apply(check);
        Edits(check);
        Seam(check);
        Views(check);
    }

    private static void Validation(Action<bool, string> check, Action<Action, string> reject)
    {
        MotionEvaluator.Validate(CloseLayer(JoinPlacement.After, 8));
        MotionEvaluator.Validate(CloseLayer(JoinPlacement.Before, 8));
        reject(() => MotionEvaluator.Validate(new MotionLayer("m1", MotionLayerKind.Fix, "Smooth jitter", 0, 30, 0, 0, .5f,
            PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth,
            Fix: new MotionFix(MotionFixKind.SmoothJitter, Placement: JoinPlacement.After))), "a placement on another fix is refused");
        reject(() => MotionEvaluator.Validate(CloseLayer(JoinPlacement.After, 8) with { Fix = new MotionFix(MotionFixKind.CloseLoop, Placement: (JoinPlacement)7) }),
            "an unknown placement is refused");
        reject(() => MotionEvaluator.Validate(CloseLayer(JoinPlacement.After, 8) with { Fix = new MotionFix(MotionFixKind.CloseLoop, Fade: 4) }),
            "a close loop with a game fade is refused");
        reject(() => MotionEvaluator.Validate(CloseLayer(JoinPlacement.After, 8) with { Fix = new MotionFix(MotionFixKind.CloseLoop, Axes: MotionAxes.Y) }),
            "a close loop with axes is refused");
        check(MotionEvaluator.Active(CloseLayer(JoinPlacement.Centered, 8)) && !MotionEvaluator.Active(CloseLayer(JoinPlacement.Centered, 8) with { Amount = 0 }) &&
              !MotionEvaluator.Active(CloseLayer(JoinPlacement.Centered, 8) with { Components = PoseComponents.Scale }),
            "a close loop is active with an amount and a rotation or position to change");
        check(!MotionEdits.Same(CloseLayer(JoinPlacement.Before, 8), CloseLayer(JoinPlacement.After, 8)) &&
              MotionEdits.Same(CloseLayer(JoinPlacement.After, 8), CloseLayer(JoinPlacement.After, 8)),
            "close loop layers differ by their placement");
        MotionEvaluator.Validate(CloseLayer(JoinPlacement.Centered, 8, seam: 0));
        MotionEvaluator.Validate(CloseLayer(JoinPlacement.Centered, 8, seam: MotionFix.MaxSeam));
        reject(() => MotionEvaluator.Validate(CloseLayer(JoinPlacement.Centered, 8, seam: MotionFix.MaxSeam + 1)), "a smooth seam over 32 frames is refused");
        reject(() => MotionEvaluator.Validate(CloseLayer(JoinPlacement.Centered, 8, seam: -1)), "a negative smooth seam is refused");
        reject(() => MotionEvaluator.Validate(new MotionLayer("m1", MotionLayerKind.Fix, "Smooth jitter", 0, 30, 0, 0, .5f,
            PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth, Fix: new MotionFix(MotionFixKind.SmoothJitter, Seam: 6))),
            "a smooth seam on another fix is refused");
        check(MotionFix.DefaultSeam == 4 && MotionFix.MaxSeam == 32 && new MotionFix(MotionFixKind.CloseLoop).Seam == 4, "a fix's smooth seam is 4 frames unless set, 32 at most");
        check(!MotionEdits.Same(CloseLayer(JoinPlacement.Centered, 8, seam: 4), CloseLayer(JoinPlacement.Centered, 8, seam: 6)), "close loop layers differ by their smooth seam");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-close-loop-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose06_loop.pap", "pose06_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var close = CloseLayer(JoinPlacement.After, 12);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(true, 0, null, [close]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 1 && MotionEdits.Same(loaded[0], close) && loaded[0].Fix is { Kind: MotionFixKind.CloseLoop, Placement: JoinPlacement.After } &&
                  loaded[0].End - loaded[0].Start == 12,
                "a journal keeps a close loop's kind, placement and length");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json["Request"]!["Timeline"]!["Motion"]![0]!["Fix"]!.AsObject().Remove("Placement"), "a journal stores a fix's placement as Placement");
            File.WriteAllText(path, json.ToJsonString());
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0].Fix is { Kind: MotionFixKind.CloseLoop, Placement: JoinPlacement.Centered },
                "a fix saved without a placement loads centered");

            var seamRequest = request with { Id = Guid.NewGuid(), Timeline = new AnimationTimelineEdit(true, 0, null, [CloseLayer(JoinPlacement.After, 12, seam: 9)]) };
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = seamRequest.Id, Request = AnimationCommitService.RecoveryRequest(seamRequest) });
            var seamed = new AnimationJournalStore(temp).Load().Single(journal => journal.Id == seamRequest.Id).Request.Timeline!.Motion[0];
            check(seamed.Fix!.Seam == 9, "a journal keeps a close loop's smooth seam");
            var seamPath = Path.Combine(temp, "AnimationEdits", seamRequest.Id.ToString("N"), "journal.json");
            var seamJson = JsonNode.Parse(File.ReadAllText(seamPath))!.AsObject();
            var removed = seamJson["Request"]!["Timeline"]!["Motion"]![0]!["Fix"]!.AsObject().Remove("Seam");
            File.WriteAllText(seamPath, seamJson.ToJsonString());
            var reseamed = new AnimationJournalStore(temp).Load().Single(journal => journal.Id == seamRequest.Id).Request.Timeline!.Motion[0];
            check(removed && reseamed.Fix!.Seam == MotionFix.DefaultSeam, "a fix saved without a smooth seam loads with 4");
        }
        finally { Directory.Delete(temp, true); }
    }

    private static void Apply(Action<bool, string> check)
    {
        var plain = LoopClip(61, 30);
        var b1 = Index(B1);
        check(plain.Loops && plain.Samples == 61 && LoopSeam.Frames(plain) == 30 &&
              Enumerable.Range(0, plain.Bones).All(b => plain.Get(60, b) == plain.Get(0, b)) &&
              MathF.Abs(Degrees(plain.Get(2, b1).Rotation, plain.Get(0, b1).Rotation) - 12) < .01f,
            "the test loop: 61 samples over 30 frames, b1 turning 12 degrees a frame, its last sample its first");

        check(MotionFixes.CloseSpans(CloseLayer(JoinPlacement.Centered, 9), 30) == ((25, 30), (0, 4)) &&
              MotionFixes.CloseSpans(CloseLayer(JoinPlacement.After, 8), 30) == ((30, 30), (0, 8)) &&
              MotionFixes.CloseSpans(CloseLayer(JoinPlacement.Before, 8), 30) == ((22, 30), (0, 0)),
            "close spans: centered splits the length, the end taking the odd frame; after changes only the start, before only the end");
        check(MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Centered, 9, seam: 5), 30) == ((27, 30), (0, 2)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Before, 8), 30) == ((26, 30), (0, 0)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.After, 8), 30) == ((30, 30), (0, 4)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Centered, 1), 30) == ((29, 30), (0, 0)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Centered, 8, seam: 0), 30) == ((30, 30), (0, 0)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.After, 8) with { Fix = FixLayerFixture.Loop() with { Seam = 6 } }, 30) == ((24, 30), (0, 0)),
            "seam spans: the smooth seam split as the placement says, kept to each side's frames; a match's all at the end");

        // The offset ramps b1 20 degrees about X over frames 10 to 30: the end pops and turns on X, the start doesn't.
        var turned = Applied(plain, Turn());
        var closed = Applied(plain, Turn(), CloseLayer(JoinPlacement.Centered, 8));
        var (open, shut) = (Gap(turned), Gap(closed));
        var typical = LoopSeam.Analyze(closed, 0, LoopSeam.Frames(closed)).TypicalSpeed;
        check(open.MeanAngle >= LoopSeam.PopDegrees && shut.MeanAngle < .01f && MathF.Abs(shut.SpeedOut - shut.SpeedIn) < .05f * typical,
            $"close loop: a popping seam closes ({open.MeanAngle:0.###} to {shut.MeanAngle:0.####} degrees, speed jump {MathF.Abs(shut.SpeedOut - shut.SpeedIn):0.####} of {typical:0.###})");
        var (openKink, shutKink) = (Kink(turned, b1), Kink(closed, b1));
        check(openKink > .5f && shutKink < .05f * 12,
            $"close loop speed: b1 leaves the end at the speed it leaves the start ({openKink:0.###} to {shutKink:0.####} degrees a frame apart)");

        // A longer blend bends less near the seam, so what's left of the jump there is the speed gap's own.
        var longKinks = Enum.GetValues<JoinPlacement>().Select(place => Kink(Applied(plain, Turn(), CloseLayer(place, 24)), b1)).ToArray();
        check(longKinks.All(kink => kink < .1f),
            $"close loop speed, long: every placement matches the speeds ({string.Join(", ", longKinks.Select(kink => kink.ToString("0.####")))} degrees a frame apart)");

        foreach (var place in Enum.GetValues<JoinPlacement>())
        {
            var layer = CloseLayer(place, 8);
            var (endSpan, startSpan) = MotionFixes.CloseSpans(layer, 30);
            var placed = Applied(plain, Turn(), layer);
            var outside = Enumerable.Range(0, placed.Samples - 1).Where(i => !Inside(placed.Frame(i), endSpan) && !Inside(placed.Frame(i), startSpan)).ToArray();
            var inside = Enumerable.Range(0, placed.Samples - 1).Except(outside);
            check(outside.Length > 30 && outside.All(i => Enumerable.Range(0, placed.Bones).All(b => placed.Get(i, b) == turned.Get(i, b))) &&
                  inside.Any(i => placed.Get(i, b1) != turned.Get(i, b1)) && Gap(placed).MeanAngle < .01f,
                $"close loop {place}: it closes and changes only the samples in its windows");
        }

        var half = Gap(Applied(plain, Turn(), CloseLayer(JoinPlacement.Centered, 8, .5f)));
        check(MathF.Abs(half.MeanAngle - open.MeanAngle / 2) < .05f * open.MeanAngle / 2,
            $"close loop half: 50% leaves half the gap ({half.MeanAngle:0.###} of {open.MeanAngle:0.###} degrees)");
        var single = Gap(Applied(plain, Turn(), CloseLayer(JoinPlacement.Centered, 1, .5f)));
        check(MotionFixes.CloseSpans(CloseLayer(JoinPlacement.Centered, 1), 30) == ((29, 30), (0, 0)) &&
              MathF.Abs(single.MeanAngle - open.MeanAngle / 2) < .05f * open.MeanAngle / 2,
            $"close loop one frame: a centered blend with no start frames gives the end all of it ({single.MeanAngle:0.###} degrees left)");

        var once = Once(plain);
        check(Bits(Applied(once, Turn(), CloseLayer(JoinPlacement.Centered, 8)), Applied(once, Turn())),
            "close loop plays once: on a clip the game doesn't loop it changes nothing");
        var loop = FixLayerFixture.Loop();
        var match = new MotionLayer("m1", MotionLayerKind.Fix, "Match loop", 22, 30, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position,
            MotionInterpolation.Smooth, Fix: loop);
        var matched = Applied(once, match, CloseLayer(JoinPlacement.Centered, 8));
        var landed = matched.Get(matched.Samples - 1, b1);
        check(Degrees(landed.Rotation, loop.LoopFirst![B1].Rotation) < .01f && Vector3.Distance(landed.Position, loop.LoopFirst[B1].Position) < 1e-4f &&
              Bits(matched, Applied(once, match)),
            "close loop on a startup: the match lands and the close loop changes nothing");

        // Review focus 1: a blend longer than the clip.
        var tiny = LoopClip(2, 1);
        var shortClip = LoopClip(5, 4);
        var fits = Enum.GetValues<JoinPlacement>().All(place =>
        {
            var layer = CloseLayer(place, 8) with { Start = 0, End = 500 };
            Applied(tiny, Turn(), layer);
            var shortClosed = Applied(shortClip, layer);
            return Within(MotionFixes.CloseSpans(layer, 1), 1) && Within(MotionFixes.CloseSpans(layer, 4), 4) &&
                   Within(MotionFixes.CloseSpans(layer, 0), 0) && Gap(shortClosed).MeanAngle < .01f;
        });
        check(fits, "close loop long: a blend longer than the clip keeps its windows on the clip, and a 2-sample loop doesn't throw");
        var seamFits = Enum.GetValues<JoinPlacement>().All(place =>
        {
            var layer = CloseLayer(place, 8, seam: MotionFix.MaxSeam) with { Start = 0, End = 500 };
            var (tinyClosed, shortClosed) = (Applied(tiny, Turn(), layer), Applied(shortClip, layer));
            return Finite(tinyClosed) && Finite(shortClosed) && Gap(shortClosed).MeanAngle < .01f;
        });
        check(seamFits, "close loop long, smooth seam 32: a seam longer than the clip doesn't throw, stays finite, and the 5-sample loop closes");

        // Review focus 2: a loop already closed moves nowhere without a smooth seam.
        var still = Applied(plain, CloseLayer(JoinPlacement.Centered, 8, seam: 0));
        var reference = Applied(plain);
        check(Enumerable.Range(0, still.Samples).All(i => Enumerable.Range(0, still.Bones).All(b =>
                  Degrees(still.Get(i, b).Rotation, reference.Get(i, b).Rotation) < .01f &&
                  Vector3.Distance(still.Get(i, b).Position, reference.Get(i, b).Position) < 1e-5f)),
            "close loop closed: a loop whose end already runs into its start is left as it is");

        // A lone twist on the first frame, the last frame on the second (a smoking pack's idle, 5.7 degrees on the
        // legs): the close landed the end on the twist moving at its 6 degrees a frame back, swinging the legs 14 degrees.
        // At twice the key rate the sample after the twist lies halfway and goes back with it.
        var twisted = Clip([.. Enumerable.Range(0, 31).Select(i => new[] { T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitY, i == 0 ? 6 : .4f)), T(Vector3.UnitY) })], 30);
        var twistedTwice = Clip([.. Enumerable.Range(0, 61).Select(i => new[] { T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitY, i == 0 ? 6 : i == 1 ? 3.2f : .4f)), T(Vector3.UnitY) })], 30);
        foreach (var source in new[] { twisted, twistedTwice })
            foreach (var place in Enum.GetValues<JoinPlacement>())
            {
                var untwisted = Applied(source, CloseLayer(place, 8));
                var most = Enumerable.Range(0, source.Samples).Max(i => Degrees(untwisted.Get(i, b1).Rotation, Q(Vector3.UnitY, .4f)));
                check(most < .05f, $"close loop twist {place}, {source.Samples} samples: a lone twist on the seam goes, and the still end stays still ({most:0.###} degrees off at most)");
            }
        var halfTwist = Applied(twisted, CloseLayer(JoinPlacement.Centered, 8, .5f));
        var halfLeft = Degrees(halfTwist.Get(0, b1).Rotation, Q(Vector3.UnitY, .4f));
        check(halfLeft > 1 && halfLeft < 4,
            $"close loop twist half: 50% leaves part of the twist ({halfLeft:0.##} of 5.6 degrees)");

        // Review focus 4: an end 170 degrees round from the start closes the short way.
        var wide = Clip([.. Enumerable.Range(0, 31).Select(i => new[] { T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitY, 170 * i / 30f)), T(Vector3.UnitY) })], 30);
        var unfixed = Applied(wide);
        // The same clip with its first sample's quaternion negated: the same turns, so the same result.
        var flipped = wide.Clone();
        flipped.Set(0, b1, flipped.Get(0, b1) with { Rotation = Quaternion.Negate(flipped.Get(0, b1).Rotation) });
        foreach (var place in Enum.GetValues<JoinPlacement>())
        {
            var wideClosed = Applied(wide, CloseLayer(place, 8));
            var most = Enumerable.Range(0, wide.Samples).Max(i => Degrees(wideClosed.Get(i, b1).Rotation, unfixed.Get(i, b1).Rotation));
            check(Gap(wideClosed).MeanAngle < .01f && most <= 175,
                $"close loop wide {place}: a 170-degree gap closes the short way (turns {most:0.#} degrees at most)");
            var flippedClosed = Applied(flipped, CloseLayer(place, 8));
            var apart = Enumerable.Range(0, wide.Samples).Max(i => Degrees(flippedClosed.Get(i, b1).Rotation, wideClosed.Get(i, b1).Rotation));
            check(apart < .01f, $"close loop wide {place}, first quaternion negated: the same result ({apart:0.####} degrees apart at most)");
        }

        // The seam blend: the gap spread over the whole blend, the Smooth seam frames at the seam rebuilt as one cubic.
        var gapped = Sway(3, 2.25f, 2);              // b1: a 5-degree gap, speeds 0.29 degrees a frame apart
        var swayOpen = Applied(gapped);
        foreach (var n in new[] { 8, 30, 150 })
            check(Off(Applied(gapped, Long(JoinPlacement.Centered, n, 0)), swayOpen) <= 2.52f && Gap(Applied(gapped, Long(JoinPlacement.Centered, n, 0))).MeanAngle < .01f,
                $"seam blend spread, {n} frames: without a smooth seam b1 stays within half its gap and the seam closes ({Off(Applied(gapped, Long(JoinPlacement.Centered, n, 0)), swayOpen):0.###} degrees)");
        var (at30, at150) = (Off(Applied(gapped, Long(JoinPlacement.Centered, 30, 8)), swayOpen), Off(Applied(gapped, Long(JoinPlacement.Centered, 150, 8)), swayOpen));
        check(at30 <= 2.8f && at150 <= at30 + .02f, $"seam blend length: a longer blend is never worse ({at30:0.###} at 30 frames, {at150:0.###} at 150)");
        var (kinkSeam, kinkNone) = (Kink(Applied(gapped, Long(JoinPlacement.Centered, 150, 8)), b1), Kink(Applied(gapped, Long(JoinPlacement.Centered, 150, 0)), b1));
        check(kinkSeam < .05f && kinkNone > .15f,
            $"seam blend speed: a smooth seam of 8 leaves no speed jump at the seam, none leaves the motion's own ({kinkSeam:0.####} and {kinkNone:0.###} degrees a frame apart)");
        foreach (var place in new[] { JoinPlacement.Before, JoinPlacement.After })
        {
            var sided = Applied(gapped, Long(place, 30, 4));
            check(Off(sided, swayOpen) <= 5.3f && Gap(sided).MeanAngle < .01f,
                $"seam blend {place}: one side takes the whole gap and no more ({Off(sided, swayOpen):0.###} degrees)");
        }

        var noisy = Sway(3, 2, 2, f => f == 199 ? .1f : 0);
        var (calm, shaken) = (Applied(Sway(3, 2, 2), Long(JoinPlacement.Centered, 150, 0)), Applied(noisy, Long(JoinPlacement.Centered, 150, 0)));
        check(Off(shaken, calm) <= .11f, $"seam blend noise: one key 0.1 degrees off before the end moves nothing else ({Off(shaken, calm):0.###} degrees apart at most)");

        var snapped = Applied(Snap(), Long(JoinPlacement.Centered, 8, 8));
        check(Gap(Applied(Snap())).MeanAngle < .01f && SeamStep(Applied(Snap())) > 2.5f && SeamStep(snapped) < 1.5f && Gap(snapped).MeanAngle < .01f,
            $"seam blend snap: with no gap to close, a smooth seam of 8 takes a 2.78-degree step beside the seam down ({SeamStep(snapped):0.##} degrees a frame)");

        // A loop that already closes: within 0.01 degrees and a millimetre with the default smooth seam of 4.
        var kept = Applied(plain, CloseLayer(JoinPlacement.Centered, 8));
        check(Enumerable.Range(0, kept.Samples).All(i => Enumerable.Range(0, kept.Bones).All(b =>
                  Degrees(kept.Get(i, b).Rotation, reference.Get(i, b).Rotation) < .01f && Vector3.Distance(kept.Get(i, b).Position, reference.Get(i, b).Position) < 1e-3f)),
            "seam blend clean: rebuilding 4 frames of a loop that already closes barely moves it");

        // The offset leaves b1 a 20-degree gap, its speed about 2 degrees a frame apart across the seam once the ease turns it:
        // each side takes half the gap, the rebuild about an eighth of that speed gap times its frames more, and the rebuilt
        // frames' edges carry on at the speed beside them.
        var coarseArrived = Applied(LoopClip(31, 30), Turn());
        var coarse = Applied(LoopClip(31, 30), Turn(), CloseLayer(JoinPlacement.Centered, 8));
        var (coarseOff, coarseJump) = (Off(coarse, coarseArrived), MathF.Max(SpeedJump(coarse, 28), SpeedJump(coarse, 2)));
        check(Gap(coarse).MeanAngle < .01f && coarseOff <= 11.1f && coarseJump < .5f,
            $"seam blend rate: a clip at one sample a frame closes, within half its gap and no jump at the rebuilt edges ({coarseOff:0.###} degrees, {coarseJump:0.###} a frame)");
        var whole = Applied(plain, Turn(), CloseLayer(JoinPlacement.Centered, 8, seam: 8));
        var (wholeOff, wholeJump) = (Off(whole, turned), MathF.Max(SpeedJump(whole, 26), SpeedJump(whole, 4)));
        check(Gap(whole).MeanAngle < .01f && Enumerable.Range(0, whole.Samples).All(i => float.IsFinite(whole.Get(i, b1).Rotation.W)) && wholeOff <= 12.1f && wholeJump < .25f,
            $"seam blend full: a smooth seam as long as the blend carries the gap across the rebuilt frames ({wholeOff:0.###} degrees, {wholeJump:0.###} a frame at the edges)");

        // A bone turning faster than 180 degrees across the rebuilt frames, no gap: the cubic follows the turn the long way.
        foreach (var (rate, seam) in new[] { (7.2f, 32), (18f, 16), (25.2f, 8), (18f, 8) })
        {
            var spinning = Clip([.. Enumerable.Range(0, 401).Select(i => new[] { T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitY, rate * i / 2f)), T(Vector3.UnitY) })], 200);
            var (spun, spinArrived) = (Applied(spinning, Long(JoinPlacement.Centered, 40, seam)), Applied(spinning));
            var spinOff = Off(spun, spinArrived);
            var back = Enumerable.Range(0, spun.Samples - 1).Count(i => Forward(spun, i, b1) <= 0);
            check(spinOff < .5f && back == 0,
                $"seam blend fast: a bone turning faster than 180 degrees across the rebuilt frames keeps turning forward ({rate} a frame, seam {seam}: {spinOff:0.###} degrees off, {back} steps back)");
        }

        // Review R1: a bone spinning near a whole turn across the rebuilt frames while it leans a little about X. The short
        // way to the in pose is then mostly the lean, and going round its axis swung the bone far off its motion. Swapped:
        // the lean about the bone's own X, the spin about the parent's Y.
        foreach (var (rate, lean, seam, swapped) in new[] { 9f, 10.8f, 12.6f, 14.4f }
                     .SelectMany(rate => new[] { 1f, 3f, 8f }.SelectMany(lean => new[] { (rate, lean, 32, false), (rate, lean, 32, true) }))
                     .Concat([(10.8f, 0f, 32, false), (10.8f, 0f, 8, false)]))
        {
            var leaning = Clip([.. Enumerable.Range(0, 401).Select(i =>
            {
                var (tilt, spin) = (Q(Vector3.UnitX, lean * MathF.Sin(2 * MathF.PI * i / 2f / 100)), Q(Vector3.UnitY, rate * i / 2f));
                return new[] { T(Vector3.Zero), T(Vector3.UnitX, swapped ? spin * tilt : tilt * spin), T(Vector3.UnitY) };
            })], 200);
            var (leant, leanArrived) = (Applied(leaning, Long(JoinPlacement.Centered, 40, seam)), Applied(leaning));
            var leanOff = Off(leant, leanArrived);
            var back = Enumerable.Range(0, leant.Samples - 1).Count(i => Forward(leant, i, b1) <= 0);
            check(leanOff <= lean + .5f && back == 0,
                $"seam blend spin and lean: a bone that spins and leans across the rebuilt frames keeps to its motion ({rate} a frame, lean {lean}{(swapped ? " swapped" : "")}, seam {seam}: {leanOff:0.###} degrees off, {back} steps back)");
        }

        // A bone that flaps 12 degrees either way every frame, all clip long (a jiggling chain baked into the clip, seen
        // 2026-11-23): its speed at a rebuilt edge is one flap's, and carried across the seam frames it swung the bone far
        // round (138 degrees at Smooth seam 16 on a real clip). Its speed changes no more sharply at the seam than anywhere
        // else, so the Smooth seam frames aren't rebuilt and it keeps within its own flapping.
        var flapping = Sway(3, 2, 0, f => f % 2 == 0 ? 12 : -12);
        var flapArrived = Applied(flapping);
        // At a blend as long as the loop no frame is left as it arrived to compare with: the frames outside the rebuilt ones are.
        foreach (var (blend, seam) in new[] { (40, 8), (40, 16), (40, 32), (199, 16), (200, 16) })
        {
            var flapped = Applied(flapping, Long(JoinPlacement.Centered, blend, seam));
            var near = seam / 2 + 3;
            float Fastest(MotionClip clip) => Enumerable.Range(-near, 2 * near).Select(f => (f + 200) % 200)
                .Max(at => Degrees(LoopSeam.Rotations(clip, at, [b1])[0], LoopSeam.Rotations(clip, at + 1, [b1])[0]));
            // b1's turn about Y at each sample within `near` frames of the seam, in degrees.
            float[] Angles(MotionClip clip) => [.. Enumerable.Range(-2 * near, 4 * near + 1).Select(i => (i + 400) % 400)
                .Select(i => MotionCutter.Log(Quaternion.Normalize(clip.Get(i, b1).Rotation) is var q && q.W < 0 ? Quaternion.Negate(q) : q).Y * 180 / MathF.PI)];
            var (own, rebuilt) = (Angles(flapArrived), Angles(flapped));
            var (flapStep, ownStep) = (Fastest(flapped), Fastest(flapArrived));
            check(Gap(flapped).MeanAngle < .01f && rebuilt.Min() >= own.Min() - 1 && rebuilt.Max() <= own.Max() + 1 && flapStep <= ownStep + .5f,
                $"seam blend shaking bone, blend {blend}, seam {seam}: the rebuilt frames keep within its own flapping ({rebuilt.Min():0.#} to {rebuilt.Max():0.#} degrees against its own {own.Min():0.#} to {own.Max():0.#}, fastest step {flapStep:0.#} against {ownStep:0.#})");
        }

        // b1's turn about Y at each sample within `samples` of the seam, in degrees.
        float[] AboutY(MotionClip clip, int samples) => [.. Enumerable.Range(-samples, 2 * samples + 1).Select(i => (i + clip.Samples - 1) % (clip.Samples - 1))
            .Select(i => MotionCutter.Log(Quaternion.Normalize(clip.Get(i, b1).Rotation) is var q && q.W < 0 ? Quaternion.Negate(q) : q).Y * 180 / MathF.PI)];

        // A bone flapping 2 degrees either way every frame whose loop ends 20 degrees round from its start: the gap tips its
        // seam past the limit, so the Smooth seam frames are rebuilt, and each edge's speed is then one flap's. Unheld, the
        // rebuilt frames bulged 9 degrees past its own flapping (review 2026-11-23); held as a match's are, an edge may still
        // pull back by the whole turn, about 2 degrees past it here.
        var jiggle = Sway(0, 0, 20, f => f % 2 == 0 ? 2 : -2);
        var (jiggled, jiggleSpread, jiggleArrived) = (Applied(jiggle, Long(JoinPlacement.Centered, 8, 8)), Applied(jiggle, Long(JoinPlacement.Centered, 8, 0)), Applied(jiggle));
        var (jiggleOwn, jiggleRebuilt, jiggleApart) = (AboutY(jiggleArrived, 16), AboutY(jiggled, 16), Off(jiggled, jiggleSpread));
        check(Gap(jiggled).MeanAngle < .01f && jiggleApart > .5f && jiggleRebuilt.Min() >= jiggleOwn.Min() - 3 && jiggleRebuilt.Max() <= jiggleOwn.Max() + 3,
            $"seam blend shaking bone with a gap: the rebuilt frames keep near its own flapping ({jiggleRebuilt.Min():0.##} to {jiggleRebuilt.Max():0.##} degrees against its own {jiggleOwn.Min():0.##} to {jiggleOwn.Max():0.##}, {jiggleApart:0.#} from the spread alone)");

        // A bone shaking 5 degrees either way over 8 frames, with a 2-degree gap: at Blend over 196 or 198 of 200 frames,
        // the PDE keeps the envelope and per-frame speed strictly within its own flapping without overshoot.
        var slowShake = Sway(5, 25, 2);
        var slowArrived = Applied(slowShake);
        foreach (var blend in new[] { 40, 196, 198 })
        {
            var shakenSlow = Applied(slowShake, Long(JoinPlacement.Centered, blend, 16));
            var near = 16 / 2 + 3;
            float FastestSlow(MotionClip clip) => Enumerable.Range(-near, 2 * near).Select(f => (f + 200) % 200)
                .Max(at => Degrees(LoopSeam.Rotations(clip, at, [b1])[0], LoopSeam.Rotations(clip, at + 1, [b1])[0]));
            var (own, rebuilt) = (AboutY(slowArrived, 2 * near), AboutY(shakenSlow, 2 * near));
            var (slowStep, ownStep) = (FastestSlow(shakenSlow), FastestSlow(slowArrived));
            check(Gap(shakenSlow).MeanAngle < .01f && rebuilt.Min() >= own.Min() - 1 && rebuilt.Max() <= own.Max() + 1 && slowStep <= ownStep + .5f,
                $"seam blend slow shake, blend {blend}: a smooth seam of 16 keeps within its own shaking ({rebuilt.Min():0.#} to {rebuilt.Max():0.#} against {own.Min():0.#} to {own.Max():0.#}, step {slowStep:0.#} against {ownStep:0.#})");
        }

        // A bone whose speed already carries across the seam, slow or fast, barely moves under a Smooth seam of 16.
        // A snapping one is still smoothed (seam blend snap, above).
        var spinningOn = Clip([.. Enumerable.Range(0, 401).Select(i => new[] { T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitY, 18 * i / 2f)), T(Vector3.UnitY) })], 200);
        foreach (var (name, smooth) in new[] { ("drifting", Sway(3, 2, 2)), ("spinning", spinningOn) })
        {
            var apart = Off(Applied(smooth, Long(JoinPlacement.Centered, 40, 16)), Applied(smooth, Long(JoinPlacement.Centered, 40, 0)));
            check(apart < .02f, $"seam blend smooth already, {name}: a smooth seam of 16 leaves b1 nearly as the spread alone does ({apart:0.####} degrees apart)");
        }

        // No double-pump / dead-stop hitch: a unified single-quintic gap spread peaks in speed at the seam rather than braking to 0.
        var linearGap = Applied(Sway(0, 0, 40));
        foreach (var seam in new[] { 0, 8 })
        {
            var unified = Applied(linearGap, Long(JoinPlacement.Centered, 30, seam));
            var blendSteps = Enumerable.Range(185, 30).Select(f => f % 200)
                .Select(at => Degrees(LoopSeam.Rotations(unified, at, [b1])[0], LoopSeam.Rotations(unified, at + 1, [b1])[0])).ToArray();
            var seamFrameStep = Degrees(LoopSeam.Rotations(unified, 199, [b1])[0], LoopSeam.Rotations(unified, 0, [b1])[0]);
            check(Gap(unified).MeanAngle < .01f && seamFrameStep >= .95f * blendSteps.Max() && seamFrameStep > 2f,
                $"seam blend single ease, seam {seam}: seam step is the peak rather than halting ({seamFrameStep:0.###} of {blendSteps.Max():0.###} degrees a frame)");
        }

        // A bone with a mid-clip acceleration spike larger than its seam direction reversal is still smoothed across the seam.
        var midFlick = Sway(0, 0, 0, f => (f == 100 ? 12f : 0f) + (Math.Min(f, 200 - f) < 20 ? 40f * Math.Min(f, 200 - f) / 20f : 40f));
        var midClosed = Applied(midFlick, Long(JoinPlacement.Centered, 40, 12));
        var (midOpenKink, midClosedKink) = (Kink(Applied(midFlick), b1), Kink(midClosed, b1));
        var seamBand = AboutY(midClosed, 40);
        check(Gap(midClosed).MeanAngle < .01f && midClosedKink < .2f * midOpenKink && seamBand.Min() >= -.5f && seamBand.Max() <= 40.5f,
            $"seam blend mid-clip spike: seam reversal smooths despite larger mid-clip flick ({midOpenKink:0.###} to {midClosedKink:0.###} degrees a frame, range {seamBand.Min():0.#} to {seamBand.Max():0.#})");

        // Kinematic chain coherence: a parent bobbing into the seam and a counter-bobbing child preserve smooth combined motion.
        var bobChild = Index(B2);
        var counterBob = Clip([.. Enumerable.Range(0, 401).Select(i =>
        {
            var f = i / 2f;
            var d = MathF.Min(f, 200 - f);
            var bob = .03f * MathF.Exp(-d * d / 18f);
            return new[] { T(Vector3.Zero), T(new Vector3(1, bob + .035f * f / 200f, 0)), T(new Vector3(0, 1 - bob, 0)) };
        })], 200);
        var bobClosed = Applied(counterBob, Long(JoinPlacement.Centered, 58, 8));
        var worstCombinedStep = Enumerable.Range(-10, 20).Select(f => (f + 200) % 200).Max(f =>
        {
            float SumY(int at) => LoopSeam.Positions(bobClosed, at, [b1, bobChild]).Sum(p => p.Y);
            return MathF.Abs(SumY(f + 1) - SumY(f));
        });
        check(Gap(bobClosed).WorstMove < 1e-4f && worstCombinedStep < .0015f,
            $"seam blend chain coherence: parent and child smooth together (worst combined step {worstCombinedStep * 1000:0.###} mm)");

        // Review focus R1: a clip whose last sample is off a whole frame, and one at 8 samples a frame.
        foreach (var source in new[] { LoopClip(31, 30.4f), LoopClip(241, 30) })
        {
            var layer = CloseLayer(JoinPlacement.Centered, 8);
            var (closedRate, arrived) = (Applied(source, Turn(), layer), Applied(source, Turn()));
            var last = source.Samples - 1;
            var (endSpan, startSpan) = MotionFixes.CloseSpans(layer, source.Frame(last));
            var untouched = Enumerable.Range(0, last).Where(i => !Inside(source.Frame(i), endSpan) && !Inside(source.Frame(i), startSpan)).ToArray();
            check(Enumerable.Range(0, source.Bones).All(b => Degrees(closedRate.Get(last, b).Rotation, closedRate.Get(0, b).Rotation) < .01f) && Finite(closedRate) &&
                  untouched.Length > 10 && untouched.All(i => Enumerable.Range(0, source.Bones).All(b => closedRate.Get(i, b) == arrived.Get(i, b))),
                $"seam blend, {source.Samples} samples over {source.Frame(last):0.#} frames: the last sample is the first, and outside the windows nothing changes");
        }

        // R4: a layer limited to b1's rotation leaves b2 and b1's position as they arrived.
        var snapping = Clip([.. Enumerable.Range(0, 61).Select(i => new[]
        {
            T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitX, 20 * i / 60f)), T(new Vector3(0, 1 + .06f * i / 60, 0)),
        })], 30);
        var limited = Applied(snapping, CloseLayer(JoinPlacement.Centered, 8) with { Bones = [B1], Components = PoseComponents.Rotation });
        var asArrived = Applied(snapping);
        var b2 = Index(B2);
        check(Enumerable.Range(0, snapping.Samples).All(i => limited.Get(i, b2) == asArrived.Get(i, b2) && limited.Get(i, b1).Position == asArrived.Get(i, b1).Position) &&
              Degrees(limited.Get(snapping.Samples - 1, b1).Rotation, limited.Get(0, b1).Rotation) < .01f,
            "seam blend limited: only b1's rotation closes; b2 and b1's position stay bit for bit");

        // R5: at 50% every sample goes no farther than the full close takes it.
        var halfway = Applied(plain, Turn(), CloseLayer(JoinPlacement.Centered, 8, .5f));
        var fully = Applied(plain, Turn(), CloseLayer(JoinPlacement.Centered, 8));
        check(Enumerable.Range(0, plain.Samples).All(i => Degrees(halfway.Get(i, b1).Rotation, turned.Get(i, b1).Rotation) <=
                  Degrees(fully.Get(i, b1).Rotation, turned.Get(i, b1).Rotation) + .01f),
            "seam blend half: at 50% b1 is never farther from the arriving motion than the full close puts it");
    }

    /// <summary>A 100-frame document holding one Close loop layer of <paramref name="place"/>, and the layer's key.</summary>
    private static TimelineDocument WithClose(JoinPlacement place, out string key) =>
        MotionEdits.AddFix(new TimelineDocument(100, 100, null, [], 1), new MotionFix(MotionFixKind.CloseLoop, Placement: place), out key, out _);

    private static void Edits(Action<bool, string> check)
    {
        var doc = new TimelineDocument(100, 100, null, [], 1);
        var added = MotionEdits.AddFix(doc, new MotionFix(MotionFixKind.CloseLoop), out var key, out var error);
        check(error == null && MotionEdits.Find(added, key) is
              {
                  Kind: MotionLayerKind.Fix, Name: "Close loop", Start: 92, End: 100, FadeIn: 0, FadeOut: 0, Amount: 1,
                  Components: PoseComponents.Rotation | PoseComponents.Position, Fix.Placement: JoinPlacement.Centered,
              },
            "Close loop spans the clip's last 8 frames at full blend, centered");
        check(MotionEdits.Find(WithClose(JoinPlacement.After, out var afterAdded), afterAdded) is { Start: 0, End: 8 } &&
              MotionEdits.Find(WithClose(JoinPlacement.Before, out var beforeAdded), beforeAdded) is { Start: 92, End: 100 },
            "a Close loop added after places its 8 frames at the start, before at the end");
        check(MotionEdits.Find(MotionEdits.AddFix(doc, new MotionFix(MotionFixKind.CloseLoop), out var fitKey, out _, 40), fitKey) is { Start: 60, End: 100, Fix.Placement: JoinPlacement.Centered } &&
              MotionEdits.Find(MotionEdits.AddFix(doc, new MotionFix(MotionFixKind.CloseLoop, Placement: JoinPlacement.After), out var fitAfter, out _, 500), fitAfter) is { Start: 0, End: 100 } &&
              MotionEdits.Find(MotionEdits.AddFix(doc, new MotionFix(MotionFixKind.SmoothJitter), out var smoothFit, out _, 40), smoothFit) is { Start: 0, End: 100 },
            "a Close loop added over the frames its gap needs keeps them, down to the clip's; other fixes ignore them");
        check(MotionEdits.IsAnchored(MotionEdits.Find(added, key)!) && !MotionEdits.IsMatch(MotionEdits.Find(added, key)!) &&
              MotionEdits.IsAnchored(CloseLayer(JoinPlacement.After, 8) with { Fix = FixLayerFixture.Loop() }) && !MotionEdits.IsAnchored(CloseLayer(JoinPlacement.After, 8) with { Fix = null }),
            "a Close loop and a Match are anchored; only the Match is a Match");

        var after = MotionEdits.SetFixPlacement(added, key, JoinPlacement.After);
        check(MotionEdits.Find(after, key) is { Start: 0, End: 8, Fix.Placement: JoinPlacement.After } &&
              MotionEdits.Find(MotionEdits.SetFixPlacement(after, key, JoinPlacement.Before), key) is { Start: 92, End: 100, Fix.Placement: JoinPlacement.Before } &&
              MotionEdits.Find(MotionEdits.SetFixPlacement(MotionEdits.SetFixPlacement(after, key, JoinPlacement.Before), key, JoinPlacement.Centered), key) is { Start: 92, End: 100 } &&
              ReferenceEquals(MotionEdits.SetFixPlacement(added, key, JoinPlacement.Centered), added) && ReferenceEquals(MotionEdits.SetFixPlacement(after, key, JoinPlacement.After), after) &&
              ReferenceEquals(MotionEdits.SetFixPlacement(added, "nope", JoinPlacement.After), added),
            "the placement re-anchors the layer's frames and keeps its length; the one it has, or a missing layer, changes nothing");
        var smoothed = MotionEdits.AddFix(doc, new MotionFix(MotionFixKind.SmoothJitter), out var smoothKey, out _);
        check(ReferenceEquals(MotionEdits.SetFixPlacement(smoothed, smoothKey, JoinPlacement.After), smoothed), "only a Close loop has a placement to set");
        check(MotionEdits.Find(MotionEdits.SetFixSeam(added, key, 10), key) is { Fix.Seam: 10, Start: 92, End: 100 } &&
              MotionEdits.Find(MotionEdits.SetFixSeam(added, key, 99), key)!.Fix!.Seam == 32 && MotionEdits.Find(MotionEdits.SetFixSeam(added, key, -3), key)!.Fix!.Seam == 0 &&
              ReferenceEquals(MotionEdits.SetFixSeam(added, key, 4), added) && ReferenceEquals(MotionEdits.SetFixSeam(added, "nope", 6), added) &&
              ReferenceEquals(MotionEdits.SetFixSeam(smoothed, smoothKey, 6), smoothed),
            "Smooth seam is set on a Close loop or a Match, clamped to 0 to 32; another layer, a missing one or the same value changes nothing");

        check(MotionEdits.Find(MotionEdits.SetFixLength(added, key, 12), key) is { Start: 88, End: 100 } &&
              MotionEdits.Find(MotionEdits.SetFixLength(after, key, 12), key) is { Start: 0, End: 12 } &&
              MotionEdits.Find(MotionEdits.SetFixLength(after, key, 500), key) is { Start: 0, End: 100 } &&
              MotionEdits.Find(MotionEdits.SetFixLength(after, key, 0), key) is { Start: 0, End: 1 } &&
              ReferenceEquals(MotionEdits.SetFixLength(added, key, 8), added) && ReferenceEquals(MotionEdits.SetFixLength(after, key, 8), after),
            "Blend over sets a Close loop's length from the end its placement anchors to");

        // The canvas: the bar and the fades stay; the edge away from the anchor sets the length.
        var before = MotionEdits.SetFixPlacement(added, key, JoinPlacement.Before);
        check(new[] { added, before, after }.All(d => ReferenceEquals(MotionEdits.Move(d, key, -5), d) && ReferenceEquals(MotionEdits.Fade(d, key, true, 3), d) &&
                  ReferenceEquals(MotionEdits.Fade(d, key, false, -3), d)),
            "a Close loop's bar and fades don't move");
        check(MotionEdits.Find(MotionEdits.Resize(before, key, true, -4), key) is { Start: 88, End: 100 } &&
              MotionEdits.Find(MotionEdits.Resize(before, key, true, 3), key) is { Start: 95, End: 100 } && ReferenceEquals(MotionEdits.Resize(before, key, false, 4), before) &&
              MotionEdits.Find(MotionEdits.Resize(after, key, false, 4), key) is { Start: 0, End: 12 } &&
              MotionEdits.Find(MotionEdits.Resize(after, key, false, -3), key) is { Start: 0, End: 5 } && ReferenceEquals(MotionEdits.Resize(after, key, true, -4), after),
            "dragging a Close loop's edge away from its anchor sets its length by the stored one, the other edge does nothing");
        check(MotionEdits.Resize(added, key, true, -4) is var wider && MotionEdits.Find(wider, key) is { Start: 84, End: 100 } &&
              MotionEdits.Shown(MotionEdits.Find(wider, key)!, 100) is { Start: 92, End: 100 } &&
              MotionEdits.Find(MotionEdits.Resize(added, key, true, 3), key) is { Start: 98, End: 100 } && ReferenceEquals(MotionEdits.Resize(added, key, false, 4), added),
            "a centered Close loop's left edge follows the pointer: its length changes twice as far, the right edge does nothing");

        // On the canvas the centred edge lands where it is shown, so it snaps to the playhead there.
        var dragging = new TimelineEditor(added) { Playhead = 92 };
        dragging.SetWidth(440);
        var geometry = new TimelineGeometry(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9);
        var edge = dragging.HitTest(geometry, new Vector2(geometry.Legend + dragging.View.X(96), geometry.Ruler + dragging.Layout.LayerRow(0) * geometry.Row + 10));
        dragging.Press(edge);
        dragging.Drag(edge.Frame - 3.8f);
        check(edge is { Part: TimelinePart.LayerLeft, Layer: var grabbed } && grabbed == key && dragging.SnapGuide == 92 &&
              MotionEdits.Find(dragging.Document, key) is { Start: 84, End: 100 } shownDrag && MotionEdits.Shown(shownDrag, 100).Start == dragging.SnapGuide,
            "dragging a centered Close loop's left edge lands it on the frame it is shown from, which snaps");
        dragging.Release();
        check(MotionEdits.Shown(MotionEdits.Find(added, key)!, 100) is { Start: 96, End: 100, FadeIn: 0, FadeOut: 0 } &&
              MotionEdits.Shown(MotionEdits.Find(before, key)!, 100) is { Start: 92, End: 100 } &&
              MotionEdits.Shown(MotionEdits.Find(after, key)!, 100) is { Start: 0, End: 8, FadeIn: 0, FadeOut: 0 } &&
              MotionEdits.Shown(MotionEdits.Find(added, key)!, 50) is { Start: 46, End: 50 } &&
              MotionEdits.SnapFrames(after, null).SequenceEqual([0, 8]) && MotionEdits.SnapFrames(added, null).SequenceEqual([96, 100]),
            "a Close loop shows and snaps over the frames it changes on one side");

        // Cuts: the length is kept and the layer follows its placement; a cut at the start doesn't take an after layer.
        check(CutEdits.RemoveRange(after, 0, 20, out _) is { Length: 80 } cutAfter && MotionEdits.Find(cutAfter, key) is { Start: 0, End: 8 } &&
              CutEdits.RemoveRange(added, 0, 20, out _) is { Length: 80 } cutCentered && MotionEdits.Find(cutCentered, key) is { Start: 72, End: 80 } &&
              CutEdits.RemoveRange(added, 5, 100, out _) is { Length: 5 } cutShort && MotionEdits.Find(cutShort, key) is { Start: 0, End: 5 } &&
              CutEdits.RemoveRange(after, 5, 100, out _) is { Length: 5 } cutShortAfter && MotionEdits.Find(cutShortAfter, key) is { Start: 0, End: 5 },
            "removing frames keeps a Close loop's length and anchors it by its placement");
        check(CutEdits.StretchPart(added, 0, 20, out _) is { Length: 120 } stretched && MotionEdits.Find(stretched, key) is { Start: 112, End: 120 } &&
              CutEdits.StretchPart(after, 0, 20, out _) is { Length: 120 } stretchedAfter && MotionEdits.Find(stretchedAfter, key) is { Start: 0, End: 8 } &&
              CutEdits.Ripple(added, 95, 10, out _) is { Length: 110 } inserted && MotionEdits.Find(inserted, key) is { Start: 102, End: 110 } &&
              CutEdits.Ripple(after, 95, 10, out _) is { Length: 110 } insertedAfter && MotionEdits.Find(insertedAfter, key) is { Start: 0, End: 8 },
            "stretching and inserting frames keep a Close loop's length");
        check(TimelineEdits.SetLength(added, 120, false) is { Length: 120 } longer && MotionEdits.Find(longer, key) is { Start: 92, End: 100 } &&
              TimelineEdits.SetLength(after, 120, false) is { Length: 120 } longerAfter && MotionEdits.Find(longerAfter, key) is { Start: 0, End: 8 },
            "a length change doesn't stretch a Close loop");

        var copied = MotionEdits.Find(added, key)!;
        var copiedAfter = MotionEdits.Find(after, key)!;
        check(MotionEdits.Paste(new TimelineDocument(50, 50, null, [], 1), [copied, copiedAfter], 100, out var pasted, out _) is var into &&
              MotionEdits.Find(into, pasted[0]) is { Start: 42, End: 50 } && MotionEdits.Find(into, pasted[1]) is { Start: 0, End: 8 } &&
              MotionEdits.Paste(new TimelineDocument(5, 5, null, [], 1), [copied, copiedAfter], 100, out var pastedShort, out _) is var intoShort &&
              MotionEdits.Find(intoShort, pastedShort[0]) is { Start: 0, End: 5 } && MotionEdits.Find(intoShort, pastedShort[1]) is { Start: 0, End: 5 },
            "a Close loop pasted anchors by its placement and keeps its length, down to the clip's");

        // The gizmo's frames never bake it: it lands after every layer.
        check(BonePosing.Earlier([CloseLayer(JoinPlacement.After, 8), Turn()], 1) is [] && BonePosing.Earlier([Turn(), CloseLayer(JoinPlacement.After, 8)], 1) is [var turn] && turn.Kind == MotionLayerKind.Offset,
            "the gizmo's frames never bake a Close loop");

        var editor = new TimelineEditor(doc);
        editor.AddFix(new MotionFix(MotionFixKind.CloseLoop));
        var editorKey = editor.SelectedLayer!;
        editor.AddFix(new MotionFix(MotionFixKind.SmoothJitter));
        check(editor.SelectedLayer != editorKey && editor.SetFixPlacement(editorKey, JoinPlacement.After) && MotionEdits.Find(editor.Document, editorKey) is { Start: 0, End: 8, Fix.Placement: JoinPlacement.After } &&
              editor.SelectedLayer == editorKey && editor.Undo() && MotionEdits.Find(editor.Document, editorKey) is { Start: 92, End: 100, Fix.Placement: JoinPlacement.Centered } &&
              !editor.SetFixPlacement(editorKey, JoinPlacement.Centered),
            "Placement is one undo step that selects the layer; the one it has is no change");
    }

    private static void Seam(Action<bool, string> check)
    {
        // The loop seam as it plays: Apply's popping loop, measured with its layers.
        var plain = LoopClip(61, 30);
        var turned = EditedSeam.Measure(plain, [Turn()], 30, CancellationToken.None);
        var closed = EditedSeam.Measure(plain, [Turn(), CloseLayer(JoinPlacement.Centered, 8)], 30, CancellationToken.None);
        check(turned.State != SeamState.Clean && closed.State == SeamState.Clean && LoopSeam.Analyze(plain, 0, 30).State == SeamState.Clean,
            $"the edited seam measures the layers: the offset makes it jump ({turned.State}), a Close loop closes it ({closed.State}), the clip stays as it was");

        var doc = new TimelineDocument(30, 30, null, [], 1) { Motion = [Turn()] };
        var withClose = doc with { Motion = [Turn(), CloseLayer(JoinPlacement.Centered, 8)] };
        check(EditedSeam.KeyOf("decode", doc) == EditedSeam.KeyOf("decode", doc with { FacePack = "emot/laugh" }) &&
              EditedSeam.KeyOf("decode", doc) != EditedSeam.KeyOf("other", doc) && EditedSeam.KeyOf("decode", doc) != EditedSeam.KeyOf("decode", doc with { Length = 31 }),
            "the edited seam's key: the decode, the cuts, the length and the layers");
        var starts = 0;
        var inline = new EditedSeam { Start = action => { starts++; action(); return Task.CompletedTask; } };
        var first = inline.Report("decode", plain, doc, gesture: false, out var failed);
        check(first is { State: not SeamState.Clean } && !failed && ReferenceEquals(inline.Report("decode", plain, doc, gesture: false, out _), first) && starts == 1,
            "the edited seam is measured once for its key and returned for it");
        check(inline.Report("decode", plain, withClose, gesture: true, out failed) == null && !failed && starts == 1 && inline.Last("decode") == first &&
              inline.Report("decode", plain, withClose, gesture: false, out _) is { State: SeamState.Clean } && starts == 2,
            "a document changed during a gesture starts no measure, the last report stands, and after the gesture it is measured");
        check(inline.Last("other") == null && inline.Report("other", plain, doc, gesture: true, out _) == null && inline.Last("other") == null,
            "the last report stands only for the decode it was measured for");

        var queued = new List<Action>();
        var held = new EditedSeam { Start = action => { queued.Add(action); return Task.CompletedTask; } };
        check(held.Report("decode", plain, doc, gesture: false, out failed) == null && !failed && held.Last("decode") == null && queued.Count == 1,
            "a measure still running has no report");
        var seen = held.Token;
        held.Report("decode", plain, withClose, gesture: false, out _);
        queued[0]();
        check(seen.IsCancellationRequested && !held.Token.IsCancellationRequested && queued.Count == 2 && held.Last("decode") == null &&
              held.Report("decode", plain, withClose, gesture: false, out failed) == null && !failed && queued.Count == 2,
            "a new key cancels the older measure, which ends without a report or an error");
        queued[1]();
        check(held.Report("decode", plain, withClose, gesture: false, out _) is { State: SeamState.Clean } && held.Report("decode", plain, doc, gesture: false, out _) == null,
            "the measure for the key publishes its report for that key alone");

        // A measure that throws (here layers that can't apply) is failed for its key: no report, and no new measure.
        var broken = doc with { Motion = [Turn(), CloseLayer(JoinPlacement.Centered, 8) with { Fix = new MotionFix(MotionFixKind.CloseLoop, Fade: 4) }] };
        var failing = new EditedSeam { Start = action => { starts++; action(); return Task.CompletedTask; } };
        starts = 0;
        check(failing.Report("decode", plain, broken, gesture: false, out failed) == null && failed && starts == 1 &&
              failing.Report("decode", plain, broken, gesture: false, out failed) == null && failed && starts == 1 && failing.Last("decode") == null,
            "a measure that fails reports its key as failed, once, rather than as measured forever");
        check(failing.Report("decode", plain, doc, gesture: false, out failed) is { State: not SeamState.Clean } && !failed && starts == 2,
            "after a failed measure a new key is measured");

        // A snap beside the seam: no pose gap, but a bone's speed changes there far more sharply than anywhere else.
        var snap = Applied(Snap());
        check(LoopSeam.Gap(snap, 200, 0).MeanAngle < .01f && LoopSeam.Analyze(snap, 0, 200).State == SeamState.Pops,
            "the seam check: a loop with no gap whose bone snaps either side of the seam reads as jumping");
        check(LoopSeam.Analyze(Applied(Snap(), Long(JoinPlacement.Centered, 8, 8)), 0, 200).State == SeamState.Clean,
            "the seam check: the same loop closed with a smooth seam of 8 reads clean");
        check(LoopSeam.Analyze(Applied(Sway(3, 2, 0)), 0, 200).State == SeamState.Clean && LoopSeam.Analyze(Applied(Sway(25, 3, 0)), 0, 200).State == SeamState.Clean,
            "the seam check: slow and fast loops that run through the seam cleanly stay clean");
        // A helper bone turned round for the seam frame and back on frame 1, shifting 3 cm while it is, still everywhere else;
        // the samples between keys halfway.
        var flipping = Sway(3, 2, 0);
        var (b2, lastSample) = (Index(B2), flipping.Samples - 1);
        foreach (var (sample, share) in new[] { (0, 1f), (1, .5f), (lastSample - 1, .5f), (lastSample, 1f) })
            flipping.Set(sample, b2, flipping.Get(sample, b2) with
            {
                Rotation = Q(Vector3.UnitZ, 180 * share), Position = flipping.Get(sample, b2).Position + new Vector3(.03f * share, 0, 0),
            });
        check(LoopSeam.Analyze(Applied(flipping), 0, 200).State == SeamState.Clean,
            "the seam check: a bone turned round for a frame at the seam is a flip, not a snap");
        // A bone still all loop but for a 2 cm shift on the seam frame, back on frame 1.
        var blip = Sway(3, 2, 0);
        foreach (var (sample, share) in new[] { (0, 1f), (1, .5f), (lastSample - 1, .5f), (lastSample, 1f) })
            blip.Set(sample, b2, blip.Get(sample, b2) with { Position = blip.Get(sample, b2).Position + new Vector3(.02f * share, 0, 0) });
        check(LoopSeam.Analyze(Applied(blip), 0, 200).State == SeamState.Clean,
            "the seam check: a bone still everywhere but a blip at the seam doesn't snap");
        // A tail swinging 0.8 degrees a frame through the seam that holds still for the frame into it: it snaps.
        var tail = Sway(40, 3, 0);
        float Swing(int f) => f == 199 ? 0 : 12.7f * MathF.Sin(2 * MathF.PI * 2 * f / 200);
        for (var i = 0; i <= lastSample; i++)
            tail.Set(i, b2, tail.Get(i, b2) with { Rotation = Q(Vector3.UnitX, i % 2 == 0 ? Swing(i / 2) : (Swing(i / 2) + Swing(i / 2 + 1)) / 2) });
        check(LoopSeam.Analyze(Applied(tail), 0, 200).State == SeamState.Pops,
            $"the seam check: a moving bone that holds still for the frame into the seam snaps ({LoopSeam.Analyze(Applied(tail), 0, 200).State})");

        // What Add > Close loop suggests.
        check(LoopSeam.CloseSeam(Applied(LoopClip(61, 30)), 0, 30, 8) == 0, "Add suggests no smooth seam for a loop that reads clean");
        var suggested = LoopSeam.CloseSeam(Applied(Snap()), 0, 200, 8);
        check(suggested is 2 or 4 or 6 or 8 && LoopSeam.Analyze(Applied(Snap(), Long(JoinPlacement.Centered, 8, suggested)), 0, 200).State == SeamState.Clean,
            $"Add suggests the fewest smooth seam frames that leave a snapping loop clean ({suggested})");
        var open = Applied(Sway(3, 2.25f, 2));
        var blend = LoopSeam.CloseFrames(open, 0, 200, 8);
        check(LoopSeam.CloseSeam(open, 0, 200, blend) > 0 && LoopSeam.CloseSeam(open, 0, 200, 1) <= 1,
            $"Add suggests a smooth seam for a loop whose speeds differ at the seam, never more than the blend ({LoopSeam.CloseSeam(open, 0, 200, blend)} over {blend})");
        check(LoopSeam.CloseSeam(open, 0, 200, 200) > 0,
            $"Add still suggests a smooth seam when the blend covers the whole clip ({LoopSeam.CloseSeam(open, 0, 200, 200)})");
        // A wide hidden-seam snap (no pose gap): SeamChoices up to 16 bring the sharpest seam change far below seam 8's.
        var wideSnap = Applied(Sway(2, 1, 0, f =>
        {
            var d = MathF.Min(f, 200 - f);
            return 15f * MathF.Exp(-d * d / 4f);
        }));
        var wideSuggested = LoopSeam.CloseSeam(wideSnap, 0, 200, 40);
        check(LoopSeam.Analyze(wideSnap, 0, 200).State == SeamState.Pops && wideSuggested is 12 or 16,
            $"Add suggests 12 or 16 smooth seam frames for a wider seam snap ({wideSuggested})");
        // A 40-degree gap over 12 frames: its own eased frames are no yardstick, the motion outside the blend is.
        var steep = Applied(Sway(30, 3, 40));
        check(LoopSeam.CloseSeam(steep, 0, 200, 12) > 0,
            $"Add measures a close's seam against the motion outside its blend ({LoopSeam.CloseSeam(steep, 0, 200, 12)})");
        // What Add measures is what a Close loop layer makes: on a lone twist on the seam too, and on a steady spin whose
        // samples all lie halfway.
        var seamTwist = Sway(3, 2, 0);
        seamTwist.Set(0, Index(B1), seamTwist.Get(0, Index(B1)) with { Rotation = Q(Vector3.UnitY, 6) });
        var steady = Clip([.. Enumerable.Range(0, 401).Select(i => new[] { T(Vector3.Zero), T(Vector3.UnitX, Q(Vector3.UnitY, 7.2f * i / 2)), T(Vector3.UnitY) })], 200);
        check(Degrees(Applied(seamTwist, Long(JoinPlacement.Centered, 8, 0)).Get(0, Index(B1)).Rotation, Q(Vector3.UnitY, 6)) > 3,
            "the seam twist case untwists: its first sample goes back toward its neighbours");
        var (slowShake, jiggle) = (Applied(Sway(5, 25, 2)), Applied(Sway(0, 0, 20, f => f % 2 == 0 ? 2 : -2)));
        foreach (var (source, trialBlend, trialSeam) in new[] { (steep, 12, 4), (Applied(Snap()), 8, 8), (Applied(Sway(3, 2.25f, 2)), 30, 6),
                     (Applied(seamTwist), 8, 4), (Applied(steady), 40, 32), (slowShake, 198, 8), (jiggle, 8, 8) })
        {
            var (trial, real) = (LoopSeam.CloseTrial(source, 0, 200, trialBlend, trialSeam), Applied(source, Long(JoinPlacement.Centered, trialBlend, trialSeam)));
            // Up to the quaternion's sign, which the layer's continuity pass picks.
            var apart = Enumerable.Range(0, source.Samples).Max(i => Enumerable.Range(0, source.Bones).Max(b =>
            {
                var (a, c) = (trial.Get(i, b), real.Get(i, b));
                var turn = MathF.Min((a.Rotation - c.Rotation).Length(), (a.Rotation + c.Rotation).Length());
                return MathF.Max(turn, Vector3.Distance(a.Position, c.Position));
            }));
            check(apart < 1e-5f, $"Add's trial close is the Close loop layer's, blend {trialBlend}, seam {trialSeam} ({apart:0.########} apart at most)");
        }
        // A trial keeps each bone's read of its own motion from one choice to the next: a choice tried after others closes
        // as one tried first, with frames left between the sides and with a blend nearly as long as the loop.
        foreach (var (source, trialBlend, seams) in new[] { (Applied(Snap()), 40, new[] { 2, 8, 4 }), (jiggle, 8, new[] { 8, 2, 4 }), (slowShake, 198, new[] { 16, 4, 8 }) })
        {
            var (fresh, after) = (LoopSeam.CloseTrial(source, 0, 200, trialBlend, seams[^1]), LoopSeam.CloseTrial(source, 0, 200, trialBlend, seams[^1], seams[..^1]));
            check(Bits(fresh, after), $"Add's trial close, blend {trialBlend}: seam {seams[^1]} after {string.Join(" and ", seams[..^1])} closes as it does first");
        }
    }

    private static void Views(Action<bool, string> check)
    {
        // The UI copy is fixed; the game's font draws an ellipsis as dashes, so none may carry one.
        string[] copy = [TimelineWindowViews.CloseLoopName, TimelineWindowViews.CloseLoopHint, TimelineWindowViews.CloseLoopNoLoop, TimelineWindowViews.CloseLoopPinNote];
        check(TimelineWindowViews.CloseLoopName == "Close loop" &&
              TimelineWindowViews.CloseLoopHint == "Blend the end of the loop into its start." &&
              TimelineWindowViews.CloseLoopNoLoop == "Only for a clip the game loops." &&
              TimelineWindowViews.CloseLoopPinNote == "Runs after every other layer, so it may move pinned bones near the seam.",
            "the Close loop copy is the agreed text");
        check(copy.All(text => !text.Contains("...") && !text.Contains('…')) && TimelineWindowViews.LayersJumpText == "Bone layers cause this jump.",
            "the Close loop copy has no ellipsis");
        check(TimelineWindowViews.LayerHint(CloseLayer(JoinPlacement.Centered, 8)) is var hint &&
              hint.Contains(TimelineWindowViews.CloseLoopHint) && hint.Contains(TimelineWindowViews.CloseLoopPinNote) &&
              !TimelineWindowViews.LayerHint(Turn()).Contains(TimelineWindowViews.CloseLoopPinNote),
            "a Close loop layer's hint says what it does and that it may move pinned bones; another layer's doesn't");
        check(TimelineWindowViews.SmoothSeamName == "Smooth seam" &&
              TimelineWindowViews.SmoothSeamTip == "How many frames to smooth at the seam. Ctrl+click to type." &&
              !TimelineWindowViews.SmoothSeamTip.Contains("...") && !TimelineWindowViews.SmoothSeamTip.Contains('…'),
            "the Smooth seam copy is the agreed text, without an ellipsis");
        check(MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Centered, 8, seam: 4), 30) == ((28, 30), (0, 2)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Before, 8, seam: 4), 30) == ((26, 30), (0, 0)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.After, 8, seam: 4), 30) == ((30, 30), (0, 4)) &&
              MotionFixes.SeamSpans(CloseLayer(JoinPlacement.Centered, 3, seam: 32), 30) == ((28, 30), (0, 1)),
            "the bar's cap covers the rebuilt frames of each side, never more than the blend's");
    }

    /// <summary>An offset ramping b1 from no turn on frame 10 to 20 degrees about X on frame 30, without fades.</summary>
    private static MotionLayer Turn() =>
        new("o1", MotionLayerKind.Offset, "Offset", 10, 30, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear, [],
        [
            new MotionKey(10, ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create(B1, T(Vector3.Zero))])),
            new MotionKey(30, ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create(B1, T(Vector3.Zero, Q(Vector3.UnitX, 20)))])),
        ]);

    /// <summary>The seam's jump from the clip's last frame into its first.</summary>
    private static JoinGap Gap(MotionClip clip) => LoopSeam.Gap(clip, LoopSeam.Frames(clip), 0);

    /// <summary>
    /// How far apart, in degrees a frame, <paramref name="bone"/>'s turning speed leaving the first sample and arriving at the
    /// last are: the speed jump at the seam as a vector, not just its size. Each speed is taken from the three sample pairs
    /// beside the seam (the 4-point one-sided first derivative, third order), so the motion's own curving there doesn't
    /// count, nor a rebuilt seam's cubic ending on it.
    /// </summary>
    private static float Kink(MotionClip clip, int bone)
    {
        Vector3 Spin(int from) => MotionCutter.Log(clip.Get(from + 1, bone).Rotation * Quaternion.Inverse(clip.Get(from, bone).Rotation)) /
                                  (clip.Frame(from + 1) - clip.Frame(from));
        var last = clip.Samples - 2;
        return ((11 * Spin(0) - 7 * Spin(1) + 2 * Spin(2)) / 6 - (11 * Spin(last) - 7 * Spin(last - 1) + 2 * Spin(last - 2)) / 6).Length() * 180 / MathF.PI;
    }

    /// <summary>Whether a frame lies on a span that changes any frames.</summary>
    private static bool Inside(float frame, (int Start, int End) span) =>
        span.End > span.Start && frame >= span.Start - MotionEvaluator.FrameTolerance && frame <= span.End + MotionEvaluator.FrameTolerance;

    /// <summary>Whether both of a close's spans run forward and lie on a clip <paramref name="frames"/> frames long.</summary>
    private static bool Within(((int Start, int End) End, (int Start, int End) Start) spans, int frames) =>
        spans.End.Start >= 0 && spans.End.Start <= spans.End.End && spans.End.End <= frames &&
        spans.Start.Start >= 0 && spans.Start.Start <= spans.Start.End && spans.Start.End <= frames;

    private static MotionClip Applied(MotionClip source, params MotionLayer[] layers)
    {
        var clip = source.Clone();
        MotionEvaluator.Apply(clip, layers.Select((layer, i) => layer with { Key = "m" + (i + 1) }).ToArray());
        return clip;
    }

    /// <summary>A copy of <paramref name="clip"/> the game plays once.</summary>
    private static MotionClip Once(MotionClip clip)
    {
        var once = new MotionClip(clip.Skeleton, clip.Duration, clip.Samples) { Loops = false };
        once.CopyFrom(clip);
        return once;
    }

    private static bool Bits(MotionClip a, MotionClip b) => a.Samples == b.Samples &&
        Enumerable.Range(0, a.Samples).All(i => Enumerable.Range(0, a.Bones).All(bone => a.Get(i, bone) == b.Get(i, bone)));

    private static int Index(string bone) => MotionEvaluator.Index(Rig())[bone];

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    // A root and two bones under it.
    internal static SkeletonDescription Rig() => new("close-rig", "close-rig-fingerprint",
        [new("n_root", -1, 0, T(Vector3.Zero)), new(B1, 0, 0, T(Vector3.UnitX)), new(B2, 0, 0, T(Vector3.UnitY))], [], [], []);

    /// <summary>
    /// A looping clip of <paramref name="samples"/> samples over <paramref name="frames"/> frames whose last sample equals
    /// its first: b1 turns 360 / <paramref name="frames"/> degrees a frame about Y, b2 sways along Y and back.
    /// </summary>
    internal static MotionClip LoopClip(int samples, float frames)
    {
        var poses = Enumerable.Range(0, samples).Select(i =>
        {
            var f = frames * i / (samples - 1);
            var turn = 360 / frames * f;
            return new[]
            {
                T(Vector3.Zero),
                T(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn * MathF.PI / 180)),
                T(new Vector3(0, 1 + .1f * MathF.Sin(2 * MathF.PI * f / frames), 0)),
            };
        }).ToArray();
        // The last sample is the first, exactly, as a looping clip has it.
        poses[^1] = poses[0];
        return Clip(poses, frames);
    }

    /// <summary>A looping clip of <paramref name="poses"/> over <paramref name="frames"/> frames.</summary>
    private static MotionClip Clip(BoneTransform[][] poses, float frames)
    {
        var made = MotionClip.FromPoses(Rig(), frames / TimelineDocument.Fps, poses);
        var clip = new MotionClip(Rig(), made.Duration, made.Samples) { Loops = true };
        clip.CopyFrom(made);
        return clip;
    }

    /// <summary>A Close loop layer of <paramref name="frames"/> frames ending on frame 30, rebuilding <paramref name="seam"/> frames at the seam.</summary>
    internal static MotionLayer CloseLayer(JoinPlacement place, int frames, float amount = 1, int seam = MotionFix.DefaultSeam) =>
        new("c1", MotionLayerKind.Fix, "Close loop", 30 - frames, 30, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position,
            MotionInterpolation.Smooth, Fix: new MotionFix(MotionFixKind.CloseLoop, Placement: place, Seam: seam));

    /// <summary>
    /// A 200-frame loop at 2 samples a frame (a halfway sample between whole-frame keys): b1 turns
    /// <paramref name="sway"/> x sin(2 pi <paramref name="cycles"/> f / 200) + <paramref name="drift"/> x f / 200 +
    /// <paramref name="extra"/>(f) degrees about Y; the root and b2 stay.
    /// </summary>
    private static MotionClip Sway(float sway, float cycles, float drift, Func<int, float>? extra = null)
    {
        Quaternion Key(int f) => Q(Vector3.UnitY, sway * MathF.Sin(2 * MathF.PI * cycles * f / 200) + drift * f / 200 + (extra?.Invoke(f) ?? 0));
        return Clip([.. Enumerable.Range(0, 401).Select(i => new[]
        {
            T(Vector3.Zero), T(Vector3.UnitX, i % 2 == 0 ? Key(i / 2) : MotionEvaluator.Slerp(Key(i / 2), Key(i / 2 + 1), .5f)), T(Vector3.UnitY),
        })], 200);
    }

    /// <summary><c>Sway(3, 2, 6)</c> with its first and last sample put halfway between them: no gap at the seam, a 2.78-degree step either side of it.</summary>
    private static MotionClip Snap()
    {
        var clip = Sway(3, 2, 6);
        var (b1, last) = (Index(B1), clip.Samples - 1);
        var half = MotionEvaluator.Slerp(clip.Get(0, b1).Rotation, clip.Get(last, b1).Rotation, .5f);
        clip.Set(0, b1, clip.Get(0, b1) with { Rotation = half });
        clip.Set(last, b1, clip.Get(last, b1) with { Rotation = half });
        return clip;
    }

    /// <summary>A Close loop on a 200-frame clip.</summary>
    private static MotionLayer Long(JoinPlacement place, int frames, int seam) => CloseLayer(place, frames, seam: seam) with { Start = 200 - frames, End = 200 };

    /// <summary>The farthest b1 gets from <paramref name="open"/>, in degrees, over every sample.</summary>
    private static float Off(MotionClip closed, MotionClip open)
    {
        var b1 = Index(B1);
        return Enumerable.Range(0, closed.Samples).Max(i => Degrees(closed.Get(i, b1).Rotation, open.Get(i, b1).Rotation));
    }

    /// <summary>b1's largest turn from one whole frame to the next within 3 frames of the seam, in degrees.</summary>
    private static float SeamStep(MotionClip clip)
    {
        var frames = LoopSeam.Frames(clip);
        int[] b1 = [Index(B1)];
        return Enumerable.Range(-3, 6).Select(f => (f + frames) % frames)
            .Max(at => Degrees(LoopSeam.Rotations(clip, at, b1)[0], LoopSeam.Rotations(clip, at + 1, b1)[0]));
    }

    /// <summary>b1's change of one-frame turn at whole frame <paramref name="f"/>, in degrees a frame.</summary>
    private static float SpeedJump(MotionClip clip, int f)
    {
        int[] b1 = [Index(B1)];
        float Step(int at) => Degrees(LoopSeam.Rotations(clip, at, b1)[0], LoopSeam.Rotations(clip, at + 1, b1)[0]);
        return MathF.Abs(Step(f) - Step(f - 1));
    }

    /// <summary><paramref name="bone"/>'s turn about Y from sample <paramref name="i"/> to the next, in radians: below zero when it turns back.</summary>
    internal static float Forward(MotionClip clip, int i, int bone)
    {
        var from = Quaternion.Normalize(clip.Get(i, bone).Rotation);
        return MotionCutter.Log(MotionEvaluator.Align(Quaternion.Normalize(clip.Get(i + 1, bone).Rotation), from) * Quaternion.Inverse(from)).Y;
    }

    /// <summary>Whether every rotation and position of <paramref name="clip"/> is finite.</summary>
    private static bool Finite(MotionClip clip) =>
        Enumerable.Range(0, clip.Samples).All(i => Enumerable.Range(0, clip.Bones).All(b => clip.Get(i, b) is var value &&
            float.IsFinite(value.Rotation.X) && float.IsFinite(value.Rotation.Y) && float.IsFinite(value.Rotation.Z) && float.IsFinite(value.Rotation.W) &&
            float.IsFinite(value.Position.X) && float.IsFinite(value.Position.Y) && float.IsFinite(value.Position.Z)));

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);
}
