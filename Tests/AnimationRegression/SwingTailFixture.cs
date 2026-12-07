using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Physics;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A swing on a tail: a five-bone tail pointing back from the hips, 8 cm a segment. Each bone leans across its own length, so the tail
/// wags side to side without rolling and bobs at Direction 90; its end leans Tilt at most whatever Follow; Follow puts the end up to
/// half a swing behind the top; loops meet at the seam and other layers start and end at rest without a snap. Then twins, one pose,
/// the picker and the physics bones it marks, journals saved before Follow, and held feet on a whole body.
/// </summary>
internal static class SwingTailFixture
{
    private const string Hips = "j_kosi", A = "n_sippo_a", B = "n_sippo_b", C = "n_sippo_c", D = "n_sippo_d", E = "n_sippo_e";
    private const float Segment = .08f;
    private static readonly string[] Tail = [A, B, C, D, E];

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Bounded(check);
        Lag(check);
        Smooth(check);
        Joints(check);
        Carried(check);
        Curled(check);
        Axes(check);
        Seam(check);
        Ends(check);
        Twist(check);
        Twins(check);
        Pose(check);
        Physics(check);
        Journals(check);
        Holds(check);
    }

    // The user's tail (2026-11-29): the old follow-through swung the tip three times Tilt, in an S, half a swing behind the top.
    private static void Bounded(Action<bool, string> check)
    {
        var loop = Clip(169, 168, loops: true);
        foreach (var follow in new[] { 0f, .5f, 1 })
            foreach (var count in new[] { 1, 2, 8 })
            {
                var swung = Applied(loop, Swing(new MotionSwing(count, 0, 20, Follow: follow), Tail) with { End = 168 });
                var most = Enumerable.Range(0, 5).Select(k => Enumerable.Range(0, 169).Max(i => MathF.Abs(Side(swung, i, k)))).ToArray();
                check((follow == 0 ? MathF.Abs(most[4] - 20) < .5f : most[4] < 20) && most[0] < 4.2f && most[0] > 3.8f,
                    $"a tail's end leans Tilt at most, all of it at Follow 0, and its top a fifth of it, at Follow {follow:0.#} and {count} swings ({most[4]:0.##} and {most[0]:0.##} degrees)");
                var stretch = Enumerable.Range(0, 169).Max(i => Enumerable.Range(0, 5).Max(k => MathF.Abs(Length(swung, i, k) - Segment)));
                check(stretch < 1e-4f, $"a swing keeps the tail's segment lengths at Follow {follow:0.#} and {count} swings ({stretch * 1000:0.####} mm off)");
            }
        var soft = Applied(loop, Swing(new MotionSwing(2, 0, 20, Follow: .5f), Tail) with { End = 168 });
        var leans = Enumerable.Range(0, 5).Select(k => Enumerable.Range(0, 169).Max(i => MathF.Abs(Side(soft, i, k)))).ToArray();
        check(leans.Zip(leans.Skip(1)).All(pair => pair.Second > pair.First), $"each bone down the tail leans further ({string.Join(", ", leans.Select(l => l.ToString("0.#")))})");
    }

    private static void Lag(Action<bool, string> check)
    {
        var loop = Clip(169, 168, loops: true);
        // Each joint's own bend, which runs behind the one above it; the bones' leans add up those bends.
        int Peak(MotionClip clip, int k) => Enumerable.Range(0, 84).MaxBy(i => Bend(clip, i, k));
        int[] Peaks(float follow)
        {
            var swung = Applied(loop, Swing(new MotionSwing(2, 0, 20, Follow: follow), Tail) with { End = 168 });
            return [.. Enumerable.Range(0, 5).Select(k => Peak(swung, k))];
        }
        var (none, half, full) = (Peaks(0), Peaks(.5f), Peaks(1));
        check(none.All(peak => peak == 21), $"at Follow 0 the whole tail peaks together, a quarter swing in ({string.Join(", ", none)})");
        check(half[0] == 21 && half[4] == 42 && half.Zip(half.Skip(1)).All(pair => pair.Second > pair.First),
            $"at Follow 50% the end peaks a quarter swing after the top, each bone after the one above ({string.Join(", ", half)})");
        check(full[0] == 21 && full[4] == 63, $"at Follow 100% the end peaks half a swing after the top ({string.Join(", ", full)})");
        var two = Applied(loop, Swing(new MotionSwing(2, 0, 20, Follow: 1), A, B) with { End = 168 });
        check(Peak(two, 0) == 21 && Peak(two, 1) == 42, $"a two-bone chain trails by a quarter swing at most ({Peak(two, 0)}, {Peak(two, 1)})");
        var plan = MotionSwings.Plan(Rig(), Swing(new MotionSwing(Follow: 1), A, C, E), MotionEvaluator.Index(Rig()));
        check(plan is [{ Above: -1, Lag: 0 }, { Above: 0 } middle, { Above: 1 } end] && MathF.Abs(middle.Share - 2 / 3f) < 1e-6f && end.Share == 1 &&
              MathF.Abs(middle.Lag - .25f) < 1e-6f && MathF.Abs(end.Lag - .5f) < 1e-6f && end.Most == end.Lag,
            "a chain with gaps counts only its swung bones: thirds of the tilt, a quarter swing behind each");
    }

    // The user (2026-11-30): the tail "randomly stops and stutters". Shape flattened the wave into plateaus, so at Shape 100% and Follow 88%
    // the tip stopped 8 times a swing; it may only slow down at its two turn-arounds.
    private static void Smooth(Action<bool, string> check)
    {
        var loop = Clip(337, 336, loops: true);
        foreach (var (shape, follow) in new[] { (0f, 0f), (.5f, .5f), (1f, 0f), (1f, .88f), (1f, 1f) })
        {
            var swung = Applied(loop, Swing(new MotionSwing(2, 0, 90, Follow: follow, Shape: shape), Tail) with { End = 336 });
            var speed = Enumerable.Range(1, 336).Select(i => Vector3.Distance(Tip(swung, i, 4), Tip(swung, i - 1, 4))).ToArray();
            var dips = Enumerable.Range(1, speed.Length - 2).Count(i => speed[i] < speed[i - 1] && speed[i] <= speed[i + 1]);
            check(dips == 4, $"a tail swung twice at Shape {shape:0%} and Follow {follow:0%} slows only at its 4 turn-arounds ({dips} times)");
        }
    }

    // A review (2026-11-30): each bone turned by its running share less its parent's at another point of the wave, so at Tilt 90 and
    // Follow 100% the joints bent from 18 degrees at the top to 64 at the end, a hook. Each joint now bends its own part of Tilt.
    private static void Joints(Action<bool, string> check)
    {
        var loop = Clip(169, 168, loops: true);
        foreach (var follow in new[] { 0f, .5f, 1 })
        {
            var swung = Applied(loop, Swing(new MotionSwing(2, 0, 90, Follow: follow), Tail) with { End = 168 });
            var bends = Enumerable.Range(0, 5).Select(k => Enumerable.Range(0, 169).Max(i => MathF.Abs(Bend(swung, i, k)))).ToArray();
            check(bends.All(bend => bend < 18.1f) && bends.All(bend => bend > 17.9f),
                $"each joint of a tail swung 90 degrees bends a fifth of it at Follow {follow:0%} ({string.Join(", ", bends.Select(b => b.ToString("0.#")))})");
        }
    }

    // A review (2026-11-30): each bone leaned across its own length, so on a tail that hangs down and curls back up the lower bones
    // swung the other way. A chain now swings about one axis, read from its top bone at rest.
    private static void Curled(Action<bool, string> check)
    {
        var rig = Rig();
        var curled = new SkeletonDescription("curled-tail-rig", "curled-tail-rig-fingerprint",
        [
            .. rig.Bones.Select(bone => bone.Name switch
            {
                A => bone with { Reference = T(bone.Reference.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -40 * MathF.PI / 180)) },
                D => bone with { Reference = T(bone.Reference.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 80 * MathF.PI / 180)) },
                _ => bone,
            }),
        ], [], [], []);
        var index = MotionEvaluator.Index(curled);
        var poses = Enumerable.Range(0, 169).Select(_ => curled.Bones.Select(bone => bone.Reference).ToArray()).ToArray();
        var made = MotionClip.FromPoses(curled, 168f / TimelineDocument.Fps, poses);
        var still = new MotionClip(curled, made.Duration, made.Samples) { Loops = true };
        still.CopyFrom(made);
        var swung = Applied(still, Swing(new MotionSwing(2, 90, 20, Follow: 0), Tail) with { End = 168 });
        MotionTransform[] Model(MotionClip clip) => MotionEvaluator.ModelSpace(curled, Enumerable.Range(0, clip.Bones).Select(b => clip.Get(21, b)).ToArray());
        var (rest, peak) = (Model(still), Model(swung));
        var turned = Degrees(rest[index[E]].Rotation, peak[index[E]].Rotation);
        Vector3 Axis(string bone)
        {
            var turn = peak[index[bone]].Rotation * Quaternion.Inverse(rest[index[bone]].Rotation);
            return Vector3.Normalize(new Vector3(turn.X, turn.Y, turn.Z) * MathF.Sign(turn.W));
        }
        var apart = Tail.Max(bone => MathF.Acos(Math.Clamp(Vector3.Dot(Axis(bone), Axis(A)), -1, 1)) * 180 / MathF.PI);
        check(MathF.Abs(turned - 20) < .1f && apart < .5f,
            $"a tail that hangs down and curls back up swings all one way: its end turns Tilt ({turned:0.#} of 20 degrees), every bone about one axis ({apart:0.#} degrees apart)");
    }

    // The user's idle (2026-11-30) tilts the hips under the tail by up to 25 degrees. The lean axes were read against the floor, so
    // up and down on a tail pointing back leaked 33 degrees sideways. The direction now rides with the bone the chain hangs from.
    private static void Carried(Action<bool, string> check)
    {
        var rig = Rig();
        var hips = Index(Hips);
        var poses = Enumerable.Range(0, 169).Select(i =>
        {
            var pose = rig.Bones.Select(bone => bone.Reference).ToArray();
            var phase = 2 * MathF.PI * i / 168;
            var sway = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .35f * MathF.Cos(phase)) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, .44f * MathF.Sin(phase));
            pose[hips] = pose[hips] with { Rotation = sway };
            return pose;
        }).ToArray();
        var made = MotionClip.FromPoses(rig, 168f / TimelineDocument.Fps, poses);
        var swaying = new MotionClip(rig, made.Duration, made.Samples) { Loops = true };
        swaying.CopyFrom(made);
        // The tail's whole length as the hips see it: at rest it points straight back (-Z).
        Vector3 Seen(MotionClip clip, int i) =>
            Vector3.Normalize(Vector3.Transform(Tip(clip, i, 4) - Head(clip, i, 0), Quaternion.Inverse(Models(clip, i)[hips].Rotation)));
        var bob = Applied(swaying, Swing(new MotionSwing(3, 90, 40, Follow: .5f), Tail) with { End = 168 });
        var sideways = Enumerable.Range(0, 169).Max(i => MathF.Abs(MathF.Asin(Seen(bob, i).X))) * 180 / MathF.PI;
        var bobbed = Enumerable.Range(0, 169).Max(i => MathF.Abs(MathF.Asin(Seen(bob, i).Y))) * 180 / MathF.PI;
        check(sideways < .5f && bobbed > 15, $"on swaying hips a tail swung up and down stays in their up and down ({sideways:0.##} degrees sideways, {bobbed:0.#} up or down)");
        var wag = Applied(swaying, Swing(new MotionSwing(3, 0, 40, Follow: .5f), Tail) with { End = 168 });
        var lifted = Enumerable.Range(0, 169).Max(i => MathF.Abs(MathF.Asin(Seen(wag, i).Y))) * 180 / MathF.PI;
        var wagged = Enumerable.Range(0, 169).Max(i => MathF.Abs(MathF.Asin(Seen(wag, i).X))) * 180 / MathF.PI;
        check(lifted < .5f && wagged > 15, $"on swaying hips a tail swung side to side stays level with them ({lifted:0.##} degrees up or down, {wagged:0.#} sideways)");
    }

    private static void Axes(Action<bool, string> check)
    {
        var loop = Clip(169, 168, loops: true);
        var restTip = Tip(loop, 0, 4);
        var side = Applied(loop, Swing(new MotionSwing(2, 0, 20, Follow: .5f), Tail) with { End = 168 });
        var lift = Enumerable.Range(0, 169).Max(i => MathF.Abs(Tip(side, i, 4).Y - restTip.Y));
        check(lift < 1e-3f && Enumerable.Range(0, 169).Max(i => Tip(side, i, 4).X) > .05f,
            $"a tail pointing back wags side to side at Direction 0 without rolling ({lift * 1000:0.###} mm up or down at most)");
        var bob = Applied(loop, Swing(new MotionSwing(2, 90, 20, Follow: .5f), Tail) with { End = 168 });
        var sway = Enumerable.Range(0, 169).Max(i => MathF.Abs(Tip(bob, i, 4).X));
        check(sway < 1e-4f && Enumerable.Range(0, 169).Max(i => MathF.Abs(Tip(bob, i, 4).Y - restTip.Y)) > .01f,
            $"a tail pointing along the direction bobs up and down ({sway * 1000:0.###} mm sideways)");
        // An arm held out to the side swung front to back: its hand goes forward, the way the direction points, and a little in along its arc.
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var still = BodyClip(body);
        var arm = Applied(still, Swing(new MotionSwing(1, 90, 20, Follow: 0, TwinsOpposite: false), "j_ude_a_l", "j_ude_b_l") with { End = 60 });
        var forward = Models(arm, 15)[index["j_te_l"]].Position - Models(still, 15)[index["j_te_l"]].Position;
        check(forward.Z > .05f && MathF.Abs(forward.X) < forward.Z / 2 && MathF.Abs(forward.Y) < 1e-4f,
            $"an arm held out swings forward first at Direction 90, level ({forward.Z * 100:0.#} cm forward, {forward.X * 100:0.#} cm in)");
    }

    private static void Seam(Action<bool, string> check)
    {
        var loop = Clip(169, 168, loops: true);
        var swung = Applied(loop, Swing(new MotionSwing(3, 30, 25, 10, .7f, .5f), Tail) with { End = 168 });
        var seam = Tail.Max(bone => Degrees(swung.Get(0, Index(bone)).Rotation, swung.Get(168, Index(bone)).Rotation));
        // Across the seam the speed changes no more than it does from any frame to the next.
        float Step(string bone, int i) => Degrees(swung.Get(i, Index(bone)).Rotation, swung.Get(i + 1, Index(bone)).Rotation);
        var across = Tail.Max(bone => MathF.Abs(Step(bone, 167) - Step(bone, 0)));
        var within = Tail.Max(bone => Enumerable.Range(0, 166).Max(i => MathF.Abs(Step(bone, i) - Step(bone, i + 1))));
        check(seam < 1e-3f && across <= within + 1e-3f,
            $"a swing round a loop meets itself at the seam ({seam:0.####} degrees apart, its speed changing {across:0.###} degrees a frame there, {within:0.###} at most elsewhere)");
    }

    private static void Ends(Action<bool, string> check)
    {
        var still = Clip(121, 120);
        foreach (var (start, end) in new[] { (0, 120), (20, 100) })
        {
            var swung = Applied(still, Swing(new MotionSwing(1, 0, 20, Follow: .5f), Tail) with { Start = start, End = end });
            float Off(int i) => Tail.Max(bone => Degrees(swung.Get(i, Index(bone)).Rotation, still.Get(i, Index(bone)).Rotation));
            var firstStep = Tail.Max(bone => Degrees(swung.Get(start + 1, Index(bone)).Rotation, swung.Get(start, Index(bone)).Rotation));
            var lastStep = Tail.Max(bone => Degrees(swung.Get(end, Index(bone)).Rotation, swung.Get(end - 1, Index(bone)).Rotation));
            var tip = Enumerable.Range(start, end - start + 1).Max(i => MathF.Abs(Side(swung, i, 4)));
            check(Off(start) < 1e-4f && Off(end) < 1e-4f && firstStep < .1f && lastStep < .1f && tip > 15,
                $"a swing from {start} to {end} that doesn't wrap starts and ends at rest without a snap ({firstStep:0.###} and {lastStep:0.###} degrees in its first and last frames) and still swings fully ({tip:0.#} of 20 degrees at Follow 50%)");
        }
        var top = Applied(still, Swing(new MotionSwing(1, 0, 20, Follow: 1), Tail) with { End = 120 });
        var topDone = Enumerable.Range(0, 121).Last(i => MathF.Abs(Side(top, i, 0)) > 1e-3f);
        check(topDone < 100 && MathF.Abs(Side(top, 110, 4)) > 1, $"the top of a trailing tail finishes first and its end after it (top still from {topDone})");
    }

    private static void Twist(Action<bool, string> check)
    {
        var loop = Clip(169, 168, loops: true);
        var twisted = Applied(loop, Swing(new MotionSwing(2, 0, 0, 20, 0), Tail) with { End = 168 });
        var moved = Enumerable.Range(0, 169).Max(i => Vector3.Distance(Tip(twisted, i, 4), Tip(loop, i, 4)));
        var turned = Enumerable.Range(0, 169).Max(i => Degrees(Models(twisted, i)[Index(E)].Rotation, Models(loop, i)[Index(E)].Rotation));
        check(moved < 1e-4f && MathF.Abs(turned - 20) < .1f, $"Twist turns the tail about its own length: its end stays put ({moved * 1000:0.###} mm) and turns {turned:0.#} degrees");
    }

    private static void Twins(Action<bool, string> check)
    {
        // Both upper arms swung front to back: with Twins opposite the right arm swings the other way.
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var still = BodyClip(body);
        float Forward(MotionClip clip, int sample, string bone) => Models(clip, sample)[index[bone]].Position.Z - Models(still, sample)[index[bone]].Position.Z;
        var layer = Swing(new MotionSwing(1, 90, 15, Follow: 0), "j_ude_a_l", "j_ude_a_r");
        var together = Applied(still, layer with { Swing = layer.Swing! with { TwinsOpposite = false } });
        var opposite = Applied(still, layer);
        check(Forward(together, 15, "j_te_l") * Forward(together, 15, "j_te_r") > 0 && Forward(opposite, 15, "j_te_l") * Forward(opposite, 15, "j_te_r") < 0 &&
              MathF.Abs(Forward(opposite, 15, "j_te_l")) > .02f,
            "a swing on twins swings them together, or opposite with Twins opposite");
    }

    private static void Pose(Action<bool, string> check)
    {
        var rig = Rig();
        var still = Clip(61, 60);
        var layer = Swing(new MotionSwing(Tilt: 20), Tail);
        var baked = Applied(still, layer);
        var local = Enumerable.Range(0, still.Bones).Select(b => still.Get(25, b)).ToArray();
        var at = MotionEvaluator.ApplyAt(rig, local, [layer], 25, 0, 60);
        check(Enumerable.Range(0, still.Bones).All(b => Degrees(at[b].Rotation, baked.Get(25, b).Rotation) < 1e-3f) && !BonePosing.TakesWholeClip([layer]),
            "one pose has the swing as the bake does, so the Bones window and Live show it");
        check(BonePosing.StateText(BoneState.Changed, layer) == "This layer swings this bone." && MotionPaths.KeyFrames(layer, A, 0).Count == 0,
            "a swing's bones show as changed, never keyed");
        var doc = new TimelineDocument(100, 100, null, [], 1) { Motion = [layer] };
        check(MotionEdits.Find(MotionEdits.SetBones(doc, "m1", ["n_root", "n_hara", A]), "m1")!.Bones.SequenceEqual(["n_root", "n_hara", A]),
            "a swing may take the root and the body");
        check(MotionEvaluator.Active(Swing(new MotionSwing(Tilt: 20), Tail)) && !MotionEvaluator.Active(Swing(new MotionSwing(Tilt: 20), Tail) with { Components = PoseComponents.Position }) &&
              !MotionEvaluator.Active(Swing(new MotionSwing(Tilt: 0, Twist: 0), Tail)) && MotionEvaluator.Active(Swing(new MotionSwing(Tilt: 0, Twist: 5), Tail)),
            "a swing turns: without Turn, or without Tilt and Twist, it does nothing");
    }

    private static void Physics(Action<bool, string> check)
    {
        static PhybNode Node(string bone) => new() { Bone = PhybName.From(bone) };
        var file = new PhybFile { Simulators = [new PhybSimulator { Chains = [new PhybChain { Nodes = [Node(B), Node(C), Node("")] }] }] };
        var bones = PhysicsDrivenBones.From([file]);
        check(bones.SetEquals([B, C]), "physics bones are every bone a chain names, its boneless tip left out");
        check(PhysicsDrivenBones.From([]).IsEmpty && PhysicsDrivenBones.From([new PhybFile(), file, file]).Count == 2, "no file names none, and each bone counts once");
        var skipped = new List<string>();
        var mixed = PhysicsDrivenBones.FromBytes([("a.phyb", file.ToBytes()), ("b.phyb", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16])],
            (path, _) => skipped.Add(path));
        check(mixed.SetEquals([B, C]) && skipped.SequenceEqual(["b.phyb"]), "a physics file that can't be parsed leaves only its own bones out");
        const string game = "chara/human/c0801/skeleton/hair/h0001/phy_c0801h0001.phyb";
        var vanilla = PhysicsDrivenBones.Source(game, game.Replace('/', '\\'));
        check(vanilla == game && AnimationDependencies.SafeGamePath(vanilla), "a file no mod replaces is read from its game path, whose backslashes Penumbra adds are turned back");
        check(PhysicsDrivenBones.Source(null, game.Replace('/', '\\')) == game, "without a game path the actual one is read with forward slashes");
        const string modded = @"C:\Mods\Test\phy_c0801b0001.phyb";
        check(PhysicsDrivenBones.Source(game, modded) == modded, "a mod's file is read from disk as the tree has it");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-swing-tail-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/resident/idle.pap", "idle.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "idle", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var settings = new MotionSwing(3, 45, 20, 5, .7f, .25f, false, SwingHolds.FootL | SwingHolds.HandR);
            var swung = Swing(settings, A, B) with { Weights = [new MotionWeight(10, .5f)] };
            var offset = new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(true, 0, null, [swung, offset]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 2 && MotionEdits.Same(loaded[0], swung) && loaded[0].Swing == settings && MotionEdits.Same(loaded[1], offset),
                "a journal keeps a swing's settings and holds");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var motion = json["Request"]!["Timeline"]!["Motion"]!;
            var saved = motion[0]!["Swing"]!.AsObject();
            check(saved["Holds"]!.GetValue<int>() == (int)(SwingHolds.FootL | SwingHolds.HandR) &&
                  saved.Select(pair => pair.Key).SequenceEqual(["Count", "Direction", "Tilt", "Twist", "Follow", "Shape", "TwinsOpposite", "Holds"]),
                "a journal stores a swing's settings by name and its holds as a number");

            // The user's tail as saved before Follow: a follow-through with a leftover Twist it never applied.
            motion[0]!["Swing"] = JsonNode.Parse("""
                {"Count":2,"Direction":0,"Tilt":20,"Twist":51,"Slide":0,"Delay":0,"Shape":0,"TwinsOpposite":true,"Spread":true,
                 "FollowThrough":true,"Stiffness":0.05,"Bounce":0.25,"Hang":0.2,"Holds":1}
                """);
            File.WriteAllText(path, json.ToJsonString());
            var followed = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0].Swing;
            check(followed == new MotionSwing(2, 0, 20, 0, .4f, 0, true, SwingHolds.FootL),
                "a follow-through saved before Follow loads with the default Follow and without its leftover Twist");
            // A plain swing saved before Follow: its Delay in frames becomes Follow; Slide and Spread are gone.
            motion[0]!["Swing"] = JsonNode.Parse("""{"Count":3,"Direction":90,"Tilt":12,"Twist":7,"Slide":0.05,"Delay":6,"Shape":0.5,"TwinsOpposite":false,"Spread":false}""");
            File.WriteAllText(path, json.ToJsonString());
            var plain = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0].Swing;
            check(plain == new MotionSwing(3, 90, 12, 7, .4f, .5f, false), "a plain swing saved before Follow loads its Delay of 6 frames as Follow 40%");
            motion[0]!["Swing"] = JsonNode.Parse("""{"Count":3,"Direction":45,"Tilt":20}""");
            File.WriteAllText(path, json.ToJsonString());
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0].Swing == new MotionSwing(3, 45, 20, Follow: .2f),
                "a swing saved before Delay loads with the old default Delay of 3 frames, as Follow 20%");

            // A sway layer, a kind since folded into the swing, as journals saved it: kind 15 with its Sway settings.
            motion[0]!["Kind"] = 15;
            motion[0]!.AsObject().Remove("Swing");
            motion[0]!.AsObject()["Sway"] = new JsonObject { ["Count"] = 2, ["Angle"] = 15 };
            File.WriteAllText(path, json.ToJsonString());
            var swayed = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(swayed.Length == 1 && MotionEdits.Same(swayed[0], offset), "a journal with a removed sway layer opens with its other layers");

            // A spring layer, removed before it: kind 13 with its Spring settings.
            motion[0]!["Kind"] = 13;
            motion[0]!.AsObject().Remove("Sway");
            motion[0]!.AsObject()["Spring"] = new JsonObject { ["Lag"] = 4, ["Bounce"] = .3 };
            File.WriteAllText(path, json.ToJsonString());
            var sprung = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(sprung.Length == 1 && MotionEdits.Same(sprung[0], offset), "a journal with a removed spring layer opens with its other layers");
        }
        finally { Directory.Delete(temp, true); }
        var a = Swing(new MotionSwing(), A);
        var kept = new TimelineDocument(100, 100, null, [], 1)
        {
            Motion = [a with { Key = "m2", Kind = (MotionLayerKind)13, Swing = null }, a with { Key = "m3", Kind = (MotionLayerKind)15, Swing = null }, a],
        };
        check(kept.Motion is [{ Kind: MotionLayerKind.Swing }] && MotionLayerKinds.IsRemoved((MotionLayerKind)15) && !MotionLayerKinds.IsRemoved(MotionLayerKind.Balance),
            "an autosave with removed spring and sway layers opens with its other layers");
        check(MotionEdits.Same(a, a with { Swing = new MotionSwing() }) && !MotionEdits.Same(a, a with { Swing = new MotionSwing(Follow: .5f) }) &&
              !MotionEdits.Same(a, a with { Swing = new MotionSwing(Holds: SwingHolds.FootR) }) && !MotionEdits.Same(a, a with { Swing = null }),
            "layers differ by their swing's Follow and holds");
    }

    /// <summary>
    /// The hips swung front to back with both feet held, on a whole body: the hips turn, the feet stay where the motion has them and the
    /// legs bend, and the back, beside the hips, is left alone; through the bake and one pose alike. Without holds the feet move.
    /// </summary>
    private static void Holds(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var still = BodyClip(body);
        var feet = SwingHolds.FootL | SwingHolds.FootR;
        var scripted = Swing(new MotionSwing(Count: 1, Direction: 90, Tilt: 8, Holds: feet), Hips);
        float Drift(MotionClip clip, int sample, string bone) => Vector3.Distance(Models(clip, sample)[index[bone]].Position, Models(still, sample)[index[bone]].Position);
        float Turned(MotionClip clip, int sample, string bone) => Degrees(Models(clip, sample)[index[bone]].Rotation, Models(still, sample)[index[bone]].Rotation);
        float MostDrift(MotionClip clip) => Enumerable.Range(0, clip.Samples).Max(i => Math.Max(Drift(clip, i, PinChains.FootL), Drift(clip, i, PinChains.FootR)));
        float MostTurn(MotionClip clip) => Enumerable.Range(0, clip.Samples).Max(i => Turned(clip, i, Hips));

        check(MotionSwings.Anchors(body, scripted, index).Select(anchor => anchor.Bone).SequenceEqual([index[PinChains.FootL], index[PinChains.FootR]]) &&
              MotionSwings.Anchors(body, scripted with { Swing = scripted.Swing! with { Holds = SwingHolds.All } }, index).Length == 2 &&
              MotionSwings.Anchors(body, scripted with { Swing = scripted.Swing! with { Holds = SwingHolds.None } }, index).IsEmpty,
            "a hip swing holds the feet it ticks; the hands, beside the hips, don't move and hold nothing");

        var held = Applied(still, scripted);
        var free = Applied(still, scripted with { Swing = scripted.Swing! with { Holds = SwingHolds.None } });
        var (heldDrift, heldTurn, freeDrift) = (MostDrift(held), MostTurn(held), MostDrift(free));
        var back = Enumerable.Range(0, held.Samples).Max(i => Math.Max(Drift(held, i, "j_sebo_a"), Turned(held, i, "j_sebo_a")));
        check(heldDrift < 1e-3f && heldTurn > 5 && back < 1e-4f,
            $"a hip swing holding both feet keeps them in place ({heldDrift * 1000:0.###} mm at most) while the hips turn ({heldTurn:0.#} degrees) and the back stays");
        check(freeDrift > .01f, $"without holds the hips' swing carries the feet ({freeDrift * 100:0.#} cm)");

        var local = Enumerable.Range(0, still.Bones).Select(b => still.Get(15, b)).ToArray();
        var at = MotionEvaluator.ApplyAt(body, local, [scripted], still.Frame(15), 0, 60);
        var atModel = MotionEvaluator.ModelSpace(body, at);
        var stillModel = Models(still, 15);
        check(Vector3.Distance(atModel[index[PinChains.FootL]].Position, stillModel[index[PinChains.FootL]].Position) < 1e-3f &&
              Vector3.Distance(atModel[index[PinChains.FootR]].Position, stillModel[index[PinChains.FootR]].Position) < 1e-3f &&
              Degrees(atModel[index[Hips]].Rotation, stillModel[index[Hips]].Rotation) > 5 &&
              Enumerable.Range(0, still.Bones).All(b => Degrees(at[b].Rotation, held.Get(15, b).Rotation) < .01f),
            "one pose holds the feet as the bake does");
        var animated = MotionSymmetry.Animated(body, [0], [scripted], 1);
        check(animated != null && animated.Contains(index["j_asi_b_l"]) && animated.Contains(index["j_asi_a_r"]),
            "a symmetry after a swing counts the legs its holds bend as moving");
    }

    /// <summary>The test rig: the root, the body, the hips and a five-bone tail pointing back from them, level.</summary>
    private static SkeletonDescription Rig() => new("tail-rig", "tail-rig-fingerprint",
    [
        new SkeletonBone("n_root", -1, 0, T(Vector3.Zero)),
        new SkeletonBone("n_hara", 0, 0, T(new Vector3(0, 1, 0))),
        new SkeletonBone(Hips, 1, 0, T(Vector3.Zero)),
        new SkeletonBone(A, 2, 0, T(new Vector3(0, 0, -Segment))),
        new SkeletonBone(B, 3, 0, T(new Vector3(0, 0, -Segment))),
        new SkeletonBone(C, 4, 0, T(new Vector3(0, 0, -Segment))),
        new SkeletonBone(D, 5, 0, T(new Vector3(0, 0, -Segment))),
        new SkeletonBone(E, 6, 0, T(new Vector3(0, 0, -Segment))),
    ], [], [], []);

    /// <summary>The rig at rest over <paramref name="frames"/> frames.</summary>
    private static MotionClip Clip(int samples, float frames, bool loops = false)
    {
        var poses = Enumerable.Range(0, samples).Select(_ => Rig().Bones.Select(bone => bone.Reference).ToArray()).ToArray();
        var made = MotionClip.FromPoses(Rig(), frames / TimelineDocument.Fps, poses);
        var clip = new MotionClip(Rig(), made.Duration, made.Samples) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    /// <summary><paramref name="body"/> at rest over 60 frames.</summary>
    private static MotionClip BodyClip(SkeletonDescription body)
    {
        var made = MotionClip.FromPoses(body, 60f / TimelineDocument.Fps, [.. Enumerable.Range(0, 61).Select(_ => body.Bones.Select(bone => bone.Reference).ToArray())]);
        var clip = new MotionClip(body, made.Duration, made.Samples);
        clip.CopyFrom(made);
        return clip;
    }

    private static MotionClip Applied(MotionClip source, params MotionLayer[] layers)
    {
        var clip = source.Clone();
        MotionEvaluator.Apply(clip, layers.Select((layer, i) => layer with { Key = "m" + (i + 1) }).ToArray());
        return clip;
    }

    private static int Index(string bone) => MotionEvaluator.Index(Rig())[bone];

    private static MotionTransform[] Models(MotionClip clip, int sample) =>
        MotionEvaluator.ModelSpace(clip.Skeleton, Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b)).ToArray());

    /// <summary>Where tail segment <paramref name="k"/> (0 the top) ends at <paramref name="sample"/>: the next bone, or past the last as far as the segments are long.</summary>
    private static Vector3 Tip(MotionClip clip, int sample, int k)
    {
        var model = Models(clip, sample);
        if (k < Tail.Length - 1)
            return model[Index(Tail[k + 1])].Position;
        var last = model[Index(Tail[k])];
        return last.Position + Vector3.Transform(new Vector3(0, 0, -Segment), last.Rotation);
    }

    private static Vector3 Head(MotionClip clip, int sample, int k) => Models(clip, sample)[Index(Tail[k])].Position;

    /// <summary>How far tail segment <paramref name="k"/> leans toward the character's left (+X) at <paramref name="sample"/>, in degrees.</summary>
    private static float Side(MotionClip clip, int sample, int k) =>
        MathF.Asin(Math.Clamp(Vector3.Normalize(Tip(clip, sample, k) - Head(clip, sample, k)).X, -1, 1)) * 180 / MathF.PI;

    /// <summary>How far tail joint <paramref name="k"/> bends toward the left at <paramref name="sample"/>: its segment's lean less the one above's.</summary>
    private static float Bend(MotionClip clip, int sample, int k) => Side(clip, sample, k) - (k > 0 ? Side(clip, sample, k - 1) : 0);

    private static float Length(MotionClip clip, int sample, int k) => Vector3.Distance(Tip(clip, sample, k), Head(clip, sample, k));

    /// <summary>The angle between two turns in degrees, read from the turn's vector part so small angles stay precise.</summary>
    private static float Degrees(Quaternion a, Quaternion b)
    {
        var turn = Quaternion.Inverse(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        return 2 * MathF.Atan2(new Vector3(turn.X, turn.Y, turn.Z).Length(), MathF.Abs(turn.W)) * 180 / MathF.PI;
    }

    private static MotionLayer Swing(MotionSwing swing, params string[] bones) =>
        new("m1", MotionLayerKind.Swing, "Swing 1", 0, 60, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Smooth, Bones: [.. bones], Swing: swing);

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);
}
