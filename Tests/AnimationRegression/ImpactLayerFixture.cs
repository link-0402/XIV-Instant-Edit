using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>Impact layers: hits on the breasts or butt found on the clip, the jiggle they ring, their record, checks, journals, skin and edits.</summary>
internal static class ImpactLayerFixture
{
    private static readonly Guid Partner = new("8d2f4b19-6a3e-4c75-b0d1-52e9a7c3f604");
    private const string PartnerPath = "chara/human/c0101/animation/a0001/bt_common/emote/pose01_loop.pap";

    // The body: hips 1 m up, a spine bone, a breast bone to either side 30 cm up and 5 cm forward, a butt bone to either side
    // behind and below the hips, one butt physics bone, and both hands on the root, far off unless a clip moves them.
    private const int BreastL = 4, BreastR = 5, ButtL = 6, ButtR = 7, HandL = 9, HandR = 10;

    /// <summary>The left breast's skin at rest, 5 cm in front of its bone.</summary>
    private static readonly Vector3 Breast = new(.08f, 1.3f, .1f);

    /// <summary>The left butt's skin at rest, 5 cm behind its bone.</summary>
    private static readonly Vector3 Butt = new(.07f, .92f, -.13f);

    /// <summary>One patch per side of either area, 2 cm round, on the skin 5 cm off each bone.</summary>
    private static readonly ImpactBody Read = new(
    [
        new ImpactPatch(JiggleArea.Breasts, JiggleSide.Left, [new ImpactPart("j_mune_l", 1, new Vector3(0, 0, .05f))], .02f),
        new ImpactPatch(JiggleArea.Breasts, JiggleSide.Right, [new ImpactPart("j_mune_r", 1, new Vector3(0, 0, .05f))], .02f),
        new ImpactPatch(JiggleArea.Butt, JiggleSide.Left, [new ImpactPart("iv_shiri_l", 1, new Vector3(0, 0, -.05f))], .02f),
        new ImpactPatch(JiggleArea.Butt, JiggleSide.Right, [new ImpactPart("iv_shiri_r", 1, new Vector3(0, 0, -.05f))], .02f),
    ]);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Validation(check, reject);
        Hits(check);
        Ring(check);
        Jiggle(check);
        Loops(check);
        Partners(check);
        Sounds(check);
        RaceCopiesKeep(check);
        Edits(check);
        Journals(check);
        Skin(check);
        Picker(check);
        Measure(check);
    }

    private static void Validation(Action<bool, string> check, Action<Action, string> reject)
    {
        check((int)MotionLayerKind.Impact == 21, "impact: the kind is saved as 21");
        MotionEvaluator.Validate(Layer(Impact()));
        MotionEvaluator.Validate(Layer(Impact() with { Body = null }));
        MotionEvaluator.Validate(Layer(Partnered()));
        MotionEvaluator.Validate(Layer(Impact() with { Sound = new StrokeSound("sound/hit.scd", 1, Timing: 2) }));
        MotionEvaluator.Validate(Layer(Impact() with { Tilt = 0, Push = MotionImpacts.MaxPush, Wobble = MotionImpacts.MinWobble, Settle = MotionImpacts.MaxSettle }, amount: 4));
        MotionEvaluator.Validate(Layer(Impact() with { Body = new ImpactBody([]) }));

        void Refused(MotionLayer layer, string what) => reject(() => MotionEvaluator.Validate(layer), what);
        ImpactBody With(ImpactPatch patch) => new([patch]);
        var patch = Read.Patches[0];
        Refused(Layer(null), "impact: a layer without its record is refused");
        Refused(Layer(Impact() with { Areas = (ImpactAreas)4 }), "impact: an area that isn't one is refused");
        Refused(Layer(Impact() with { PartnerHits = (ImpactHitters)8 }), "impact: a hitter that isn't one is refused");
        Refused(Layer(Impact() with { PartnerClip = "" }), "impact: a partner clip without a path is refused");
        Refused(Layer(Impact() with { Partner = Partner }), "impact: a partner without a clip is refused");
        Refused(Layer(Partnered() with { PartnerBinding = -1 }), "impact: a partner binding below 0 is refused");
        Refused(Layer(Impact() with { Tilt = float.NaN }), "impact: a tilt that isn't a number is refused");
        Refused(Layer(Impact() with { Tilt = -1 }), "impact: a tilt below 0 is refused");
        Refused(Layer(Impact() with { Tilt = MotionImpacts.MaxTilt + 1 }), "impact: a tilt past the most is refused");
        Refused(Layer(Impact() with { Push = -.001f }), "impact: a push below 0 is refused");
        Refused(Layer(Impact() with { Push = MotionImpacts.MaxPush + .001f }), "impact: a push past the most is refused");
        Refused(Layer(Impact() with { Wobble = MotionImpacts.MinWobble - .1f }), "impact: a wobble below the least is refused");
        Refused(Layer(Impact() with { Wobble = MotionImpacts.MaxWobble + .5f }), "impact: a wobble past the most is refused");
        Refused(Layer(Impact() with { Settle = MotionImpacts.MinSettle - .05f }), "impact: a settle below the least is refused");
        Refused(Layer(Impact() with { Settle = MotionImpacts.MaxSettle + .1f }), "impact: a settle past the most is refused");
        Refused(Layer(Impact() with { Sound = new StrokeSound("") }), "impact: a hit sound without a path is refused");
        Refused(Layer(Impact() with { Sound = new StrokeSound("sound/hit.scd", -1) }), "impact: a hit sound entry below 0 is refused");
        Refused(Layer(Impact() with { Sound = new StrokeSound("sound/hit.scd", Timing: PenetrationStrokes.MaxTiming + 1) }), "impact: a hit sound timing past the most is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Side = JiggleSide.Middle }) }), "impact: a skin patch in the middle is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Area = JiggleArea.Thighs }) }), "impact: a skin patch on an area the layer doesn't jiggle is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Radius = -.01f }) }), "impact: a skin patch radius below 0 is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Radius = 1.5f }) }), "impact: a skin patch radius past 1 m is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Parts = [] }) }), "impact: a skin patch without parts is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Parts = [new ImpactPart("j_mune_l", 0, Vector3.Zero)] }) }), "impact: a skin part without weight is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Parts = [new ImpactPart("j_mune_l", 1, new Vector3(float.NaN))] }) }),
            "impact: a skin part that isn't a point is refused");
        Refused(Layer(Impact() with { Body = With(patch with { Parts = [new ImpactPart("", 1, Vector3.Zero)] }) }), "impact: a skin part without a bone is refused");
        Refused(Layer(Impact() with { Body = new ImpactBody([.. Enumerable.Repeat(patch, MotionImpacts.AreaList.Length * 2 * ImpactSkin.MaxPatches + 1)]) }),
            "impact: more skin patches than the areas' sides hold are refused");
        Refused(Layer(Impact()) with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_mune_l", T(Vector3.Zero)))] },
            "impact: a layer with keys is refused");
        Refused(Layer(Impact()) with { Pins = [new MotionPin("j_mune_l")] }, "impact: a layer with pins is refused");
        Refused(Layer(Impact()) with { Bones = ["j_mune_l"] }, "impact: a layer listing bones is refused");
        Refused(Layer(Impact(), amount: MotionEvaluator.MaxAmount + .5f), "impact: the amount stops at the most a layer takes");
        Refused(new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Impact: Impact()),
            "impact: an offset layer with an impact record is refused");

        // Active with its body, an area, a tilt or push and a hitter; a partner without a track doesn't count yet.
        var layer = Layer(Impact());
        check(MotionEvaluator.Active(layer) && !MotionEvaluator.BlendsAtMostFully(MotionLayerKind.Impact) && MotionEdits.MaxAmount(MotionLayerKind.Impact) == MotionEvaluator.MaxAmount,
            "impact: a layer hit by its own hands is active and its strength goes past 100%");
        check(!MotionEvaluator.Active(Layer(Impact() with { Body = null })) && !MotionEvaluator.Active(Layer(Impact() with { Areas = ImpactAreas.None })) &&
              !MotionEvaluator.Active(Layer(Impact() with { Tilt = 0, Push = 0 })) && MotionEvaluator.Active(Layer(Impact() with { Tilt = 0 })) &&
              MotionEvaluator.Active(Layer(Impact() with { Push = 0 })),
            "impact: a layer without its body, an area, or a tilt and a push does nothing");
        check(!MotionEvaluator.Active(Layer(Impact() with { OwnHands = false })) && !MotionEvaluator.Active(Layer(Partnered() with { OwnHands = false })) &&
              !MotionEvaluator.Active(layer with { Amount = 0 }) && !MotionEvaluator.Active(layer with { Enabled = false }) &&
              !MotionEvaluator.Active(layer with { Impact = null }),
            "impact: a layer nothing hits, at 0%, off or without its record does nothing");
        check(MotionImpacts.MayChange(layer) && MotionImpacts.MayChange(Layer(Partnered() with { OwnHands = false })) &&
              !MotionImpacts.MayChange(Layer(Partnered() with { OwnHands = false, PartnerHits = ImpactHitters.None })) &&
              !MotionImpacts.MayChange(Layer(Impact() with { Body = null })) && !MotionImpacts.MayChange(layer with { Amount = 0 }),
            "impact: a layer may change the motion with a body and something that hits it");

        // The bones it writes: each ticked area's keyed bones, never the muted butt physics bone.
        var body = Body();
        check(MotionImpacts.Moved(body, layer).SequenceEqual([BreastL, BreastR, ButtL, ButtR]) &&
              MotionImpacts.Moved(body, Layer(Impact() with { Areas = ImpactAreas.Breasts })).SequenceEqual([BreastL, BreastR]) &&
              MotionImpacts.Moved(body, Layer(Impact() with { Areas = ImpactAreas.Butt })).SequenceEqual([ButtL, ButtR]) &&
              MotionImpacts.Moved(body, layer with { Kind = MotionLayerKind.Offset }).IsEmpty,
            "impact: a layer writes only the keyed bones of its areas");
        check(MotionImpacts.Present(body) == ImpactAreas.All && MotionImpacts.Present(BreastsOnly()) == ImpactAreas.Breasts &&
              MotionImpacts.Present(Bare()) == ImpactAreas.None,
            "impact: a skeleton offers the areas it has bones of");
    }

    /// <summary>Where the detector finds hits, and where it doesn't.</summary>
    private static void Hits(Action<bool, string> check)
    {
        var fast = Clip(31, Toward(i => i <= 6 ? .2f - i / 30f : 0));
        var hits = HitsOf(fast, Layer(Impact()));
        check(hits.Length == 1 && hits[0] is { Sample: 6, Area: JiggleArea.Breasts, Side: JiggleSide.Left } hit && Math.Abs(hit.Strength - .5f) < 1e-3f &&
              Vector3.Distance(hit.Kick, -Vector3.UnitZ) < 1e-4f && Vector3.Distance(hit.Skin, Breast) < 1e-4f,
            "impact hits: a palm coming onto the skin at 1 m/s hits once where it touches, at half strength, going in");
        check(HitsOf(Clip(31, Toward(i => i <= 6 ? .6f - .1f * i : 0)), Layer(Impact())) is [{ Strength: 1 }],
            "impact hits: a hit at 3 m/s is at full strength");
        check(HitsOf(Clip(31, Toward(i => Math.Max(0, .06f - .005f * i))), Layer(Impact())).IsEmpty,
            "impact hits: a palm coming on slower than a hit only touches");
        check(HitsOf(Clip(31, Toward(_ => 0)), Layer(Impact())).IsEmpty && HitsOf(Clip(31, Toward(_ => .1f)), Layer(Impact())).IsEmpty,
            "impact hits: a palm resting on the skin, or held off it, never hits");
        var slaps = Clip(91, Toward(i => (i % 30) switch { 10 => .2f / 3, 11 => .1f / 3, >= 12 and < 20 => 0, _ => .1f }));
        check(HitsOf(slaps, Layer(Impact(), end: 90)).Select(h => h.Sample).SequenceEqual([12, 42, 72]),
            "impact hits: three slaps, each leaving the skin, hit three times");
        var bounce = Clip(31, Toward(i => i switch { 5 => .1f / 3, 6 => 0, 7 => .015f, 8 => 0, _ => i < 5 ? .1f : 0 }));
        check(HitsOf(bounce, Layer(Impact())) is [{ Sample: 6 }],
            "impact hits: a palm that lifts less than the release off the skin doesn't hit again");

        check(HitsOf(fast, Layer(Impact()) with { Start = 10, End = 20 }).IsEmpty, "impact hits: a hit before the layer starts doesn't count");
        check(HitsOf(fast, Layer(Impact() with { Areas = ImpactAreas.Butt })).IsEmpty && HitsOf(fast, Layer(Impact() with { OwnHands = false })).IsEmpty &&
              HitsOf(fast, Layer(Impact() with { Body = null })).IsEmpty &&
              HitsOf(fast, Layer(Impact() with { Body = new ImpactBody([.. Read.Patches.Skip(1)]) })).IsEmpty,
            "impact hits: none on an area it doesn't tick, without own hands, without a body, or without that side's skin");
        var behind = Clip(31, i => Butt - Vector3.UnitZ * ((i <= 6 ? .2f - i / 30f : 0) + .05f));
        check(HitsOf(behind, Layer(Impact())) is [{ Sample: 6, Area: JiggleArea.Butt, Side: JiggleSide.Left } back] && Vector3.Distance(back.Kick, Vector3.UnitZ) < 1e-4f,
            "impact hits: a palm slapping the butt from behind hits its side, going forward");

        // A partner's shapes: a ball or a capsule hits where its nearest point comes on; a shape that isn't there never does.
        var palms = Enumerable.Range(0, 31).Select(i => fast.Get(i, HandL).Position).ToArray();
        ImpactShape[][] Shapes(Func<Vector3, ImpactShape> shape) => [.. palms.Select(at => new[] { shape(at) })];
        var mine = Layer(Partnered() with { OwnHands = false });
        check(HitsOf(fast, mine, Shapes(at => new ImpactShape(at, at, MotionImpacts.PalmRadius))) is [{ Sample: 6 }] &&
              HitsOf(fast, mine, Shapes(at => new ImpactShape(at + new Vector3(0, .1f, 0), at - new Vector3(0, .1f, 0), MotionImpacts.PalmRadius))) is [{ Sample: 6 }],
            "impact hits: a partner's ball or capsule coming onto the skin hits");
        check(HitsOf(fast, mine, Shapes(_ => ImpactShape.None)).IsEmpty && !ImpactShape.None.Present,
            "impact hits: a partner's part that isn't there never hits");

        // Both palms at once: one hit each.
        var both = Clip(31, Toward(i => i <= 6 ? .6f - .1f * i : 0), Toward(i => i <= 6 ? .6f - .1f * i : 0));
        check(HitsOf(both, Layer(Impact())) is [{ Sample: 6, Side: JiggleSide.Left }, { Sample: 6, Side: JiggleSide.Left }],
            "impact hits: two palms landing together hit twice");
    }

    /// <summary>The ring-down a hit swings by.</summary>
    private static void Ring(Action<bool, string> check)
    {
        foreach (var (wobble, settle) in new[] { (MotionImpacts.DefaultWobble, MotionImpacts.DefaultSettle), (1f, 3f), (12f, .1f) })
        {
            var top = 0f;
            var topAt = 0f;
            for (var t = 1e-4f; t < .5f / wobble; t += 1e-4f)
                if (MotionImpacts.Ring(t, wobble, settle) is var ring && ring > top)
                    (top, topAt) = (ring, t);
            var late = Enumerable.Range(0, 2000).Max(k => Math.Abs(MotionImpacts.Ring(settle + k * settle / 500, wobble, settle)));
            check(Math.Abs(top - 1) < 1e-3f && topAt > 0 && late < .1f,
                $"impact ring: at {wobble}/s over {settle} s the first swing is the whole hit and it has died down by then");
        }
        check(MotionImpacts.Ring(0, 4, .6f) == 0 && MotionImpacts.Ring(-.1f, 4, .6f) == 0 && MotionImpacts.Ring(.01f, 4, .6f) > 0 &&
              MotionImpacts.Ring(.18f, 4, .6f) < 0,
            "impact ring: nothing before the hit, out with it first, then back");
    }

    /// <summary>What the hits do to the bones.</summary>
    private static void Jiggle(Action<bool, string> check)
    {
        var fast = Clip(31, Toward(i => i <= 6 ? .2f - i / 30f : 0));
        var layer = Layer(Impact());
        var baked = Applied(fast, [layer]);
        check(Enumerable.Range(0, fast.Samples).All(i => Enumerable.Range(0, fast.Bones).All(b =>
                  b == BreastL && i > 6 || fast.Get(i, b) == baked.Get(i, b))),
            "impact jiggle: only the hit side's bone changes, and only after the hit");
        // Where the ring crosses zero the bone is as it was.
        check(Enumerable.Range(7, 24).All(i => (fast.Get(i, BreastL) != baked.Get(i, BreastL) ||
                                                 Math.Abs(MotionImpacts.Ring((i - 6) / 30f, MotionImpacts.DefaultWobble, MotionImpacts.DefaultSettle)) < 1e-3f) &&
                                                baked.Get(i, BreastL).Scale == Vector3.One && Finite(baked.Get(i, BreastL))),
            "impact jiggle: the hit bone rings on after the hit, its scale untouched");

        // Two frames on, near the first swing: the breast tips down and goes in along the hit.
        var ring = .5f * MotionImpacts.Ring(2 / 30f, MotionImpacts.DefaultWobble, MotionImpacts.DefaultSettle);
        var swung = baked.Get(8, BreastL);
        var tip = Vector3.Transform(new Vector3(0, 0, .05f), swung.Rotation);
        check(Math.Abs(Degrees(swung.Rotation, Quaternion.Identity) - ring * MotionImpacts.DefaultTilt) < .05f && tip.Y < 0 && Math.Abs(tip.X) < 1e-5f,
            "impact jiggle: a slap from the front tips the breast down by the ring times the tilt");
        check(Math.Abs(swung.Position.Z - (.05f - ring * MotionImpacts.DefaultPush)) < 1e-5f && Math.Abs(swung.Position.X - .08f) < 1e-5f,
            "impact jiggle: a slap from the front pushes the breast in by the ring times the push");
        check(Degrees(baked.Get(30, BreastL).Rotation, Quaternion.Identity) < .5f, "impact jiggle: the jiggle has died down by the clip's end");

        var side = Applied(Clip(31, i => Breast + Vector3.UnitX * ((i <= 6 ? .2f - i / 30f : 0) + .05f)), [layer]).Get(8, BreastL);
        var sideTip = Vector3.Transform(new Vector3(0, 0, .05f), side.Rotation);
        check(sideTip.X < 0 && Math.Abs(sideTip.Y) < 1e-4f && side.Position.X < .08f,
            "impact jiggle: a slap from the side swings the breast along it, without bouncing it");

        var strong = Applied(fast, [layer with { Amount = 2 }]).Get(8, BreastL);
        check(Math.Abs(Degrees(strong.Rotation, Quaternion.Identity) - 2 * ring * MotionImpacts.DefaultTilt) < .05f,
            "impact jiggle: Strength scales the jiggle");
        var turnOnly = Applied(fast, [Layer(Impact() with { Push = 0 })]).Get(8, BreastL);
        var moveOnly = Applied(fast, [Layer(Impact() with { Tilt = 0 })]).Get(8, BreastL);
        check(turnOnly.Position == fast.Get(8, BreastL).Position && turnOnly.Rotation != Quaternion.Identity &&
              moveOnly.Rotation == fast.Get(8, BreastL).Rotation && moveOnly.Position != fast.Get(8, BreastL).Position,
            "impact jiggle: without a push it only tips, without a tilt it only moves");

        var both = Clip(31, Toward(i => i <= 6 ? .6f - .1f * i : 0), Toward(i => i <= 6 ? .6f - .1f * i : 0));
        check(Math.Abs(Degrees(Applied(both, [layer]).Get(8, BreastL).Rotation, Quaternion.Identity) - MotionImpacts.Pile * MotionImpacts.DefaultTilt) < .05f,
            "impact jiggle: hits piling on one bone stop at the most they add up to");

        check(SameRows(Applied(fast, [Layer(Impact() with { Tilt = 0, Push = 0 })]), fast) && SameRows(Applied(fast, [Layer(Impact() with { OwnHands = false })]), fast),
            "impact jiggle: a layer that doesn't move or isn't hit changes nothing");
        var pose = fast.Pose(10);
        var at = MotionEvaluator.ApplyAt(fast.Skeleton, pose, [layer], 10, end: 30);
        check(at.Zip(pose).All(pair => pair.First == pair.Second), "impact jiggle: one pose on its own takes no jiggle, as hits need the whole clip");
    }

    /// <summary>A hit near a loop's end rings into its start, and a palm still on the skin over the seam hits once.</summary>
    private static void Loops(Action<bool, string> check)
    {
        static float Gap(int i) => i switch { 27 => 0, 28 => .01f, 29 => .02f, 30 or 0 => .025f, 1 => 0, _ => .1f };
        var looping = Clip(31, Toward(Gap), loops: true);
        var open = Clip(31, Toward(Gap));
        var layer = Layer(Impact());
        check(HitsOf(looping, layer).Select(hit => hit.Sample).SequenceEqual([27]) && HitsOf(open, layer).Select(hit => hit.Sample).SequenceEqual([1, 27]),
            "impact loops: a palm still on the skin over the seam doesn't hit again after it");
        var baked = Applied(looping, [layer]);
        var openBaked = Applied(open, [layer]);
        check(baked.Get(0, BreastL) != looping.Get(0, BreastL) && openBaked.Get(0, BreastL) == open.Get(0, BreastL),
            "impact loops: a hit near a loop's end rings on from its start");
        check(Degrees(baked.Get(0, BreastL).Rotation, baked.Get(30, BreastL).Rotation) < .2f &&
              Vector3.Distance(baked.Get(0, BreastL).Position, baked.Get(30, BreastL).Position) < 1e-3f,
            "impact loops: the seam's two ends stay together");

        // A ring longer than the loop: every round's ring carries on, so the seam still holds.
        static float Short(int i) => i switch { 9 => .1f / 3, 10 => 0, _ => .1f };
        var shortLoop = Clip(16, Toward(Short), loops: true);
        var slow = Layer(Impact() with { Settle = 3 }, end: 15);
        var rung = Applied(shortLoop, [slow]);
        check(HitsOf(shortLoop, slow) is [{ Sample: 10 }] && Degrees(rung.Get(0, BreastL).Rotation, rung.Get(15, BreastL).Rotation) < .2f &&
              Vector3.Distance(rung.Get(0, BreastL).Position, rung.Get(15, BreastL).Position) < 1e-3f,
            "impact loops: a ring longer than the loop carries on over every round, so the seam holds");
    }

    /// <summary>A partner's hitters: the track's slots, the shapes read back, the evaluator, saves, the planner and the texts.</summary>
    private static void Partners(Action<bool, string> check)
    {
        var fast = Toward(i => i <= 6 ? .2f - i / 30f : 0);
        var played = PartnerClip(31, fast);
        var track = MotionImpacts.HitterTrack(played, [], 1.25f, default);
        (MotionTransform From, MotionTransform To) Slot(int slot) => (track.Before[2 * slot], track.Before[2 * slot + 1]);
        bool Absent(int slot) => Slot(slot).From.Scale == Vector3.Zero && Slot(slot).To.Scale == Vector3.Zero;
        check(track.Width == 2 * MotionImpacts.HitterSlots.Length && track.Samples == 31 && !track.Carries &&
              Vector3.Distance(Slot(0).From.Position, fast(0) * 1.25f) < 1e-5f && Slot(0).From.Scale.X == MotionImpacts.PalmRadius * 1.25f && Absent(1) &&
              Vector3.Distance(Slot(2).From.Position, new Vector3(0, 1.25f, 0)) < 1e-5f && Slot(2).From.Scale.X == MotionImpacts.HipsRadius * 1.25f &&
              Vector3.Distance(Slot(3).To.Position, new Vector3(.1f, .5f, 0) * 1.25f) < 1e-5f && Absent(4) &&
              Vector3.Distance(Slot(6).To.Position, new Vector3(0, .9f, .2f) * 1.25f) < 1e-5f && Absent(7) && Absent(10) && !Absent(11) && Absent(12),
            "impact partner: the hitter track holds each part the partner has at its size, and nothing for a part it lacks");
        var edited = MotionImpacts.HitterTrack(played, [Offset("m5", "j_kosi", new Vector3(0, 0, .1f))], 1, default);
        check(edited.Carries && Vector3.Distance(edited.After[4].Position - edited.Before[4].Position, new Vector3(0, 0, .1f)) < 1e-5f,
            "impact partner: the hitter track carries the partner's own edits");

        var held = Clip(31, Toward(_ => .1f));
        var hands = MotionImpacts.PartnerShapes(held, track, ImpactHitters.Hands)!;
        var genitals = MotionImpacts.PartnerShapes(held, track, ImpactHitters.Genitals)!;
        check(hands[0].Length == MotionImpacts.HitterSlots.Length && hands[0][0] is { Present: true } palm &&
              Math.Abs(palm.Radius - MotionImpacts.PalmRadius * 1.25f) < 1e-6f && !hands[0][1].Present && !hands[0][2].Present && !hands[0][5].Present &&
              genitals[0][5].Present && genitals[0][6].Present && !genitals[0][7].Present && genitals[0][11].Present && !genitals[0][0].Present,
            "impact partner: the shapes keep only the ticked parts the partner has");
        check(MotionImpacts.PartnerShapes(held, null, ImpactHitters.All) == null && MotionImpacts.PartnerShapes(held, track, ImpactHitters.None) == null &&
              MotionImpacts.PartnerShapes(held, new LinkTrack(track.Before, track.After, track.Duration), ImpactHitters.All) == null,
            "impact partner: no shapes without a track, a part, or from another kind of track");
        var bareShapes = MotionImpacts.PartnerShapes(held, MotionImpacts.HitterTrack(Still(Bare(), 31), [], 1, default), ImpactHitters.All);
        check(bareShapes is { Length: 31 } && Enumerable.Range(0, MotionImpacts.HitterSlots.Length).All(slot => bareShapes[0][slot].Present == (slot == 2)),
            "impact partner: a partner without hands, thighs or genitals still gives a track, with only its hips");

        // The partner's palm slaps the left breast as the own palm does in the hits above.
        var hit = Layer(Partnered() with { OwnHands = false });
        var exact = MotionImpacts.HitterTrack(played, [], 1, default);
        var links = Tracks("m1", exact);
        check(!MotionEvaluator.Active(hit, null) && MotionEvaluator.Active(hit, links) && MotionEvaluator.Active(Layer(Partnered()), null),
            "impact partner: a layer hit only by its partner is on with the partner's track; one also hit by its own hands is on without it");
        check(Applied(held, [hit], links).Get(10, BreastL) != held.Get(10, BreastL) &&
              SameRows(Applied(held, [hit with { Impact = hit.Impact! with { PartnerHits = ImpactHitters.Hips } }], links), held),
            "impact partner: the partner's palm slapping the breast jiggles it; with only the partner's hips ticked it doesn't");

        var both = Layer(Partnered());
        var elsewhere = Tracks("m9", exact);
        check(MotionLinks.Tracked(both) && !MotionLinks.Tracked(Layer(Impact())) && !MotionLinks.Tracked(Layer(Partnered() with { PartnerHits = ImpactHitters.None })) &&
              MotionLinks.TrackKeys(both).SequenceEqual(["m1"]) && MotionLinks.Prints([both], elsewhere).Count == 0 &&
              !MotionLinks.Unsaved([both], elsewhere, MotionLinks.NoPrints),
            "impact partner: an impact a partner hits follows a track; on by its own hands without it, it has nothing to save");
        var prints = MotionLinks.Prints([hit], links);
        check(prints.Count == 1 && prints["m1"] == exact.Print && MotionLinks.Unsaved([hit], links, MotionLinks.NoPrints) && !MotionLinks.Unsaved([hit], links, prints),
            "impact partner: a save remembers the partner's track, and a track it didn't save makes the clip unsaved");

        // The planner: this actor at size 1.25, the partner at 1.
        var you = WorkspaceKey.Self;
        var mine = new TimelineDocument(30, 30, null, [], 1) { Motion = [hit] };
        var theirs = new TimelineDocument(30, 30, null, [], 1);
        var meView = new LinkView(you, "You", "chara/human/c1801/animation/a0001/bt_common/emote/pose01_loop.pap", 0, held, mine, false, 1.25f);
        var theirView = new LinkView(new WorkspaceKey(Partner), "Partner One", PartnerPath, 1, played, theirs, false, 1);
        var (state, inputs) = PartnerLinks.Plan(you, hit, meView, theirView, true, true);
        check(state == LinkState.On && inputs is { Follow: LinkFollow.Impact, Self: null } && inputs.Ratio == 1 / 1.25f && inputs.Link == MotionImpacts.AsLink(hit) &&
              ReferenceEquals(inputs.PartnerDocument, theirs) && ReferenceEquals(inputs.Played, played),
            "impact planner: an impact a partner hits plans as a track of the partner's parts, sized as a look");
        check(PartnerLinks.Plan(you, hit, meView, theirView with { Binding = 2 }, true, true).State == LinkState.OtherClip &&
              PartnerLinks.Plan(you, hit, meView, null, true, true).State == LinkState.NotOpen &&
              PartnerLinks.Plan(you, Layer(Impact()), meView, theirView, true, true) is (LinkState.NotOpen, null),
            "impact planner: another clip or none open stops the partner's hits; an impact without a partner plans nothing");

        static string? Names(Guid? id) => id == Partner ? "Partner One" : null;
        var states = ImmutableDictionary<string, LinkState>.Empty.WithComparers(StringComparer.Ordinal).Add("m1", LinkState.NotOpen);
        check(TimelineWindowViews.ImpactPartnerText(LinkState.NotOpen, hit, Names, "You") is { } why && why.Contains("Partner One") &&
              why == TimelineWindowViews.LinkStateText(LinkState.NotOpen, MotionImpacts.AsLink(hit), Names, "You") &&
              TimelineWindowViews.ImpactPartnerText(LinkState.On, hit, Names, "You") == null && TimelineWindowViews.ImpactPartnerText(null, hit, Names, "You") == null &&
              TimelineWindowViews.ImpactPartnerText(LinkState.NotOpen, Layer(Impact()), Names, "You") == null,
            "impact panel: while the partner's hits don't count, the state line says why");
        check(TimelineWindowViews.LinkOffWarning(mine, states, Names) == TimelineWindowViews.ImpactOffNamed("Partner One") &&
              TimelineWindowViews.LinkOffWarning(mine, states, _ => null) == TimelineWindowViews.ImpactOffWarning &&
              TimelineWindowViews.LinkOffWarning(mine, states.SetItem("m1", LinkState.On), Names) == null &&
              TimelineWindowViews.LinkOffWarning(mine with { Motion = [hit with { Enabled = false }] }, states, Names) == null &&
              TimelineWindowViews.LinkBakeNames(mine, Names, []).SequenceEqual(["Partner One"]),
            "impact panel: a save without the partner's hits says so, and baking the layers in ends them");
        check(ImpactPicker.Retarget(Partnered(), null) is { Partner: null, PartnerClip: null, PartnerBinding: 0 } &&
              ImpactPicker.Retarget(Impact(), theirView) is { Partner: { } to, PartnerClip: PartnerPath, PartnerBinding: 1 } && to == Partner &&
              ImpactPicker.Repoints(Impact(), theirView) && !ImpactPicker.Repoints(Partnered(), theirView) && ImpactPicker.Repoints(Partnered(), theirView with { Binding = 2 }),
            "impact panel: picking a partner points the layer at its open clip; None drops it");
        const string otherClip = "chara/human/c0101/animation/a0001/bt_common/emote/pose02_loop.pap";
        check(ImpactPicker.Picked(Partnered(), theirView with { GamePath = otherClip }) is { PartnerClip: otherClip, Partner: { } again } && again == Partner &&
              ImpactPicker.Picked(Partnered(), theirView) == null && ImpactPicker.Picked(Partnered(), null) is { Partner: null, PartnerClip: null } &&
              ImpactPicker.Picked(Impact(), null) == null && ImpactPicker.Picked(Impact(), theirView) is { PartnerClip: PartnerPath },
            "impact panel: picking the partner it names again points it at that partner's new clip; a pick that changes nothing commits nothing");
    }

    /// <summary>The hits found on the stroke-hit worker: the ticks on the bar, and the sound each hit plays.</summary>
    private static void Sounds(Action<bool, string> check)
    {
        const string slap = "sound/test/slap.scd";
        var sounded = Layer(Impact() with { Sound = new StrokeSound(slap) });
        var doc = new TimelineDocument(30, 30, null, [], 1) { Motion = [sounded] };
        check(StrokeHits.SoundOf(sounded)?.Path == slap && StrokeHits.SoundOf(Layer(Impact())) == null && StrokeHits.SoundOf(sounded with { Enabled = false }) == null &&
              StrokeHits.Takes(sounded) && StrokeHits.Takes(Layer(Impact())) && !StrokeHits.Takes(Offset("m2", "j_kosi", Vector3.Zero)),
            "impact sounds: an impact layer's sound plays while it is on");
        var placed = StrokeHits.Place(doc, "m1", [6, 18]);
        var hit = StrokeHits.Of(placed, "m1").First();
        check(StrokeHits.Of(placed, "m1").Select(ev => ev.Start).SequenceEqual([6, 18]) && hit.Path == slap && StrokeHits.LayerOf(placed, hit)?.Key == "m1",
            "impact sounds: its hits go on the sound lane, one at each hit, and name their layer");
        var released = StrokeHits.Settle(placed, StrokeHits.Release(placed, [hit.Key]));
        check(released.Motion[0].Impact is { Sound: null } && !StrokeHits.Of(released, "m1").Any() &&
              StrokeHits.WithSound(released, "m1", new StrokeSound(slap)).Motion[0].Impact!.Sound?.Path == slap,
            "impact sounds: deleting a hit takes the sound off, with every hit; a sound picked puts it back");
        const string saved = "sound/instant_edit/slap_0a1b2c3d.scd";
        var read = placed with { Events = [.. placed.Events.Select(ev => ev with { HitsOf = null, Path = saved })] };
        var relinked = StrokeHits.Relink(read, ImmutableDictionary<string, ImmutableArray<int>>.Empty.Add("m1", [6, 18]));
        check(StrokeHits.Of(relinked, "m1").Count() == 2 && relinked.Motion[0].Impact!.Sound?.Path == saved,
            "impact sounds: Edit again links the saved hits to their layer, with the file the save wrote");

        // The worker: one fast slap of the own palm at sample 6.
        var played = Clip(31, Toward(i => i <= 6 ? .2f - i / 30f : 0));
        (StrokeHitState State, int Count, ImmutableArray<int> Ticks, TimelineDocument Doc) Found(MotionLayer layer)
        {
            using var builds = new StrokeHitBuilds((_, _) => { });
            var editor = new TimelineEditor(new TimelineDocument(30, 30, null, [], 1) { Motion = [layer] });
            for (var n = 0; n < 400 && builds.State(layer.Key) != StrokeHitState.Placed; n++)
            {
                builds.Update(editor, played, MotionLinkSet.Empty, PartnerLinks.NoStates, true);
                if (builds.State(layer.Key) != StrokeHitState.Placed)
                    Thread.Sleep(5);
            }
            return (builds.State(layer.Key), builds.Count(layer.Key), builds.Ticks(layer.Key), editor.Document);
        }
        var quiet = Found(Layer(Impact()));
        check(quiet is { State: StrokeHitState.Placed, Count: 1 } && quiet.Ticks is [6] && quiet.Doc.Events.IsDefaultOrEmpty,
            "impact sounds: the worker finds the hit for the bar's tick; without a sound nothing plays");
        var loud = Found(Layer(Impact() with { Sound = new StrokeSound(slap, Timing: 2) }));
        check(loud is { State: StrokeHitState.Placed, Count: 1 } && loud.Ticks is [6] && StrokeHits.Of(loud.Doc, "m1").Select(ev => ev.Start).SequenceEqual([8]),
            "impact sounds: with a sound one plays at each hit, as late as its timing, the tick staying on the hit");
        check(Found(Layer(Impact() with { Body = null })).State == StrokeHitState.Waiting,
            "impact sounds: a layer that can't change the motion isn't searched");
        var still = Impact() with { Tilt = 0, Push = 0 };
        var soundOnly = Found(Layer(still with { Sound = new StrokeSound(slap) }));
        check(soundOnly is { State: StrokeHitState.Placed, Count: 1 } && soundOnly.Ticks is [6] && StrokeHits.Of(soundOnly.Doc, "m1").Select(ev => ev.Start).SequenceEqual([6]) &&
              Found(Layer(still)).State == StrokeHitState.Waiting && MotionImpacts.Searches(Layer(still with { Sound = new StrokeSound(slap) })) &&
              !MotionImpacts.Searches(Layer(still)) && !MotionImpacts.MayChange(Layer(still with { Sound = new StrokeSound(slap) })),
            "impact sounds: without a tilt or a push a layer with a sound still plays it at each hit, moving nothing");

        check(TimelineWindowViews.ImpactHitsText(StrokeHitState.Placed, 3, false, 0) != TimelineWindowViews.ImpactHitsText(StrokeHitState.Placed, 3, true, 3) &&
              TimelineWindowViews.ImpactHitsText(StrokeHitState.Placed, 0, true, 0) is { Length: > 0 } none &&
              none != TimelineWindowViews.ImpactHitsText(StrokeHitState.Placed, 1, true, 1) &&
              TimelineWindowViews.ImpactHitsText(StrokeHitState.Waiting, 0, true, 0) == null &&
              TimelineWindowViews.ImpactHitsText(StrokeHitState.Waiting, 0, true, 2) != null,
            "impact panel: the hits line says how many hits it found and whether each plays a sound");
    }

    /// <summary>An All races save: a copy picks a standard that holds the jiggled bones and keeps the edited file's jiggle.</summary>
    private static void RaceCopiesKeep(Action<bool, string> check)
    {
        var layer = Layer(Impact());
        check(RaceCopies.MovedBones([], [layer], []).SequenceEqual(["iv_shiri_l", "iv_shiri_r", "j_mune_l", "j_mune_r"]) &&
              RaceCopies.MovedBones([], [Layer(Impact() with { Areas = ImpactAreas.Breasts })], []).SequenceEqual(["j_mune_l", "j_mune_r"]) &&
              RaceCopies.MovedBones([], [layer with { Enabled = false }], []).IsEmpty,
            "impact race copies: a copy's standard holds the bones the layer jiggles");
        var body = Body();
        check(RaceCopies.KeptBones([layer], body).SequenceEqual(MotionImpacts.Moved(body, layer).Select(bone => body.Bones[bone].Name).Order(StringComparer.Ordinal)) &&
              !RaceCopies.KeptBones([layer], body).IsEmpty && RaceCopies.KeptBones([Layer(Impact() with { Body = null })], body).IsEmpty &&
              RaceCopies.KeptBones([layer with { Enabled = false }], body).IsEmpty && RaceCopies.KeptBones([layer], Bare()).IsEmpty,
            "impact race copies: a copy keeps the edited file's jiggle on the bones the layer writes");
        check(RaceCopies.UnkeptNote(["c0801"], [layer]) is { } note && note.Contains("impact") && !note.Contains("penetration") &&
              RaceCopies.UnkeptNote(["c0801"]).Contains("penetration") && RaceCopies.UnkeptNote([], [layer]) == "",
            "impact race copies: a copy that couldn't keep the jiggle says so");
    }

    private static void Edits(Action<bool, string> check)
    {
        var empty = new TimelineDocument(30, 30, null, [], 1);
        var doc = MotionEdits.AddImpact(empty, Impact(), "Impact 1", out var key);
        check(MotionEdits.Find(doc, key) is { Kind: MotionLayerKind.Impact, Start: 0, End: 30, FadeIn: 0, FadeOut: 0, Amount: 1, Components: PoseComponents.None,
                  Interpolation: MotionInterpolation.Smooth, Name: "Impact 1" } added && MotionImpacts.Same(added.Impact, Impact()),
            "impact edits: the layer covers the whole clip at full strength, keyless");
        check(ReferenceEquals(MotionEdits.Add(empty, MotionLayerKind.Impact, 0, 30, out _, out var refused), empty) && refused != null,
            "impact edits: the plain add refuses an impact layer, which its picker adds");

        var junk = new MotionImpact((ImpactAreas)255, true, Partner, null, -3, (ImpactHitters)255, 90, -1, float.NaN, 10, new StrokeSound(""));
        var fitted = MotionEdits.Find(MotionEdits.AddImpact(empty, junk, "x", out var junkKey), junkKey)!;
        check(fitted.Impact is { Areas: ImpactAreas.All, PartnerHits: ImpactHitters.All, Partner: null, PartnerClip: null, PartnerBinding: 0, Sound: null } fit &&
              fit.Tilt == MotionImpacts.MaxTilt && fit.Push == 0 && fit.Wobble == MotionImpacts.DefaultWobble && fit.Settle == MotionImpacts.MaxSettle && Valid(fitted),
            "impact edits: an add keeps the record within range, so the layer stays valid");
        var partnered = MotionEdits.Find(MotionEdits.AddImpact(empty, Partnered() with { PartnerBinding = -2, Sound = new StrokeSound("sound/hit.scd", -3, Timing: 99999) },
            "x", out var partnerKey), partnerKey)!.Impact!;
        check(partnered is { Partner: var named, PartnerClip: PartnerPath, PartnerBinding: 0, Sound: { Entry: 0 } sound } && named == Partner && sound.Timing == PenetrationStrokes.MaxTiming,
            "impact edits: a partner stays, its binding and the sound's entry and timing within range");

        check(ReferenceEquals(MotionEdits.SetImpact(doc, key, Impact()), doc) &&
              MotionEdits.Find(MotionEdits.SetImpact(doc, key, Impact() with { Tilt = 20 }), key)!.Impact!.Tilt == 20,
            "impact edits: setting the same record changes nothing, another one replaces it");
        var offset = MotionEdits.Add(doc, MotionLayerKind.Offset, 0, 30, out var offsetKey, out _);
        check(ReferenceEquals(MotionEdits.SetImpact(offset, offsetKey, Impact()), offset), "impact edits: another kind of layer takes no impact record");

        var copied = new ImpactBody([.. Read.Patches.Select(patch => patch with { Parts = [.. patch.Parts.Select(part => part with { })] })]);
        var moved = new ImpactBody([.. Read.Patches.Select((patch, i) => i == 0 ? patch with { Parts = [patch.Parts[0] with { Weight = .9f }] } : patch)]);
        var layer = MotionEdits.Find(doc, key)!;
        check(MotionImpacts.Same(Impact(), Impact() with { Body = copied }) && MotionEdits.Same(layer, layer with { Impact = layer.Impact! with { Body = copied } }) &&
              !MotionImpacts.Same(Impact(), Impact() with { Body = moved }) && !MotionImpacts.Same(Impact(), Impact() with { Body = null }) &&
              !MotionImpacts.Same(Impact(), Impact() with { Wobble = 5 }) && MotionImpacts.Same(null, null) && !MotionImpacts.Same(Impact(), null),
            "impact edits: records are alike when their settings and skin are");

        check(ImpactPicker.Name([]) == "Impact 1" && ImpactPicker.Name(offset.Motion) == "Impact 2",
            "impact edits: a new layer is named after the clip's impact layers");

        // Copy and paste: the skin and the sound are the actor's own, so another actor's clip gets neither, either way round.
        var sounded = Layer(Impact() with { Sound = new StrokeSound("sound/hit.scd") });
        var yours = new TimelineEditor(empty with { Motion = [sounded] });
        var yourOther = new TimelineEditor(empty);
        var partnerEditor = new TimelineEditor(empty) { Workspace = new WorkspaceKey(Partner) };
        var yourLast = new TimelineEditor(empty);
        check(yours.CopyLayers("m1") && yourOther.PasteLayers() && partnerEditor.PasteLayers() &&
              yourOther.Document.Motion[0].Impact is { Body: not null, Sound: not null } && partnerEditor.Document.Motion[0].Impact is { Body: null, Sound: null } &&
              partnerEditor.CopyLayers() && yourLast.PasteLayers() && yourLast.Document.Motion[0].Impact is { Body: null, Sound: null } &&
              MotionEdits.Find(offset, offsetKey) is { } plain && ReferenceEquals(MotionEdits.ForOtherActor(plain), plain),
            "impact edits: a pasted impact keeps its skin and sound on its own actor's clips and comes without them on another's");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-impact-layer-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource(PartnerPath, "pose01_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var own = Layer(Impact() with { Tilt = 20, Sound = new StrokeSound("sound/hit.scd", 2, Timing: 3) }) with { FadeIn = 3 };
            var partnered = Layer(Partnered() with { Areas = ImpactAreas.Butt, OwnHands = false, PartnerHits = ImpactHitters.Hips | ImpactHitters.Genitals, Body = null }, key: "m2");
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [own, partnered]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 2 && MotionEdits.Same(loaded[0], own) && MotionEdits.Same(loaded[1], partnered) &&
                  MotionImpacts.SameBody(loaded[0].Impact!.Body, Read) && loaded[1].Impact!.Body == null && loaded[1].Impact!.Partner == Partner,
                "impact: a journal keeps both layers, their records and the skin");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var saved = File.ReadAllText(path);
            JsonNode Layers(JsonObject json) => json["Request"]!["Timeline"]!["Motion"]!;
            MotionLayer LoadEdited(Action<JsonObject> edit)
            {
                var json = JsonNode.Parse(saved)!.AsObject();
                edit(json);
                File.WriteAllText(path, json.ToJsonString());
                return new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0];
            }

            var stored = Layers(JsonNode.Parse(saved)!.AsObject());
            check(stored[0]!["Kind"]!.GetValue<int>() == 21 && stored[1]!["Kind"]!.GetValue<int>() == 21, "impact: a journal stores the kind as 21");
            check(stored[0]!["Impact"]!["Areas"]!.GetValue<int>() == 3 && stored[1]!["Impact"]!["Areas"]!.GetValue<int>() == 2 &&
                  stored[1]!["Impact"]!["PartnerHits"]!.GetValue<int>() == 6 && stored[0]!["Impact"]!["Body"]!["Patches"]![2]!["Area"]!.GetValue<int>() == 1,
                "impact: a journal stores the areas, hitters and patch areas as numbers");

            var removed = false;
            var unrecorded = LoadEdited(json => removed = Layers(json)[0]!.AsObject().Remove("Impact"));
            check(removed && unrecorded.Kind == MotionLayerKind.Impact && unrecorded.Impact == null && !Valid(unrecorded),
                "impact: a layer without its record loads with none and is refused");

            var stripped = 0;
            var older = LoadEdited(json =>
            {
                var fields = Layers(json)[0]!["Impact"]!.AsObject();
                foreach (var field in new[] { "OwnHands", "PartnerHits", "Tilt", "Push", "Wobble", "Settle", "Sound", "Body" })
                    stripped += fields.Remove(field) ? 1 : 0;
            });
            check(stripped == 8 && older.Impact is { OwnHands: true, PartnerHits: ImpactHitters.All, Sound: null, Body: null } kept &&
                  kept.Tilt == MotionImpacts.DefaultTilt && kept.Push == MotionImpacts.DefaultPush && kept.Wobble == MotionImpacts.DefaultWobble &&
                  kept.Settle == MotionImpacts.DefaultSettle && Valid(older),
                "impact: a record missing its settings loads with the defaults, unread");
        }
        finally { Directory.Delete(temp, true); }
    }

    /// <summary>The skin patches read from a drawn body.</summary>
    private static void Skin(Action<bool, string> check)
    {
        // A 4 cm square of breast skin, 81 vertices 5 mm apart, all on the left breast; four butt vertices 4 mm apart, half on its
        // bone and half on its physics bone.
        var positions = new List<Vector3>();
        var indices = new List<byte>();
        var weights = new List<float>();
        var triangles = new List<int>();
        for (var y = 0; y < 9; y++)
            for (var x = 0; x < 9; x++)
            {
                positions.Add(Breast + new Vector3((x - 4) * .005f, (y - 4) * .005f, 0));
                indices.AddRange([0, 0]);
                weights.AddRange([1, 0]);
                if (x < 8 && y < 8)
                    triangles.AddRange([y * 9 + x, y * 9 + x + 1, (y + 1) * 9 + x, y * 9 + x + 1, (y + 1) * 9 + x + 1, (y + 1) * 9 + x]);
            }
        var butt = positions.Count;
        foreach (var (dx, dy) in new[] { (-1, -1), (1, -1), (-1, 1), (1, 1) })
        {
            positions.Add(Butt + new Vector3(dx * .002f, dy * .002f, 0));
            indices.AddRange([1, 2]);
            weights.AddRange([.5f, .5f]);
        }
        triangles.AddRange([butt, butt + 1, butt + 2, butt + 1, butt + 3, butt + 2]);
        string[] bones = ["j_mune_l", "iv_shiri_l", "ya_shiri_phys_l"];
        var mesh = new SkinnedMesh([.. positions], bones, [.. indices], [.. weights], 2, [.. triangles]);
        var read = ImpactSkin.Measure([mesh], Body());

        var breast = read.Patches.Where(patch => patch is { Area: JiggleArea.Breasts, Side: JiggleSide.Left }).ToArray();
        check(breast.Length is > 1 and <= ImpactSkin.MaxPatches &&
              breast.All(patch => patch.Parts is [{ Bone: "j_mune_l", Weight: 1 } part] && Math.Abs(part.Point.Z - .05f) < 1e-5f &&
                                  Math.Abs(part.Point.X) <= .02f + 1e-5f && Math.Abs(part.Point.Y) <= .02f + 1e-5f && patch.Radius is > 0 and < .02f),
            "impact skin: the breast's skin splits into a few patches on it, each skinned to its bone");
        check(read.Patches.Count(patch => patch is { Area: JiggleArea.Butt, Side: JiggleSide.Left }) == 1 &&
              read.Patches.Single(patch => patch.Area == JiggleArea.Butt) is var buttPatch &&
              buttPatch.Parts.Select(part => (part.Bone, part.Weight)).OrderBy(part => part.Bone).SequenceEqual([("iv_shiri_l", .5f), ("ya_shiri_phys_l", .5f)]) &&
              Vector3.Distance(MotionImpacts.Point(buttPatch)!.At(Rest(Body()), MotionEvaluator.Index(Body()))!.Value, Butt) < 1e-5f &&
              Math.Abs(buttPatch.Radius - ImpactSkin.ReachShare * .002f * MathF.Sqrt(2)) < 1e-5f,
            "impact skin: a small patch of butt stays one, skinned across its bones, with its reach");
        check(!read.Patches.Any(patch => patch.Side == JiggleSide.Right) && Valid(Layer(Impact() with { Body = read })),
            "impact skin: a side without skin has no patch, and a read body is valid");

        var few = new SkinnedMesh([Butt, Butt + new Vector3(.002f, 0, 0), Breast], bones, [1, 2, 1, 2, 0, 0], [.5f, .5f, .5f, .5f, 0, 0], 2, [0, 1, 2]);
        check(ImpactSkin.Measure([few], Body()).Patches.IsEmpty, "impact skin: too few vertices make no patch");
    }

    /// <summary>The picker's rules and the panel's lines.</summary>
    private static void Picker(Action<bool, string> check)
    {
        var body = Body();
        var breasts = BreastsOnly();
        check(ImpactPicker.MenuRefused(null) == TimelineWindowViews.SkeletonUnknown && ImpactPicker.MenuRefused(Bare()) == TimelineWindowViews.ImpactNoBones &&
              ImpactPicker.MenuRefused(body) == null && ImpactPicker.MenuRefused(breasts) == null,
            "impact picker: the menu item says there is no skeleton yet, or no breast or butt bones");
        check(ImpactPicker.AreaRefused(breasts, JiggleArea.Butt) == TimelineWindowViews.ImpactAreaMissing(JiggleArea.Butt) &&
              ImpactPicker.AreaRefused(breasts, JiggleArea.Breasts) == null && ImpactPicker.AreaRefused(body, JiggleArea.Butt) == null &&
              TimelineWindowViews.ImpactAreaMissing(JiggleArea.Butt) != TimelineWindowViews.ImpactAreaMissing(JiggleArea.Breasts),
            "impact picker: an area the skeleton has no bones of is greyed, saying which");
        check(ImpactPicker.Start(body) == new MotionImpact(ImpactAreas.All) && ImpactPicker.Start(breasts) is { Areas: ImpactAreas.Breasts, OwnHands: true },
            "impact picker: it starts with every area the skeleton has, hit by its own hands");
        check(ImpactPicker.AddRefused(body, ImpactPicker.Start(body)) == null &&
              ImpactPicker.AddRefused(breasts, new MotionImpact(ImpactAreas.Butt)) == TimelineWindowViews.ImpactNothing &&
              ImpactPicker.AddRefused(body, new MotionImpact(ImpactAreas.None)) == TimelineWindowViews.ImpactNothing &&
              ImpactPicker.AddRefused(body, new MotionImpact(ImpactAreas.All, OwnHands: false)) == TimelineWindowViews.ImpactNothing &&
              ImpactPicker.AddRefused(body, Partnered() with { OwnHands = false, PartnerHits = ImpactHitters.None }) == TimelineWindowViews.ImpactNothing &&
              ImpactPicker.AddRefused(body, Partnered() with { OwnHands = false, PartnerHits = ImpactHitters.Hands }) == null,
            "impact picker: Add is greyed while no area the skeleton has is ticked, or nothing hits it");

        check(TimelineWindowViews.ImpactAreasText(ImpactAreas.All) != TimelineWindowViews.ImpactAreasText(ImpactAreas.Breasts) &&
              TimelineWindowViews.ImpactAreasText(ImpactAreas.Butt) != TimelineWindowViews.ImpactAreasText(ImpactAreas.None) &&
              TimelineWindowViews.ImpactStateText(Impact(), null) != TimelineWindowViews.ImpactStateText(Impact() with { OwnHands = false }, null) &&
              TimelineWindowViews.ImpactHitBy(Partnered(), "Partner One").Contains("Partner One") &&
              !TimelineWindowViews.ImpactHitBy(Partnered() with { PartnerHits = ImpactHitters.None }, "Partner One").Contains("Partner One"),
            "impact panel: the lines say which areas and who hits them");

        var reading = ImpactBodyLine.For(true, "You", true, null, null);
        var theirs = ImpactBodyLine.For(false, "Partner One", false, null, Read);
        check(reading is { Tone: ClipLineTone.Busy, Button: false } && reading.Text.Contains("your") && theirs is { Tone: ClipLineTone.Muted, Button: true } &&
              theirs.Text.Contains("Partner One's") && ImpactBodyLine.For(true, "You", false, null, Read).Text.Contains("your"),
            "impact panel: the body line says whose body it reads and was read from");
        var problem = ImpactBodyLine.For(true, "You", false, "Your body mod can't be read.", Read);
        var unread = ImpactBodyLine.For(true, "You", false, null, null);
        var bare = ImpactBodyLine.For(true, "You", false, null, new ImpactBody([]));
        check(problem is { Text: "Your body mod can't be read.", Tone: ClipLineTone.Error, Button: true } && unread is { Tone: ClipLineTone.Error, Button: true } &&
              bare is { Tone: ClipLineTone.Error, Button: true } && bare.Text != unread.Text,
            "impact panel: a failed read, an unread body and a body without the areas' skin each say so, offering Read again");
    }

    /// <summary>How a body read lands in its layer.</summary>
    private static void Measure(Action<bool, string> check)
    {
        var editor = new TimelineEditor(new TimelineDocument(30, 30, null, [], 1));
        editor.Commit(MotionEdits.AddImpact(editor.Document, Impact() with { Body = null }, "Impact 1", out var key));
        var added = editor.Document;
        var steps = editor.History.UndoCount;
        ImpactBody? BodyOf() => MotionEdits.Find(editor.Document, key)?.Impact?.Body;
        var measures = new ImpactMeasure { Run = run => run() };
        check(!measures.Start("clip", key, added, null) && !measures.Reading(key), "impact read: without a game nothing is read");
        var result = new TaskCompletionSource<ImpactBody>();
        check(measures.Start("clip", key, added, _ => result.Task) && measures.Reading(key), "impact read: the read runs");
        measures.Poll(editor, "clip", false);
        check(measures.Reading(key) && BodyOf() == null, "impact read: nothing lands while it runs");
        result.SetResult(Read);
        measures.Poll(editor, "clip", readOnly: true);
        check(measures.Reading(key), "impact read: a finished read waits while the document can't change");
        measures.Poll(editor, "clip", false);
        check(!measures.Reading(key) && ReferenceEquals(BodyOf(), Read) && editor.History.UndoCount == steps, "impact read: a read landing right after the add folds into it");
        check(editor.Undo() && MotionEdits.Find(editor.Document, key) == null, "impact read: one undo takes the add and its read away");
        editor.Redo();

        var again = new TaskCompletionSource<ImpactBody>();
        var other = new ImpactBody([]);
        check(measures.Start("clip", key, null, _ => again.Task) && !measures.Start("clip", key, null, _ => Task.FromResult(Read)),
            "impact read: Read again starts when none runs, and does nothing while one does");
        again.SetResult(other);
        var before = editor.History.UndoCount;
        measures.Poll(editor, "clip", false);
        check(ReferenceEquals(BodyOf(), other) && editor.History.UndoCount == before + 1, "impact read: Read again is its own undo step");

        var late = new TaskCompletionSource<ImpactBody>();
        measures.Start("clip", key, null, _ => late.Task);
        editor.Commit(MotionEdits.Remove(editor.Document, key));
        var gone = editor.Document;
        late.SetResult(Read);
        measures.Poll(editor, "clip", false);
        check(ReferenceEquals(editor.Document, gone) && !measures.Reading(key), "impact read: a read for a deleted layer is dropped");
        editor.Undo();

        measures.Start("clip", key, null, _ => Task.FromResult(Read));
        measures.Poll(editor, "another clip", false);
        check(ReferenceEquals(BodyOf(), other) && !measures.Reading(key), "impact read: a read for a clip no longer open is dropped");

        var unexpected = 0;
        void Fail(Exception failure)
        {
            measures.Start("clip", key, null, _ => Task.FromException<ImpactBody>(failure));
            measures.Poll(editor, "clip", false, _ => unexpected++);
        }
        Fail(new IOException("Your body mod can't be read."));
        var said = measures.Problem(key);
        Fail(new InvalidOperationException("no actor"));
        var invalid = measures.Problem(key);
        check(said == "Your body mod can't be read." && invalid == ImpactMeasure.Unreadable && unexpected == 0 && ReferenceEquals(BodyOf(), other),
            "impact read: a read's own failure says what went wrong, and the body stays");
        Fail(new FormatException());
        check(measures.Problem(key) == ImpactMeasure.Unreadable && unexpected == 1, "impact read: any other failure says the body can't be read, and is logged");
        measures.Start("clip", key, null, _ => new TaskCompletionSource<ImpactBody>().Task);
        check(measures.Problem(key) == null, "impact read: a new read clears the last problem");
        measures.Drop();
        check(!measures.Reading(key), "impact read: Drop stops every read");

        var offset = MotionEdits.Add(editor.Document, MotionLayerKind.Offset, 0, 30, out var offsetKey, out _);
        check(ImpactMeasure.Landed(offset, offsetKey, Read) == null && ImpactMeasure.Landed(offset, "m99", Read) == null,
            "impact read: a body never lands on another kind of layer or a missing one");
    }

    private static MotionImpact Impact() => new(ImpactAreas.All, Body: Read);

    private static MotionImpact Partnered() => Impact() with { Partner = Partner, PartnerClip = PartnerPath, PartnerBinding = 1 };

    private static MotionLayer Layer(MotionImpact? impact, string key = "m1", int end = 30, float amount = 1) =>
        new(key, MotionLayerKind.Impact, "Impact 1", 0, end, 0, 0, amount, PoseComponents.None, MotionInterpolation.Smooth, Impact: impact);

    private static bool Valid(MotionLayer layer)
    {
        try
        {
            MotionEvaluator.Validate(layer);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static SkeletonDescription Body() => Skeleton(
        ("n_root", null, Vector3.Zero), ("n_hara", "n_root", new Vector3(0, 1, 0)), ("j_kosi", "n_hara", Vector3.Zero), ("j_sebo_a", "j_kosi", new Vector3(0, .1f, 0)),
        ("j_mune_l", "j_sebo_a", new Vector3(.08f, .2f, .05f)), ("j_mune_r", "j_sebo_a", new Vector3(-.08f, .2f, .05f)),
        ("iv_shiri_l", "j_kosi", new Vector3(.07f, -.08f, -.08f)), ("iv_shiri_r", "j_kosi", new Vector3(-.07f, -.08f, -.08f)),
        ("ya_shiri_phys_l", "j_kosi", new Vector3(.07f, -.08f, -.1f)),
        ("j_te_l", "n_root", new Vector3(1, 0, 0)), ("j_te_r", "n_root", new Vector3(-1, 0, 0)));

    private static SkeletonDescription BreastsOnly() => Skeleton(
        ("n_root", null, Vector3.Zero), ("n_hara", "n_root", new Vector3(0, 1, 0)), ("j_kosi", "n_hara", Vector3.Zero), ("j_sebo_a", "j_kosi", new Vector3(0, .1f, 0)),
        ("j_mune_l", "j_sebo_a", new Vector3(.08f, .2f, .05f)), ("j_mune_r", "j_sebo_a", new Vector3(-.08f, .2f, .05f)));

    /// <summary>A partner with the left hand, the hips, the left thigh, a two-bone shaft and the left testicle.</summary>
    private static SkeletonDescription PartnerBody() => Skeleton(
        ("n_root", null, Vector3.Zero), ("n_hara", "n_root", new Vector3(0, 1, 0)), ("j_kosi", "n_hara", Vector3.Zero),
        ("j_asi_a_l", "j_kosi", new Vector3(.1f, -.1f, 0)), ("j_asi_b_l", "j_asi_a_l", new Vector3(0, -.4f, 0)),
        ("iv_ochinko_a", "j_kosi", new Vector3(0, -.1f, .1f)), ("iv_ochinko_b", "iv_ochinko_a", new Vector3(0, 0, .05f)),
        ("iv_kougan_l", "j_kosi", new Vector3(.02f, -.12f, .08f)), ("j_te_l", "n_root", new Vector3(1, 0, 0)));

    private static SkeletonDescription Bare() => Skeleton(
        ("n_root", null, Vector3.Zero), ("n_hara", "n_root", new Vector3(0, 1, 0)), ("j_kosi", "n_hara", Vector3.Zero), ("ya_shiri_phys_l", "j_kosi", Vector3.Zero));

    private static SkeletonDescription Skeleton(params (string Name, string? Parent, Vector3 At)[] bones)
    {
        var at = new Dictionary<string, short>(StringComparer.Ordinal);
        var built = ImmutableArray.CreateBuilder<SkeletonBone>();
        foreach (var (name, parent, place) in bones)
        {
            at[name] = (short)built.Count;
            built.Add(new SkeletonBone(name, parent == null ? (short)-1 : at[parent], 0, T(place)));
        }
        return new SkeletonDescription("impact", "impact-fingerprint", built.ToImmutable(), [], [], []);
    }

    /// <summary>The body over (<paramref name="samples"/> - 1) frames, the left palm at <paramref name="left"/> and the right one at <paramref name="right"/> each sample (else far off).</summary>
    private static MotionClip Clip(int samples, Func<int, Vector3> left, Func<int, Vector3>? right = null, bool loops = false)
    {
        var skeleton = Body();
        var clip = new MotionClip(skeleton, (samples - 1) / 30f, samples) { Loops = loops };
        for (var i = 0; i < samples; i++)
            for (var b = 0; b < skeleton.Bones.Length; b++)
                clip.Set(i, b, b == HandL ? Place(left(i)) : b == HandR && right != null ? Place(right(i)) : MotionTransform.From(skeleton.Bones[b].Reference));
        return clip;
    }

    /// <summary>The partner over (<paramref name="samples"/> - 1) frames at rest, its left palm at <paramref name="palm"/> each sample.</summary>
    private static MotionClip PartnerClip(int samples, Func<int, Vector3> palm)
    {
        var clip = Still(PartnerBody(), samples);
        var hand = MotionEvaluator.Index(clip.Skeleton)["j_te_l"];
        for (var i = 0; i < samples; i++)
            clip.Set(i, hand, Place(palm(i)));
        return clip;
    }

    /// <summary><paramref name="skeleton"/> at rest over (<paramref name="samples"/> - 1) frames.</summary>
    private static MotionClip Still(SkeletonDescription skeleton, int samples)
    {
        var clip = new MotionClip(skeleton, (samples - 1) / 30f, samples);
        for (var i = 0; i < samples; i++)
            for (var b = 0; b < skeleton.Bones.Length; b++)
                clip.Set(i, b, MotionTransform.From(skeleton.Bones[b].Reference));
        return clip;
    }

    private static MotionLinkSet Tracks(string key, LinkTrack track) =>
        new(ImmutableDictionary<string, LinkTrack>.Empty.WithComparers(StringComparer.Ordinal).Add(key, track));

    private static MotionLayer Offset(string key, string bone, Vector3 move) =>
        new(key, MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, T(move)))]);

    /// <summary>A palm <paramref name="gap"/> metres off the left breast's skin along <paramref name="way"/> (in front by default).</summary>
    private static Func<int, Vector3> Toward(Func<int, float> gap, Vector3? way = null) =>
        i => Breast + (way ?? Vector3.UnitZ) * (gap(i) + MotionImpacts.PalmRadius + .02f);

    private static MotionTransform Place(Vector3 at) => new(at, Quaternion.Identity, Vector3.One);

    private static ImmutableArray<ImpactHit> HitsOf(MotionClip clip, MotionLayer layer, ImpactShape[][]? partner = null) =>
        MotionImpacts.Hits(clip, layer, MotionEvaluator.Index(clip.Skeleton), clip.Frame(clip.Samples - 1), default, partner);

    private static MotionClip Applied(MotionClip clip, ImmutableArray<MotionLayer> layers, MotionLinkSet? links = null)
    {
        var copy = clip.Clone();
        MotionEvaluator.Apply(copy, layers, links: links);
        return copy;
    }

    private static MotionTransform[] Rest(SkeletonDescription skeleton) =>
        MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);

    private static bool SameRows(MotionClip a, MotionClip b) =>
        a.Samples == b.Samples && Enumerable.Range(0, a.Samples).All(i => Enumerable.Range(0, a.Bones).All(bone => a.Get(i, bone) == b.Get(i, bone)));

    private static bool Finite(MotionTransform value) =>
        float.IsFinite(value.Position.X + value.Position.Y + value.Position.Z) && float.IsFinite(value.Rotation.X + value.Rotation.Y + value.Rotation.Z + value.Rotation.W);

    private static BoneTransform T(Vector3 position) => new(position, Quaternion.Identity, Vector3.One);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))))) * 180 / MathF.PI;
}
