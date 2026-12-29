using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Mirror animation's maths: a motion mirrored bone by bone, and every kind of bone layer changed so that it does to the mirrored motion
/// what it did before. The body's sides have their own axes, as the game's arms do.
/// </summary>
internal static class FlipFixture
{
    private const int Frames = 60;
    private const float Fine = 2e-4f, FineTurn = .05f;
    private static readonly SkeletonDescription Body = Rig();
    private static readonly Dictionary<string, int> Index = MotionEvaluator.Index(Body);
    private static readonly MotionFlip Flip = new(Body);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Motion(check, reject);
        Layers(check);
        Partners(check);
        Names(check);
        Saved(check);
    }

    private static void Motion(Action<bool, string> check, Action<Action, string> reject)
    {
        var clip = Moving();
        var flipped = Flip.Clip(clip);
        var worst = 0f;
        for (var i = 0; i < clip.Samples; i++)
        {
            var (was, now) = (Model(clip, i), Model(flipped, i));
            for (var b = 0; b < was.Length; b++)
                worst = MathF.Max(worst, Vector3.Distance(MotionMirror.Position(was[Twin(b)].Position), now[b].Position));
        }
        check(worst < 1e-4f, $"mirror: every bone is where its twin was, seen in a mirror (off by {worst * 1000:0.000} mm)");
        var (place, turn) = Apart(clip, Flip.Clip(flipped));
        check(place < 1e-4f && turn < FineTurn, $"mirror: mirroring twice gives the motion back ({place * 1000:0.000} mm, {turn:0.000} degrees)");
        check(flipped.Duration == clip.Duration && flipped.Samples == clip.Samples && flipped.Loops == clip.Loops && flipped.HipsOnHara == clip.HipsOnHara,
            "mirror: the clip keeps its length, samples and settings");

        var rest = At(Body, 3, _ => Rest(Body));
        (place, turn) = Apart(rest, Flip.Clip(rest));
        check(place < 1e-5f && turn < .01f, "mirror: a body at rest stays at rest");

        // One side only: a bone with no twin on this skeleton keeps its own motion.
        var single = Body with { Fingerprint = "flip-single", Bones = Body.Bones.Add(new("j_sk_x_a_l", (short)Index["j_kosi"], 0, T(new Vector3(.1f, 0, 0)))) };
        var alone = single.Bones.Length - 1;
        var swinging = At(single, 5, i =>
        {
            var pose = Rest(single);
            pose[alone] = pose[alone] with { Rotation = Q(Vector3.UnitX, 5 * i) };
            return pose;
        });
        check(Enumerable.Range(0, 5).All(i => new MotionFlip(single).Clip(swinging).Get(i, alone) == swinging.Get(i, alone)) &&
              new MotionFlip(single).Bone("j_sk_x_a_l") == "j_sk_x_a_l", "mirror: a bone without a twin keeps its own motion");

        reject(() => Flip.Clip(new MotionClip(Body, 1, 2) { BlendHint = 1 }), "mirror: an additive clip is refused");
        reject(() => Flip.Clip(new MotionClip(single, 1, 2)), "mirror: a motion on another skeleton is refused");
    }

    /// <summary>For every kind: the layers on the motion, then mirrored, give what the mirrored layers give on the mirrored motion.</summary>
    private static void Layers(Action<bool, string> check)
    {
        foreach (var (name, layers, place, turn, clip) in Cases())
            Same(check, name, clip ?? Moving(), layers, null, place, turn);
    }

    /// <summary>Layers of most kinds with how near mirroring keeps them, and the motion each needs to do something; null for <see cref="Moving(float, int, bool)"/>.</summary>
    internal static IEnumerable<(string Name, MotionLayer[] Layers, float Place, float Turn, MotionClip? Clip)> Cases()
    {
        var offset = Layer(MotionLayerKind.Offset) with
        {
            Keys =
            [
                Key(0, ("j_ude_a_l", T(new Vector3(.01f, .02f, .03f), Q(new Vector3(1, 2, 3), 25))), ("j_sebo_b", T(new Vector3(.02f, 0, .01f), Q(new Vector3(2, -1, 1), 12)))),
                Key(30, ("j_ude_a_l", T(Vector3.Zero, Q(Vector3.UnitZ, -30))), ("j_asi_a_r", T(new Vector3(.03f, 0, 0), Q(Vector3.UnitY, 15)))),
            ],
        };
        yield return ("offset", [offset], Fine, FineTurn, null);
        yield return ("amplitude", [Layer(MotionLayerKind.Amplitude, 1.7f, "j_ude_a_l", "j_sebo_b", "j_asi_a_r")], Fine, FineTurn, null);
        yield return ("pose", [Layer(MotionLayerKind.Pose) with
        {
            Keys = [Key(10, Posed("j_ude_b_l", new Vector3(1, 0, 2), 40), Posed("j_kao", new Vector3(1, 3, 0), 20)), Key(40, Posed("j_ude_b_l", new Vector3(0, 1, 1), -20))],
        }], Fine, FineTurn, null);
        yield return ("symmetry", [Layer(MotionLayerKind.Symmetry, 1, "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_asi_a_l")], Fine, FineTurn, null);
        yield return ("planted feet", [Layer(MotionLayerKind.Pin) with { Pins = [new(PinChains.FootL, Planted: true), new(PinChains.FootR, Planted: true)] }],
            Fine, FineTurn, Standing());
        yield return ("pinned hand", [Layer(MotionLayerKind.Pin) with
        {
            Pins = [new(PinChains.HandL, Bend: 25)],
            Keys = [Key(0, (PinChains.HandL, T(new Vector3(.35f, 1.35f, .3f), Q(new Vector3(1, 1, 0), 30)))), Key(40, (PinChains.HandL, T(new Vector3(.3f, 1.2f, .35f), Q(Vector3.UnitY, -30))))],
        }], Fine, FineTurn, null);
        yield return ("hand riding a bone", [Layer(MotionLayerKind.Pin) with
        {
            Pins = [new(PinChains.HandR, RelativeTo: "j_kao"), new(PinChains.HandL, RelativeTo: "j_asi_a_l")],
            Keys = [Key(0, (PinChains.HandR, T(new Vector3(.05f, .12f, .2f), Q(new Vector3(0, 1, 2), 50))), (PinChains.HandL, T(new Vector3(.1f, -.1f, .05f), Q(Vector3.UnitX, 40))))],
        }], Fine, .1f, null);
        var loop = Rest(Body).Select((value, b) => (Body.Bones[b].Name, Value: value with { Rotation = value.Rotation * Q(new Vector3(b % 3, 1, b % 2), 6 + b % 5) })).ToArray();
        yield return ("match loop", [Fix(new(MotionFixKind.MatchLoop, loop.ToImmutableDictionary(item => item.Name, item => item.Value.ToBone()),
            loop.ToImmutableDictionary(item => item.Name, item => (item.Value with { Rotation = item.Value.Rotation * Q(Vector3.UnitX, 1) }).ToBone()))) with { Start = 45 }],
            Fine, FineTurn, null);
        yield return ("smooth jitter", [Fix(new(MotionFixKind.SmoothJitter))], Fine, FineTurn, null);
        foreach (var side in new[] { MotionHandSide.Left, MotionHandSide.Right, MotionHandSide.Both })
            yield return ($"hand shape {side}", [Fix(new(MotionFixKind.HandShape, Hand: new(side, "fist", .2f, .3f))) with { Components = PoseComponents.Rotation }], Fine, FineTurn, null);
        yield return ("root reset", [Fix(new(MotionFixKind.ResetRoot, Axes: MotionAxes.Y))], Fine, FineTurn, Wandering());
        yield return ("close loop", [Fix(new(MotionFixKind.CloseLoop)) with { Start = 45 }], Fine, FineTurn, Moving(loops: true));
        yield return ("natural joints", [Fix(new(MotionFixKind.NaturalJoints, Checks: NaturalChecks.All))], .001f, .3f, Moving(strength: 3));
        yield return ("clipping", [Fix(new(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f, Body: ClippingFixture.Human()))], .004f, 2, Folded());
        yield return ("idle", [Layer(MotionLayerKind.Idle) with
        {
            Idle = new("Donor", 1, 4, Turns(("j_sebo_b", new Vector3(1, .5f, .2f)), ("j_ude_a_l", new Vector3(0, 1, .4f)), ("j_asi_a_r", new Vector3(1, 0, 1)), ("n_sippo_a", Vector3.UnitY)),
                [0, 0, 0, .02f, .01f, 0, .03f, 0, .01f, .01f, 0, 0], Arms: 1),
        }], Fine, FineTurn, null);
        yield return ("copied motion", [Layer(MotionLayerKind.CopyMotion, 1, "j_ude_a_l", "j_ude_b_r", "j_sebo_b", "n_hara") with
        {
            Copy = new("Dance", "emote/dance01", null, 1, 4, 0, Turns(("j_ude_a_l", new Vector3(1, 2, 0)), ("j_ude_b_r", Vector3.UnitZ), ("j_sebo_b", new Vector3(1, 0, 1))),
                ImmutableDictionary<string, ImmutableArray<float>>.Empty.Add("n_hara", [0, 1, 0, .05f, .98f, 0, .08f, 1, .02f, .02f, 1, 0]),
                ImmutableDictionary<string, ImmutableArray<float>>.Empty),
        }], Fine, FineTurn, null);
        foreach (var direction in new[] { 0f, 35f, 90f, -120f, 180f })
            yield return ($"swing at {direction} degrees", [Layer(MotionLayerKind.Swing, 1, "j_ude_a_l", "j_ude_a_r", "j_asi_a_l", "j_sebo_a") with { Swing = new(2, direction, 12, 9) }],
                Fine, FineTurn, null);
        yield return ("one-sided swing", [Layer(MotionLayerKind.Swing, 1, "j_ude_a_l", "j_ude_b_l") with { Swing = new(3, 20, 15, 5, Shape: .4f) }], Fine, FineTurn, null);
        yield return ("swinging hips", [Layer(MotionLayerKind.Swing, 1, "j_kosi") with { Swing = new(2, 40, 8, 6, Holds: SwingHolds.FootL | SwingHolds.HandR) }], Fine, FineTurn, null);
        yield return ("smooth", [Layer(MotionLayerKind.Smooth, 1, "j_ude_a_l", "j_sebo_b") with { Window = 6 }], Fine, FineTurn, null);
        yield return ("noise", [Layer(MotionLayerKind.Noise, 1, "j_ude_a_l", "j_ude_a_r", "j_sebo_b", "n_hara") with { Noise = new(8, 6, .02f, 2, 5) }], Fine, FineTurn, null);
        yield return ("look at a spot", [Look(new()) with { Keys = [Key(0, (MotionLooks.KeyBone, T(new Vector3(.8f, 1.7f, 1)))), Key(40, (MotionLooks.KeyBone, T(new Vector3(-.3f, 1.2f, 1.5f))))] }],
            Fine, FineTurn, null);
        yield return ("look at a hand", [Look(new("j_te_l"))], Fine, FineTurn, null);
        yield return ("repeat", [Layer(MotionLayerKind.Repeat, 1, "j_ude_a_l", "j_sebo_b") with { Start = 20, Repeat = new(5, 17) }], Fine, FineTurn, null);
        yield return ("balance", [Layer(MotionLayerKind.Balance) with { Balance = new() }], .001f, .2f, Standing(lean: 60));
        yield return ("jiggle", [Layer(MotionLayerKind.Jiggle) with { Jiggle = new() }], Fine, FineTurn, null);
        yield return ("tail", [Layer(MotionLayerKind.Tail) with { Tail = new() }], Fine, FineTurn, null);
        yield return ("impact", [Layer(MotionLayerKind.Impact) with { Impact = new(ImpactAreas.Breasts, Body: Skin()) }], Fine, .1f, Hitting());
        yield return ("a stack of layers", [offset, Layer(MotionLayerKind.Noise, .6f, "j_ude_b_l") with { Noise = new() },
            Layer(MotionLayerKind.Pin) with { Pins = [new(PinChains.FootL, Planted: true)] }, Look(new("j_te_r"))], Fine, FineTurn, null);
    }

    /// <summary>Layers that follow a partner: both sides mirrored, the partner's bone the other side's.</summary>
    private static void Partners(Action<bool, string> check)
    {
        var partner = new Guid("4b0c7d2e-91fa-4c36-8a5d-06e3b7f1c928");
        var clip = Moving();
        var other = Moving(strength: .6f, seed: 7);
        LinkTrack Track(MotionClip theirs, string bone, bool mirrored)
        {
            var move = mirrored ? new Vector3(-.03f, .02f, .01f) : new Vector3(.03f, .02f, .01f);
            ImmutableArray<MotionTransform> before = [.. Enumerable.Range(0, theirs.Samples).Select(i => Model(theirs, i)[Index[bone]])];
            return new LinkTrack(before, [.. before.Select(value => value with { Position = value.Position + move })], theirs.Duration);
        }
        MotionLinkSet Set(LinkTrack track) => new(MotionLinkSet.Empty.Tracks.Add("m1", track));

        var link = Layer(MotionLayerKind.Link) with { Link = new("j_te_l", partner, "j_te_r", "partner.pap", 0, Bend: 15) };
        Same(check, "hand linked to a partner's", clip, [link], (Set(Track(other, "j_te_r", false)), Set(Track(Flip.Clip(other), "j_te_l", true))), Fine, .1f);
        var hips = Layer(MotionLayerKind.Link) with { Link = new("j_kosi", partner, "j_kosi", "partner.pap", 0, Holds: [PinChains.FootL]) };
        Same(check, "hips linked to a partner's", clip, [hips], (Set(Track(other, "j_kosi", false)), Set(Track(Flip.Clip(other), "j_kosi", true))), Fine, .1f);
        var made = Flip.Layer(link).Link!;
        check(made is { Bone: "j_te_r", PartnerBone: "j_te_l", Bend: -15 } && made.Partner == partner && Flip.Layer(hips).Link!.Holds.SequenceEqual([PinChains.FootR]),
            "mirror: a link swaps its own bone and the partner's, and what it holds");
    }

    /// <summary>What the panels show: bones, sides and names swap, and mirroring the layers twice gives them back.</summary>
    private static void Names(Action<bool, string> check)
    {
        var named = Layer(MotionLayerKind.Symmetry, 1, "j_ude_a_l") with { Name = MotionSymmetry.DefaultName(MotionSide.Left) };
        check(Flip.Layer(named) is { From: MotionSide.Right } right && right.Name == MotionSymmetry.DefaultName(MotionSide.Right) && right.Bones.SequenceEqual(["j_ude_a_r"]) &&
              Flip.Layer(named with { Name = "My arms" }).Name == "My arms", "mirror: a symmetry copies from the other side, its own name kept");
        var timed = Layer(MotionLayerKind.Offset) with
        {
            Timing = new(Moves: [new("j_te_l", 4, 8, MotionKeyChange.Moved), new(null, 9, 12, MotionKeyChange.Moved)]),
            Keys = [new(8, ImmutableDictionary<string, BoneTransform>.Empty, ["j_te_l", "j_kao"])],
        };
        check(Flip.Layer(timed) is var moved && moved.Timing!.Moves[0].Bone == "j_te_r" && moved.Timing.Moves[1].Bone == null && moved.Timing.Moves[0].Frame == 8 &&
              moved.Keys[0].Moved.Order().SequenceEqual(["j_kao", "j_te_r"]), "mirror: motion keys keep their frames on the other side's bones");
        check(Flip.Names(ImmutableArray.Create("j_te_l", "j_kao", "j_unknown_l")).SequenceEqual(["j_te_r", "j_kao", "j_unknown_l"]), "mirror: left out bones swap sides too");
        // A hand riding a bone this skeleton has on one side only stays with it, its spot in that bone's own space.
        var single = new MotionFlip(Body with
        {
            Fingerprint = "flip-riding", Bones = Body.Bones.Add(new("j_sk_x_a_l", (short)Index["j_kosi"], 0, T(new Vector3(.1f, 0, 0), Q(new Vector3(1, 2, 0), 40)))),
        });
        var riding = Layer(MotionLayerKind.Pin) with
        {
            Pins = [new(PinChains.HandL, RelativeTo: "j_sk_x_a_l")],
            Keys = [Key(0, (PinChains.HandL, T(new Vector3(.1f, -.1f, .05f), Q(Vector3.UnitX, 40))))],
        };
        var (there, back) = (single.Layer(riding), single.Layer(single.Layer(riding)));
        var (was, now) = (riding.Keys[0].Bones[PinChains.HandL], back.Keys[0].Bones[PinChains.HandL]);
        check(there.Pins[0].RelativeTo == "j_sk_x_a_l" && Vector3.Distance(was.Position, now.Position) < 1e-5f && Degrees(was.Rotation, now.Rotation) < .01f,
            "mirror: a hand riding a bone without a twin keeps riding it, and mirroring twice gives its keys back");

        var clip = Moving();
        foreach (var (name, layers, _, _, source) in Cases())
        {
            var twice = Flip.Layers(Flip.Layers([.. layers]));
            var (place, turn) = Apart(Applied(source ?? clip, layers), Applied(source ?? clip, [.. twice]));
            check(place < 5e-4f && turn < .2f && twice.Zip(layers).All(pair => pair.First.Name == pair.Second.Name && pair.First.Bones.SequenceEqual(pair.Second.Bones) &&
                    pair.First.Pins.SequenceEqual(pair.Second.Pins) && pair.First.Swing == pair.Second.Swing && pair.First.Noise == pair.Second.Noise && pair.First.Look == pair.Second.Look),
                $"mirror: {name}: mirroring twice gives the layer back ({place * 1000:0.000} mm, {turn:0.000} degrees)");
        }
    }

    /// <summary>The two saved flags: kept by a journal, and absent from older ones.</summary>
    private static void Saved(Action<bool, string> check)
    {
        var swing = new MotionSwing(2, 30, 10, 5, Mirrored: true);
        var noise = new MotionNoise(3, Mirrored: true);
        check(JsonSerializer.Deserialize<MotionSwing>(JsonSerializer.Serialize(swing)) == swing && JsonSerializer.Deserialize<MotionNoise>(JsonSerializer.Serialize(noise)) == noise,
            "mirror: a mirrored swing and noise are saved as such");
        check(!JsonSerializer.Serialize(swing with { Mirrored = false }).Contains("Mirrored") && JsonSerializer.Deserialize<MotionNoise>("{\"Tilt\":4}") is { Mirrored: false, Tilt: 4 },
            "mirror: a swing or noise saved before mirroring loads as it was");
    }

    private static void Same(Action<bool, string> check, string name, MotionClip clip, MotionLayer[] layers, (MotionLinkSet Own, MotionLinkSet Mirrored)? links, float place, float turn)
    {
        var plain = Applied(clip, layers, links?.Own);
        var (moved, turned) = Apart(clip, plain);
        var (off, askew) = Apart(Flip.Clip(plain), Applied(Flip.Clip(clip), [.. Flip.Layers([.. layers])], links?.Mirrored));
        check(moved > .002f || turned > 1, $"mirror: {name}: the layer does something here ({moved * 1000:0.0} mm, {turned:0.0} degrees)");
        check(off < place && askew < turn, $"mirror: {name}: does to the mirrored motion what it did before ({off * 1000:0.000} mm, {askew:0.000} degrees off)");
    }

    private static MotionClip Applied(MotionClip clip, MotionLayer[] layers, MotionLinkSet? links = null)
    {
        var made = clip.Clone();
        MotionEvaluator.Apply(made, [.. layers.Select((layer, i) => layer with { Key = "m" + (i + 1) })], links: links);
        return made;
    }

    /// <summary>The furthest two clips are apart: metres in the character's space, degrees in each bone's own.</summary>
    internal static (float Place, float Turn) Apart(MotionClip a, MotionClip b)
    {
        var (place, turn) = (0f, 0f);
        for (var i = 0; i < a.Samples; i++)
        {
            var (x, y) = (Model(a, i), Model(b, i));
            for (var bone = 0; bone < x.Length; bone++)
            {
                place = MathF.Max(place, Vector3.Distance(x[bone].Position, y[bone].Position));
                turn = MathF.Max(turn, Degrees(a.Get(i, bone).Rotation, b.Get(i, bone).Rotation));
            }
        }
        return (place, turn);
    }

    // From the difference rather than the dot: near 0 degrees an acos of the dot has no digits left.
    private static float Degrees(Quaternion a, Quaternion b)
    {
        (a, b) = (Quaternion.Normalize(a), Quaternion.Normalize(b));
        return 4 * MathF.Asin(Math.Clamp((MotionEvaluator.Align(a, b) - b).Length() / 2, 0, 1)) * 180 / MathF.PI;
    }

    private static int Twin(int bone) => MotionMirror.Twin(Body.Bones[bone].Name) is { } name ? Index[name] : bone;

    /// <summary><see cref="TurnIkFixture.Body"/>, shaped like the game's, with whole hands, a tail and breasts.</summary>
    internal static SkeletonDescription Rig()
    {
        var body = TurnIkFixture.Body();
        var bones = body.Bones.ToList();
        var above = (short)TurnIkFixture.Kosi;
        foreach (var link in "abcd")
        {
            bones.Add(new($"n_sippo_{link}", above, 0, link == 'a' ? T(new Vector3(0, -.02f, -.1f), Q(Vector3.UnitY, 90)) : T(new Vector3(.12f, 0, 0))));
            above = (short)(bones.Count - 1);
        }
        // The hands reach out sideways, the palms down and the thumbs forward: the left one's Z is forward, the right one's back.
        foreach (var (hand, side, front) in new[] { (TurnIkFixture.HandL, "l", 1f), (TurnIkFixture.HandR, "r", -1f) })
            foreach (var (finger, place, turn) in new[] { ("naka", new Vector3(.08f, 0, -.02f), 0f), ("kusu", new Vector3(.08f, 0, -.04f), 0), ("ko", new Vector3(.07f, 0, -.06f), 0), ("oya", new Vector3(.02f, 0, .03f), -50) })
            {
                bones.Add(new($"j_{finger}_a_{side}", (short)hand, 0, T(place with { Z = place.Z * front }, Q(Vector3.UnitY, turn * front))));
                bones.Add(new($"j_{finger}_b_{side}", (short)(bones.Count - 1), 0, T(new Vector3(.03f, 0, 0))));
            }
        // The chest's X is up, its Y to the character's right: the breasts point forward, their X along them.
        bones.Add(new("j_mune_l", TurnIkFixture.Chest, 0, T(new Vector3(-.02f, -.08f, .08f), Q(Vector3.UnitY, -90))));
        bones.Add(new("j_mune_r", TurnIkFixture.Chest, 0, T(new Vector3(-.02f, .08f, .08f), Q(Vector3.UnitY, -90))));
        return new("flip-rig", "flip-rig-fingerprint", [.. bones], [], [], []);
    }

    /// <summary>A lopsided motion: every bone turns its own way at its own pace, the body slides about, the knees and elbows bent.</summary>
    internal static MotionClip Moving(float strength = 1, int seed = 1, bool loops = false) => At(Body, Frames + 1, i => Pose(i, strength, seed), loops);

    /// <summary>The same motion on <paramref name="skeleton"/>, <see cref="Rig"/> with bones added after its own, which stay at rest.</summary>
    internal static MotionClip Moving(SkeletonDescription skeleton) => At(skeleton, Frames + 1, i => [.. Pose(i, 1, 1), .. Rest(skeleton).Skip(Body.Bones.Length)]);

    private static MotionTransform[] Pose(int i, float strength, int seed)
    {
        var pose = Rest(Body);
        for (var b = 1; b < pose.Length; b++)
        {
            var axis = Vector3.Normalize(new Vector3(MathF.Sin(b * 1.7f + seed), MathF.Cos(b * 2.3f), MathF.Sin(b * .9f + 2)));
            var limb = Body.Bones[b].Name;
            var most = limb.StartsWith("j_asi_c", StringComparison.Ordinal) || limb.StartsWith("n_hte", StringComparison.Ordinal) ? 0 : 7f;
            pose[b] = pose[b] with { Rotation = Quaternion.Normalize(pose[b].Rotation * Q(axis, strength * most * MathF.Sin(i * .1f * (1 + b % 4) + b + seed))) };
        }
        foreach (var (bone, axis, degrees) in new[]
                 {
                     (TurnIkFixture.ForearmL, -Vector3.UnitZ, 50f), (TurnIkFixture.ForearmR, -Vector3.UnitZ, 35f), (TurnIkFixture.KneeL, Vector3.UnitZ, 25f), (TurnIkFixture.KneeR, Vector3.UnitZ, 35f),
                 })
            pose[bone] = pose[bone] with { Rotation = Quaternion.Normalize(pose[bone].Rotation * Q(axis, degrees)) };
        pose[TurnIkFixture.Hara] = pose[TurnIkFixture.Hara] with
        {
            Position = new Vector3(.04f * MathF.Sin(i * .1f + seed), 1 + .02f * MathF.Sin(i * .2f), .03f * MathF.Cos(i * .13f)),
        };
        return pose;
    }

    /// <summary>Leaning to one side and swaying a little on both feet; at a far <paramref name="lean"/> the weight is off them.</summary>
    private static MotionClip Standing(float lean = 15) => At(Body, Frames + 1, i =>
    {
        var pose = Rest(Body);
        pose[TurnIkFixture.Hara] = pose[TurnIkFixture.Hara] with { Position = new Vector3(.015f * MathF.Sin(i * .06f), 1, .01f * MathF.Sin(i * .05f)) };
        pose[TurnIkFixture.SpineA] = pose[TurnIkFixture.SpineA] with { Rotation = Quaternion.Normalize(pose[TurnIkFixture.SpineA].Rotation * Q(new Vector3(0, 1, 2), lean + .1f * i)) };
        return pose;
    });

    /// <summary><see cref="Moving()"/> on a root that walks off and turns.</summary>
    private static MotionClip Wandering() => At(Body, Frames + 1, i =>
    {
        var pose = Pose(i, 1, 1);
        pose[TurnIkFixture.Root] = T2(new Vector3(.01f * i, 0, .02f * i), Q(Vector3.UnitY, 1.5f * i));
        return pose;
    });

    /// <summary>The left hand to the left breast and away again, twice.</summary>
    private static MotionClip Hitting() => At(Body, Frames + 1, i =>
    {
        var pose = Rest(Body);
        var model = MotionEvaluator.ModelSpace(Body, pose);
        var chest = model[Index["j_mune_l"]].Position;
        var away = .16f - .16f * MathF.Max(0, MathF.Sin(i * MathF.PI / 15));
        var chain = ClipArm.Chain(Body, Index, true)!;
        PinSolver.HoldTurn(Body, pose, model, chain.End, Q(Vector3.UnitY, 90));
        ClipArm.Solve(Body, pose, model, chain, chest + new Vector3(.03f, 0, .11f + away), 0);
        return pose;
    });

    /// <summary>The left forearm folded into the belly.</summary>
    private static MotionClip Folded() => At(Body, 8, i =>
    {
        var pose = Rest(Body);
        var model = MotionEvaluator.ModelSpace(Body, pose);
        var chain = ClipArm.Chain(Body, Index, true)!;
        PinSolver.HoldTurn(Body, pose, model, chain.End, Q(Vector3.UnitY, 90));
        ClipArm.Solve(Body, pose, model, chain, new Vector3(.05f, 1.36f, .17f + .002f * i), 0);
        return pose;
    });

    /// <summary>One patch of skin on each breast, 5 cm along its bone.</summary>
    private static ImpactBody Skin() => new(
    [
        new(JiggleArea.Breasts, JiggleSide.Left, [new("j_mune_l", 1, new Vector3(.05f, 0, 0))], .02f),
        new(JiggleArea.Breasts, JiggleSide.Right, [new("j_mune_r", 1, new Vector3(.05f, 0, 0))], .02f),
    ]);

    private static MotionLayer Layer(MotionLayerKind kind, float amount = 1, params string[] bones) =>
        new("m1", kind, $"{kind} 1", 0, Frames, 6, 6, amount, PoseComponents.All, MotionInterpolation.Smooth, Bones: [.. bones]);

    private static MotionLayer Fix(MotionFix fix) => Layer(MotionLayerKind.Fix) with { FadeIn = 0, FadeOut = 0, Fix = fix, Components = PoseComponents.Rotation | PoseComponents.Position };

    private static MotionLayer Look(MotionLook look) => Layer(MotionLayerKind.LookAt, 1, [.. MotionLooks.Chain]) with { Look = look, Components = PoseComponents.Rotation };

    private static MotionKey Key(int frame, params (string Bone, BoneTransform Value)[] bones) => new(frame, bones.ToImmutableDictionary(item => item.Bone, item => item.Value));

    private static (string, BoneTransform) Posed(string bone, Vector3 axis, float degrees)
    {
        var rest = Body.Bones[Index[bone]].Reference;
        return (bone, rest with { Rotation = Quaternion.Normalize(rest.Rotation * Q(axis, degrees)) });
    }

    /// <summary>Four samples of each bone's turn round its axis, there and back.</summary>
    private static ImmutableDictionary<string, ImmutableArray<float>> Turns(params (string Bone, Vector3 Axis)[] bones) => bones.ToImmutableDictionary(item => item.Bone, item =>
        new[] { 0f, 8, 14, 3 }.Select(degrees => Q(item.Axis, degrees)).SelectMany(turn => new[] { turn.X, turn.Y, turn.Z, turn.W }).ToImmutableArray());

    private static MotionClip At(SkeletonDescription skeleton, int samples, Func<int, MotionTransform[]> pose, bool loops = false)
    {
        var clip = new MotionClip(skeleton, (samples - 1) / (float)TimelineDocument.Fps, samples) { Loops = loops };
        for (var i = 0; i < samples; i++)
        {
            var at = pose(i);
            for (var b = 0; b < at.Length; b++)
                clip.Set(i, b, at[b]);
        }
        MotionEvaluator.Continuity(clip);
        return clip;
    }

    internal static MotionTransform[] Model(MotionClip clip, int sample) =>
        MotionEvaluator.ModelSpace(clip.Skeleton, [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))]);

    private static MotionTransform[] Rest(SkeletonDescription skeleton) => [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static MotionTransform T2(Vector3 position, Quaternion rotation) => new(position, rotation, Vector3.One);

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * MathF.PI / 180);
}
