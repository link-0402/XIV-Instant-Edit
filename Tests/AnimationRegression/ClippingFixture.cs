using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Physics;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>Fix clipping: capturing a measured body into a layer's saved body, its parts, thinning, bones and weights.</summary>
internal static class ClippingFixture
{
    private static readonly HashSet<string> Driven = new(StringComparer.Ordinal) { "j_sk_f_a_l" };

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Parts(check);
        Thinning(check);
        Capture(check);
        LeavingOut(check);
        Parents(check);
        Shaping(check);
        PosedShaping(check);
        Posing(check);
        Blending(check);
        Surface(check);
        Arm(check);
        Fixing(check);
        Fixing2(check);
        ElbowHelper(check);
        HingeKept(check);
        Timing();
    }

    /// <summary>A whole pass on a clip whose forearms are pure hinges: the swings that clear a forearm keep the elbow a hinge (user ruling 2026-12-09).</summary>
    private static void HingeKept(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var body = Human();
        var rig = ClipRig.For(skeleton, body)!;
        Vector3 Angles(MotionClip clip, int i) => JointLimits.Angles(skeleton.Bones[TurnIkFixture.ForearmL].Reference.Rotation, clip.Get(i, TurnIkFixture.ForearmL).Rotation);

        // A well bent forearm through the torso, the hand outside.
        var through = ClipOf(skeleton, 6, i => Crossed(skeleton, .003f * i));
        var fixedClip = Fixed(through, Fixer(body, ClipChecks.All, 6));
        var source = Enumerable.Range(0, 6).Max(i => MathF.Max(MathF.Abs(Angles(through, i).X), MathF.Abs(Angles(through, i).Y)));
        var changed = Changed(through, fixedClip);
        var off = changed.Count == 0 ? 0 : changed.Max(i => MathF.Max(MathF.Abs(Angles(fixedClip, i).X), MathF.Abs(Angles(fixedClip, i).Y)));
        var (before, after) = (Enumerable.Range(0, 6).Select(i => Depth(rig, through, i, ClipPart.ForearmL)).ToArray(),
            Enumerable.Range(0, 6).Select(i => Depth(rig, fixedClip, i, ClipPart.ForearmL)).ToArray());
        var swung = Enumerable.Range(0, 6).Select(i => Swung(Model(through, i), Model(fixedClip, i), Wrist(through, i, true))).ToArray();
        check(source < .01f && changed.Count == 6 && off < .01f && Enumerable.Range(0, 6).All(i => after[i] < before[i]),
            $"a pass on pure-hinge forearms keeps them hinges (twist and side swing at most {off:0.0000}°, {source:0.0000}° before) and still lessens the touch " +
            $"({string.Join(", ", before.Select(Mm))} to {string.Join(", ", after.Select(Mm))} mm; swung " +
            $"{string.Join(", ", swung.Select(angle => angle.ToString("0.0", Invariant)))}°)");

        // A forearm bent 20° touching a ball beside it at samples 6 to 8, too deep for the little its bend lets it swing; the samples
        // round it bent 60° and clear. The swing eased onto them is the contact's own in degrees, not more because they are bent more.
        var plain = ClipOf(skeleton, 15, i => Straightish(skeleton, true, i is >= 6 and <= 8 ? 20 : 60, 0).Local);
        var contact = Straightish(skeleton, true, 20, 0).Model;
        var (elbowAt, wristAt) = (contact[TurnIkFixture.ForearmL].Position, contact[TurnIkFixture.HandL].Position);
        var aside = Vector3.Normalize(Vector3.Cross(elbowAt - contact[TurnIkFixture.UpperArmL].Position, wristAt - elbowAt));
        const float ballRadius = .04f, inside = .006f;
        var (ballAt, ballNormals) = Ball((elbowAt + wristAt) / 2 + aside * (.025f + ballRadius - inside), ballRadius, 600);
        var walled = body with
        {
            Points = ClipBody.Pack([.. ClipBodies.Points(body), .. ballAt.Select((at, i) =>
                new ClipPoint(at, ballNormals[i], ClipPart.Body, ClipBodies.Points(body)[0].B0, 0, 0, 0, 255, 0, 0, 0))]),
        };
        var walledRig = ClipRig.For(skeleton, walled)!;
        var eased = Fixed(plain, Fixer(walled, ClipChecks.Forearms, 15));
        float Upper(int i) => TurnIkFixture.Degrees(eased.Get(i, TurnIkFixture.UpperArmL).Rotation, plain.Get(i, TurnIkFixture.UpperArmL).Rotation);
        var (own, given) = (new[] { 6, 7, 8 }.Max(Upper), Enumerable.Range(0, 15).Where(i => i is < 6 or > 8).Max(Upper));
        check(Depth(walledRig, plain, 7, ClipPart.ForearmL) > .004f && own > .5f && given <= own + .5f,
            $"a swing eased from a slightly bent elbow onto well bent ones turns them no further than it turned the contact (contact {own:0.0}°, " +
            $"neighbours at most {given:0.0}°; {Mm(Depth(walledRig, plain, 7, ClipPart.ForearmL))} mm in, after {Mm(Depth(walledRig, eased, 7, ClipPart.ForearmL))} mm)");
    }

    /// <summary>A corrected sample turns the elbow helper with its forearm: halfway between the upper arm and the forearm before, halfway after.</summary>
    private static void ElbowHelper(Action<bool, string> check)
    {
        // The body with the left elbow helper on its forearm, after its own bones.
        var plain = TurnIkFixture.Body();
        var helper = plain.Bones.Length;
        var skeleton = plain with
        {
            Bones = plain.Bones.Add(new SkeletonBone("n_hhiji_l", TurnIkFixture.ForearmL, 0,
                new BoneTransform(Vector3.Zero, TurnIkFixture.Q(Vector3.UnitZ, 6.3f), Vector3.One))),
        };
        var (forearmRest, helperRest) = (skeleton.Bones[TurnIkFixture.ForearmL].Reference.Rotation, skeleton.Bones[helper].Reference.Rotation);
        Quaternion Halfway(Quaternion forearm) => Quaternion.Normalize(
            Quaternion.Slerp(Quaternion.Identity, Quaternion.Inverse(Quaternion.Inverse(forearmRest) * forearm), .5f) * helperRest);
        MotionTransform[] Seated(MotionTransform[] pose)
        {
            pose[helper] = pose[helper] with { Rotation = Halfway(pose[TurnIkFixture.ForearmL].Rotation) };
            return pose;
        }

        // A palm 4 cm into the torso, sliding up: the push shortens the arm's reach, so the elbow bends.
        var deep = ClipOf(skeleton, 8, i => Seated(Reaching(skeleton, (true, IntoChest(.04f, y: 1.36f + .005f * i), IntoBody))));
        var deepFixed = Fixed(deep, Fixer(Human(), ClipChecks.Hands, 8));
        var forearmTurned = Enumerable.Range(0, 8).Max(i => TurnIkFixture.Degrees(deepFixed.Get(i, TurnIkFixture.ForearmL).Rotation, deep.Get(i, TurnIkFixture.ForearmL).Rotation));
        var fromHalfway = Enumerable.Range(0, 8).Max(i => TurnIkFixture.Degrees(deepFixed.Get(i, helper).Rotation, Halfway(deepFixed.Get(i, TurnIkFixture.ForearmL).Rotation)));
        check(forearmTurned > .1f && fromHalfway < .05f,
            $"a pushed hand's elbow helper stays halfway between the upper arm and the forearm ({fromHalfway:0.000}° off, forearm turned up to {forearmTurned:0.0}°)");
    }

    private static void Parts(Action<bool, string> check)
    {
        var parentOf = Skeleton().ParentOf;
        check(ClipCapture.PartOf("j_te_l", parentOf) == ClipPart.PalmL && ClipCapture.PartOf("n_hte_l", parentOf) == ClipPart.PalmL,
            "a hand and its wrist helper are the palm");
        check(ClipCapture.PartOf("j_hito_b_l", parentOf) == null && ClipCapture.PartOf("iv_hito_x_l", parentOf) == null,
            "a finger, and a body mod's bone under one, is left out");
        check(ClipCapture.PartOf("j_ude_b_r", parentOf) == ClipPart.ForearmR && ClipCapture.PartOf("n_hhiji_r", parentOf) == ClipPart.ForearmR,
            "a forearm and its elbow helper are the forearm");
        check(ClipCapture.PartOf("j_ude_a_l", parentOf) == ClipPart.UpperL, "an upper arm is the upper arm");
        check(ClipCapture.PartOf("j_sebo_c", parentOf) == ClipPart.Body && ClipCapture.PartOf("j_kosi", parentOf) == ClipPart.Body &&
              ClipCapture.PartOf("j_sako_l", parentOf) == ClipPart.Body && ClipCapture.PartOf("j_unknown", parentOf) == ClipPart.Body,
            "the spine, the hips, a clavicle and a bone the skeleton is missing are the body");
        check(ClipCapture.PartOf("iv_te_twist_l", parentOf) == ClipPart.PalmL, "a body mod's bone counts by its nearest arm ancestor");
        check(ClipCapture.PartOf("x_a", bone => bone == "x_a" ? "x_b" : "x_a") == ClipPart.Body, "parents that go round end as the body");
    }

    private static void Thinning(Action<bool, string> check)
    {
        var skeleton = Skeleton();
        var pose = Pose(skeleton);
        var random = new Random(17);
        float Inside() => .002f + .01f * random.NextSingle();
        var cube = Enumerable.Range(0, 1000).Select(_ => P(new Vector3(Inside(), Inside(), Inside()), ("j_sebo_c", 1))).ToArray();
        var thinned = Captured(Made(["j_sebo_c"], pose, cube), skeleton);
        check(thinned.Length == 1 && thinned[0].Position == cube[0].At, "1,000 body points inside one voxel capture as the first of them");

        var grid = Enumerable.Range(0, 125).Select(i => P(new Vector3(i % 5, i / 5 % 5, i / 25) * .02f - new Vector3(.05f), ("j_sebo_c", 1))).ToArray();
        check(Captured(Made(["j_sebo_c"], pose, grid), skeleton).Length == 125, "body points 2 cm apart all stay");
        check(Captured(Made(["j_sebo_c"], pose, P(new Vector3(-.005f, 1, 0), ("j_sebo_c", 1)), P(new Vector3(.005f, 1, 0), ("j_sebo_c", 1))), skeleton).Length == 2,
            "voxels line up with the origin: points either side of it stay apart");

        var palm = Enumerable.Range(0, 5).Select(i => P(new Vector3(-.4f + .012f * i, 1.3f, 0), ("j_te_l", 1))).ToArray();
        check(Captured(Made(["j_te_l"], pose, palm), skeleton).Length == 5, "palm points 1.2 cm apart all stay, on the arms' finer voxels");
        check(Captured(Made(["j_sebo_c", "j_te_l"], pose, P(new Vector3(.001f), ("j_sebo_c", 1)), P(new Vector3(.002f), ("j_te_l", 1))), skeleton).Length == 2,
            "a body point and a palm point in one voxel both stay");
    }

    private static void Capture(Action<bool, string> check)
    {
        var skeleton = Skeleton();
        var pose = Pose(skeleton);
        // A finger and the skirt come first, so an index into the measured bones isn't one into the body's.
        string[] bones = ["j_hito_b_l", "j_sk_f_a_l", "j_missing", "j_sebo_c", "j_te_l", "iv_te_twist_l", "j_ude_b_l", "j_kosi"];
        var body = Made(bones, pose,
            P(new Vector3(-.6f, 1.3f, 0), ("j_hito_b_l", 1)),
            P(new Vector3(0, .9f, .1f), ("j_sk_f_a_l", .7f), ("j_kosi", .3f)),
            P(new Vector3(0, 1.3f, .2f), ("j_sebo_c", 1)),
            P(new Vector3(-.5f, 1.3f, .3f), ("j_te_l", .25f), ("iv_te_twist_l", .25f), ("j_ude_b_l", .25f), ("j_sebo_c", .25f)),
            P(new Vector3(-.5f, 1.3f, .4f), ("iv_te_twist_l", .4f), ("j_te_l", .3f)),
            P(new Vector3(0, .9f, .5f), ("j_kosi", .6f), ("j_sk_f_a_l", .4f)),
            P(new Vector3(0, .9f, .6f), ("j_kosi", .6f), ("j_missing", .4f)),
            P(new Vector3(0, .9f, .7f), ("j_missing", .6f), ("j_kosi", .4f)));
        var plus = new Dictionary<string, PhysicsPlusBone>(StringComparer.Ordinal)
        {
            ["j_mune_l"] = new(new Vector3(0, .01f, 0), Vector3.Zero, new Vector3(1.1f), Vector3.One, false, false, false, true),
        };
        var bust = new Vector3(1.05f, 1.02f, 1);
        var captured = ClipCapture.From(body, skeleton, plus, bust, Driven);
        var points = ClipBodies.Points(captured);
        string Name(ushort bone) => captured.Bones[bone].Name;

        check(points.Length == 6 && points.Select(p => p.Part).SequenceEqual([ClipPart.Body, ClipPart.PalmL, ClipPart.PalmL, ClipPart.Body, ClipPart.Body, ClipPart.Body]) &&
              points.Select(p => p.Position).SequenceEqual(body.Points[2..]) && points.Select(p => p.Normal).SequenceEqual(body.Normals[2..]),
            "a finger's point and one whose heaviest bone is physics-driven are left out; the rest keep their place, normal and part");
        check(Name(points[0].B0) == "j_sebo_c" && Name(points[3].B0) == "j_kosi" && Name(points[3].B1) == "j_sk_f_a_l" &&
              new[] { points[1].B0, points[1].B1, points[1].B2, points[1].B3 }.Select(Name).SequenceEqual(["j_te_l", "iv_te_twist_l", "j_ude_b_l", "j_sebo_c"]),
            "a point's bones index the measured bones, heaviest first; a lighter physics-driven bone keeps the point");
        check(points.All(p => p.W0 + p.W1 + p.W2 + p.W3 == 255) && points[1] is { W0: >= 63, W1: >= 63, W2: >= 63, W3: >= 63 } &&
              points[2] is { W0: 146, W1: 109, W2: 0, W3: 0 } && points[0] is { W0: 255, W1: 0, B1: 0 },
            "weights are bytes adding up to 255, four quarters too, and weights adding up to less than 1 are scaled up");
        check(points[4] is { W0: 255, W1: 0, W2: 0, W3: 0, B1: 0 } && points[5] is { W0: 255, W1: 0, W2: 0, W3: 0, B1: 0 } &&
              Name(points[5].B0) == "j_kosi" && captured.Bones.All(bone => bone.Name != "j_missing"),
            "a bone the pose lacks is left out of a point's influences and of the bones, the others moving up");

        string[] expected = ["n_root", "n_hara", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_sako_l", "j_ude_a_l", "j_ude_b_l", "j_te_l", "iv_te_twist_l", "j_kosi", "j_sk_f_a_l"];
        check(captured.Bones.Length == expected.Length && captured.Bones.Select(bone => bone.Name).ToHashSet().SetEquals(expected),
            "the bones are the ones the kept points ride and their ancestors, not a dropped point's");
        var order = captured.Bones.Select((bone, i) => (bone.Name, i)).ToDictionary(pair => pair.Name, pair => pair.i);
        check(captured.Bones.All(bone => bone.Parent == skeleton.ParentOf(bone.Name) && (bone.Parent.Length == 0 || order[bone.Parent] < order[bone.Name])),
            "each bone names its parent, which comes before it");
        check(captured.Bones.All(bone => pose[bone.Name] is var place && bone.Position == place.Position && bone.Rotation == place.Rotation && bone.Scale == place.Scale) &&
              captured.Bones.Single(bone => bone.Name == "j_te_l").Scale == new Vector3(1.1f, 1, .9f),
            "each bone keeps its place in the body's pose, a moved and scaled hand included");

        check(captured.Version == ClipBody.CurrentVersion && captured.Bust == bust && captured.Plus is { Count: 1 } kept &&
              ReferenceEquals(kept["j_mune_l"], plus["j_mune_l"]) && ClipCapture.From(body, skeleton, null, bust, Driven).Plus == null,
            "the Customize+ bones and the bust are stored as given");
    }

    private static void LeavingOut(Action<bool, string> check)
    {
        string[] fleshBones = ["j_mune_l", "iv_shiri_l", "ya_fukubu_phys", "iv_daitai_phys_r", "iv_newbody_phys_l"];
        string[] swinging = ["j_kami_a", "j_kami_f_l", "j_ex_h0160_ke_a", "j_ex_hair_01_a", "j_mimi_l", "j_zera_a_l", "n_ear_a_l", "j_ex_earring_a",
            "n_sippo_a", "j_ex_top_a_l"];
        var driven = fleshBones.Concat(swinging).Append("j_sk_f_a_l").ToHashSet(StringComparer.Ordinal);
        var left = ClipCapture.LeftOut(["j_sebo_c", "j_sk_b_a_r", "j_kami_b", "j_mune_r"], driven);
        check(fleshBones.All(bone => !left.ContainsKey(bone)), "physics-driven flesh stays: breasts and a body mod's butt, belly, thighs and unknown jiggle bones");
        check(swinging.All(left.ContainsKey) && left["j_kami_a"] == "hair" && left["j_ex_h0160_ke_a"] == "hair" && left["j_zera_a_l"] == "ears" &&
              left["n_ear_a_l"] == "earrings" && left["n_sippo_a"] == "tail" && left["j_ex_top_a_l"] == "extra chains",
            "physics-driven hair, ears, earrings, tails and extra chains are left out, each with why");
        check(left["j_sk_f_a_l"] == "skirt" && left["j_sk_b_a_r"] == "skirt" && !left.ContainsKey("j_kami_b") && !left.ContainsKey("j_mune_r") &&
              !left.ContainsKey("j_sebo_c"),
            "skirt bones are left out even when no loaded file moves them; other bones only when driven");

        var skeleton = Skeleton();
        var pose = Pose(skeleton);
        pose["j_mune_l"] = PhysicsFrame.Rest(new Vector3(.08f, 1.25f, .1f), Quaternion.Identity);
        pose["j_kami_a"] = PhysicsFrame.Rest(new Vector3(0, 1.6f, -.1f), Quaternion.Identity);
        var body = Made(["j_mune_l", "j_kami_a", "j_sk_f_a_l", "j_sebo_c"], pose,
            P(new Vector3(.08f, 1.25f, .15f), ("j_mune_l", .8f), ("j_sebo_c", .2f)),
            P(new Vector3(0, 1.55f, -.15f), ("j_kami_a", 1)),
            P(new Vector3(0, .9f, .1f), ("j_sk_f_a_l", 1)));
        var points = ClipBodies.Points(ClipCapture.From(body, skeleton, null, Vector3.One, left.Keys.ToHashSet(StringComparer.Ordinal)));
        check(points.Length == 1 && points[0].Position == body.Points[0], "a driven breast point is kept; a driven hair point and a skirt point are dropped");
    }

    private static void Parents(Action<bool, string> check)
    {
        var skeleton = Skeleton();
        var pose = Pose(skeleton);
        pose.Remove("j_sako_l");
        var captured = ClipCapture.From(Made(["j_ude_a_l"], pose, P(new Vector3(-.3f, 1.4f, 0), ("j_ude_a_l", 1))), skeleton, null, Vector3.One, Driven);
        check(captured.Bones.All(bone => bone.Name != "j_sako_l") && captured.Bones.Single(bone => bone.Name == "j_ude_a_l").Parent == "j_sebo_c" &&
              Ordered(captured),
            "a bone whose parent the pose lacks names its nearest stored ancestor");

        var round = PhysicsSkeleton.From(TurnIkFixture.Body(), otherParents: new Dictionary<string, string> { ["x_a"] = "x_b", ["x_b"] = "x_a" });
        var roundPose = new Dictionary<string, PhysicsFrame>(StringComparer.Ordinal)
        {
            ["x_a"] = PhysicsFrame.Rest(Vector3.Zero, Quaternion.Identity), ["x_b"] = PhysicsFrame.Rest(Vector3.UnitX, Quaternion.Identity),
        };
        var looped = ClipCapture.From(Made(["x_a"], roundPose, P(Vector3.Zero, ("x_a", 1))), round, null, Vector3.One, Driven);
        check(looped.Bones.Select(bone => bone.Name).Order(StringComparer.Ordinal).SequenceEqual(["x_a", "x_b"]) && Ordered(looped),
            "parents that go round store each bone once, the top one without a parent");
    }

    /// <summary>Every bone's parent is empty or a bone stored before it.</summary>
    private static bool Ordered(ClipBody body) =>
        body.Bones.Select((bone, i) => bone.Parent.Length == 0 || body.Bones.Take(i).Any(earlier => earlier.Name == bone.Parent)).All(ok => ok);

    private static void Shaping(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var rest = TurnIkFixture.Rest(skeleton);
        foreach (var (name, plus) in Profiles())
        {
            var rig = ClipRig.For(skeleton, Measured(skeleton, plus, Vector3.One));
            check(rig != null && Same(skeleton, Shaped(rig, skeleton, rest), PhysicsPose.Reference(PhysicsSkeleton.From(skeleton), plus, Vector3.One)),
                $"the shaped rest pose is the Customize+ reference ({name})");
        }

        // Breasts, one with a bone under it, and a bust size: the bust scales the breasts alone.
        var bones = skeleton.Bones.Add(new SkeletonBone("j_mune_l", TurnIkFixture.Chest, 0, new BoneTransform(new Vector3(.05f, -.08f, .1f), Quaternion.Identity, Vector3.One)));
        bones = bones.Add(new SkeletonBone("iv_mune_x_l", (short)(bones.Length - 1), 0, new BoneTransform(new Vector3(.05f, 0, 0), Quaternion.Identity, Vector3.One)));
        bones = bones.Add(new SkeletonBone("j_mune_r", TurnIkFixture.Chest, 0, new BoneTransform(new Vector3(.05f, .08f, .1f), Quaternion.Identity, Vector3.One)));
        var busty = skeleton with { Bones = bones };
        var bust = new Vector3(1.1f, 1.05f, .95f);
        var breasts = new Dictionary<string, PhysicsPlusBone>(Profiles()[0].Plus) { ["j_mune_l"] = Change(scale: new Vector3(1.1f), carryScale: true) };
        var bustRig = ClipRig.For(busty, Measured(busty, breasts, bust));
        check(bustRig != null && Same(busty, Shaped(bustRig, busty, TurnIkFixture.Rest(busty)), PhysicsPose.Reference(PhysicsSkeleton.From(busty), breasts, bust)),
            "the bust scales the breasts after the profile, and not the bone under one");

        // Any pose, with a turn carried and a turn not carried: the profile's own turn comes back off.
        var random = new Random(23);
        var posed = rest.Select(bone => bone with
        {
            Rotation = Quaternion.Normalize(new Quaternion(random.NextSingle() - .5f, random.NextSingle() - .5f, random.NextSingle() - .5f, random.NextSingle() - .5f)),
        }).ToArray();
        foreach (var (name, plus) in Profiles())
        {
            var rig = ClipRig.For(skeleton, Measured(skeleton, plus, Vector3.One))!;
            var shaped = new MotionTransform[posed.Length];
            rig.Shape(posed, shaped);
            check(Enumerable.Range(0, posed.Length).All(bone => Close(rig.Unshape(bone, shaped[bone].Rotation), posed[bone].Rotation, 1e-5f)),
                $"unshaping a shaped local rotation gives it back ({name})");
        }
        var notCarried = ClipRig.For(skeleton, Measured(skeleton, Profiles()[2].Plus, Vector3.One))!;
        var shapedRest = new MotionTransform[rest.Length];
        notCarried.Shape(rest, shapedRest);
        check(TurnIkFixture.Degrees(shapedRest[TurnIkFixture.SpineB].Rotation, rest[TurnIkFixture.SpineB].Rotation) > 5 &&
              TurnIkFixture.Degrees(shapedRest[TurnIkFixture.Chest].Rotation, rest[TurnIkFixture.Chest].Rotation) > 5,
            "a turned bone and the bone under a turn it doesn't carry change their local turns");
    }

    private static void Posing(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var rest = TurnIkFixture.Rest(skeleton);
        var plus = Profiles()[0].Plus;
        var measured = PhysicsPose.Reference(PhysicsSkeleton.From(skeleton), plus, Vector3.One);
        var forearm = measured["j_ude_b_l"];
        var chest = measured["j_sebo_c"];
        var normal = Vector3.Normalize(new Vector3(1, 2, 3));
        var body = Measured(skeleton, plus, Vector3.One,
            (forearm.Position + new Vector3(-.05f, .03f, .02f), normal, ClipPart.ForearmL, [("j_ude_b_l", 255)]),
            (forearm.Position + new Vector3(-.15f, -.02f, .03f), normal, ClipPart.ForearmL, [("j_ude_b_l", 128), ("j_te_l", 127)]),
            (measured["j_te_l"].Position + new Vector3(-.04f, 0, .02f), Vector3.UnitZ, ClipPart.PalmL, [("j_te_l", 200), ("j_ude_b_l", 55)]),
            (chest.Position + new Vector3(0, .02f, .12f), Vector3.UnitZ, ClipPart.Body, [("j_sebo_c", 255)]),
            (measured["j_kosi"].Position + new Vector3(.1f, 0, .1f), Vector3.UnitX, ClipPart.Body, [("j_kosi", 180), ("j_sebo_a", 75)]));
        var points = ClipBodies.Points(body);
        var rig = ClipRig.For(skeleton, body)!;
        check(rig != null && rig.Count(ClipPart.ForearmL) == 2 && rig.Count(ClipPart.PalmL) == 1 && rig.Count(ClipPart.Body) == 2 && rig.Count(ClipPart.PalmR) == 0,
            "the rig counts each part's points");

        var still = Shaped(rig!, skeleton, rest);
        var back = new[] { ClipPart.ForearmL, ClipPart.PalmL, ClipPart.Body }.All(part =>
        {
            var (at, normals) = Posed(rig!, still, part);
            var mine = points.Where(point => point.Part == part).ToArray();
            return at.Length == mine.Length && mine.Select((point, i) => Vector3.Distance(at[i], point.Position) < 1e-4f &&
                                                                         Vector3.Distance(normals[i], point.Normal) < 1e-4f).All(ok => ok);
        });
        check(back, "points measured on the shaped rest pose come back to their places and normals on it");

        // The elbow bent 90°: a point on the forearm alone turns with it, a body point stays.
        var bent = rest.ToArray();
        bent[TurnIkFixture.ForearmL] = bent[TurnIkFixture.ForearmL] with
        {
            Rotation = Quaternion.Normalize(bent[TurnIkFixture.ForearmL].Rotation * TurnIkFixture.Q(Vector3.UnitZ, -90)),
        };
        var bentModel = Shaped(rig!, skeleton, bent);
        var (onForearm, forearmNormals) = Posed(rig!, bentModel, ClipPart.ForearmL);
        var shapedForearm = Frame(bentModel[TurnIkFixture.ForearmL]);
        var expected = shapedForearm.ToModel(forearm.ToLocal(points[0].Position));
        var turned = Vector3.Transform(points[0].Normal, shapedForearm.Rotation * Quaternion.Inverse(forearm.Rotation));
        var (onBody, _) = Posed(rig!, bentModel, ClipPart.Body);
        check(Vector3.Distance(onForearm[0], expected) < 1e-4f && Vector3.Distance(onForearm[0], points[0].Position) > .02f &&
              Vector3.Distance(forearmNormals[0], turned) < 1e-4f && Vector3.Distance(onBody[0], points[3].Position) < 1e-4f,
            "with the elbow bent 90°, a forearm point and its normal turn with the forearm and a body point stays");

        // A body bone the skeleton lacks rides its stored parent: the chest, from the chest's measured place, not its own.
        var extra = body with
        {
            Bones = body.Bones.Add(new ClipBone("iv_extra", "j_sebo_c", chest.Position + new Vector3(.05f, .1f, .02f),
                Quaternion.Normalize(chest.Rotation * TurnIkFixture.Q(Vector3.UnitX, 40)), Vector3.One)),
            Points = ClipBody.Pack([new ClipPoint(chest.Position + new Vector3(.1f, .05f, .1f), Vector3.UnitY, ClipPart.Body, (ushort)body.Bones.Length, 0, 0, 0, 255, 0, 0, 0)]),
        };
        var extraRig = ClipRig.For(skeleton, extra)!;
        var leaning = rest.ToArray();
        leaning[TurnIkFixture.Chest] = leaning[TurnIkFixture.Chest] with
        {
            Rotation = Quaternion.Normalize(leaning[TurnIkFixture.Chest].Rotation * TurnIkFixture.Q(Vector3.UnitY, 30)),
        };
        var leaningModel = Shaped(extraRig, skeleton, leaning);
        var (onExtra, _) = Posed(extraRig, leaningModel, ClipPart.Body);
        var chestTarget = Frame(leaningModel[TurnIkFixture.Chest]).ToModel(chest.ToLocal(ClipBodies.Points(extra)[0].Position));
        check(extraRig != null && onExtra.Length == 1 && Vector3.Distance(onExtra[0], chestTarget) < 1e-4f,
            "a point on a bone the skeleton is missing moves with its stored parent's motion");

        // Another race's proportions: the same names with arm bones 10% longer.
        var longer = skeleton with
        {
            Bones = [.. skeleton.Bones.Select(bone => bone.Name.StartsWith("j_ude_b_", StringComparison.Ordinal) || bone.Name.StartsWith("j_te_", StringComparison.Ordinal) ||
                                                      bone.Name.StartsWith("n_hte_", StringComparison.Ordinal) || bone.Name.StartsWith("j_hito_a_", StringComparison.Ordinal)
                ? bone with { Reference = bone.Reference with { Position = bone.Reference.Position * 1.1f } }
                : bone)],
        };
        var otherRig = ClipRig.For(longer, body);
        var otherModel = otherRig == null ? null : Shaped(otherRig, longer, TurnIkFixture.Rest(longer));
        check(otherRig != null && Enum.GetValues<ClipPart>().All(part => Posed(otherRig, otherModel!, part) is var (at, normals) &&
                                                                          at.Concat(normals).All(v => float.IsFinite(v.X + v.Y + v.Z))),
            "another race's skeleton builds a rig and poses every part");

        check(ClipRig.For(TurnIkFixture.Bare(), body) == null, "a skeleton without both arms builds no rig");
    }

    /// <summary>Any pose shaped by the rig is that pose's model space shaped as Customize+ shapes it, with non-uniform scales carried.</summary>
    private static void PosedShaping(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var physics = PhysicsSkeleton.From(skeleton);
        var random = new Random(31);
        var posed = TurnIkFixture.Rest(skeleton).Select(bone => bone with
        {
            Rotation = Quaternion.Normalize(new Quaternion(random.NextSingle() - .5f, random.NextSingle() - .5f, random.NextSingle() - .5f, random.NextSingle() - .5f)),
        }).ToArray();
        var model = MotionEvaluator.ModelSpace(skeleton, posed);
        foreach (var (name, plus) in Profiles().Skip(2))
        {
            var rig = ClipRig.For(skeleton, Measured(skeleton, plus, Vector3.One))!;
            var frames = skeleton.Bones.Select((bone, b) => (bone.Name, Frame: Frame(model[b]))).ToDictionary(pair => pair.Name, pair => pair.Frame, StringComparer.Ordinal);
            PhysicsPose.Shape(frames, physics.ParentOf, plus);
            check(Same(skeleton, Shaped(rig, skeleton, posed), frames), $"a posed skeleton shapes as Customize+ shapes its model space ({name})");
        }
    }

    /// <summary>A point between the forearm and the hand, in a pose with the elbow and the wrist bent, against the blend worked out by hand.</summary>
    private static void Blending(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var plus = Profiles()[0].Plus;
        var measured = PhysicsPose.Reference(PhysicsSkeleton.From(skeleton), plus, Vector3.One);
        var at = measured["j_ude_b_l"].Position + new Vector3(.17f, -.03f, .02f);
        var normal = Vector3.Normalize(new Vector3(-1, 3, 2));
        var rig = ClipRig.For(skeleton, Measured(skeleton, plus, Vector3.One, (at, normal, ClipPart.ForearmL, [("j_ude_b_l", 128), ("j_te_l", 127)])))!;

        var bent = TurnIkFixture.Rest(skeleton);
        bent[TurnIkFixture.UpperArmL] = bent[TurnIkFixture.UpperArmL] with { Rotation = bent[TurnIkFixture.UpperArmL].Rotation * TurnIkFixture.Q(Vector3.UnitX, 30) };
        bent[TurnIkFixture.ForearmL] = bent[TurnIkFixture.ForearmL] with { Rotation = bent[TurnIkFixture.ForearmL].Rotation * TurnIkFixture.Q(Vector3.UnitZ, -70) };
        bent[TurnIkFixture.HandL] = bent[TurnIkFixture.HandL] with { Rotation = bent[TurnIkFixture.HandL].Rotation * TurnIkFixture.Q(Vector3.UnitY, 40) };
        var model = Shaped(rig, skeleton, bent);

        // Each bone carries the point by its turn since the measure, about its own place: p' = S + (Rs Rm⁻¹)(p - M), weighted 128 and 127 of 255.
        var (want, wantNormal) = (Vector3.Zero, Vector3.Zero);
        foreach (var (bone, b, weight) in new[] { ("j_ude_b_l", TurnIkFixture.ForearmL, 128f / 255), ("j_te_l", TurnIkFixture.HandL, 127f / 255) })
        {
            var turn = model[b].Rotation * Quaternion.Inverse(measured[bone].Rotation);
            want += weight * (model[b].Position + Vector3.Transform(at - measured[bone].Position, turn));
            wantNormal += weight * Vector3.Transform(normal, turn);
        }
        var (posed, normals) = Posed(rig, model, ClipPart.ForearmL);
        check(Vector3.Distance(posed[0], want) < 1e-4f && Vector3.Distance(normals[0], Vector3.Normalize(wantNormal)) < 1e-4f &&
              Vector3.Distance(posed[0], at) > .05f,
            "a point weighted between the forearm and the hand moves by the blend of their turns, its normal too");
    }

    private static void Surface(Action<bool, string> check)
    {
        // A ball of 15 cm off the origin, about 1.2 cm between points, normals outward.
        const float r = .15f;
        var centre = new Vector3(.32f, 1.21f, -.07f);
        var (points, normals) = Ball(centre, r, 2000);
        var surface = new ClipSurface();
        surface.Build(points, normals);

        var radial = Vector3.Normalize(new Vector3(.3f, .5f, .8f));
        var inside = surface.Probe(centre + radial * (r - .04f));
        check(inside.Contact == ClipContact.Inside && MathF.Abs(inside.Depth - .04f) < .003f && Degrees(inside.Normal, radial) < 5,
            "a point 4 cm inside the ball is inside, 4 cm deep, the normal along the radius");
        var outside = surface.Probe(centre + radial * (r + .02f));
        var nearest = Enumerable.Range(0, points.Length).MinBy(i => Vector3.Distance(points[i], centre + radial * (r + .02f)));
        check(outside.Contact == ClipContact.Outside && outside.Nearest == nearest, "a point 2 cm outside is outside, next to the nearest point");
        check(surface.Probe(centre + radial * (r + .2f)) is { Contact: ClipContact.Outside, Nearest: -1 }, "a point 20 cm away is outside with nothing near");

        surface.Build([.. points, .. points], [.. normals, .. normals.Select(n => -n)]);
        check(surface.Probe(centre + radial * (r - .02f)).Contact == ClipContact.Unsure && surface.Probe(centre + radial * (r + .02f)).Contact == ClipContact.Unsure,
            "among two-sided points it is unsure, inside or out");

        // Points without a normal, all around the query, listed first: they neither vote nor count as nearest.
        var query = centre + radial * (r - .04f);
        var blank = Enumerable.Range(0, 50).Select(i => query + new Vector3(i % 5 - 2, i / 5 % 5 - 2, i / 25) * .005f).ToArray();
        surface.Build([.. blank, .. points], [.. new Vector3[blank.Length], .. normals]);
        check(surface.Probe(query) == inside with { Nearest = inside.Nearest + blank.Length }, "points without a normal are left out");

        surface.Build(points, normals);
        check(surface.Probe(query) == inside, "building again over a larger set gives the same answers");
    }

    private static void Arm(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var index = MotionEvaluator.Index(skeleton);
        var bare = TurnIkFixture.Bare();
        var chain = ClipArm.Chain(skeleton, index, left: true);
        check(chain is { Shape: PinChainShape.Limb, Root: TurnIkFixture.UpperArmL, Mid: TurnIkFixture.ForearmL, End: TurnIkFixture.HandL } &&
              ClipArm.Chain(skeleton, index, left: false) is { Root: TurnIkFixture.UpperArmR, Mid: TurnIkFixture.ForearmR, End: TurnIkFixture.HandR } &&
              ClipArm.Chain(bare, MotionEvaluator.Index(bare), left: true) == null,
            "each arm's chain runs from the upper arm to the hand; none without the upper arm");
        const int shoulder = TurnIkFixture.UpperArmL, elbow = TurnIkFixture.ForearmL, hand = TurnIkFixture.HandL;

        // A wrist aim 3 cm off along the chest's normal.
        var local = BentArm(skeleton);
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        var before = model.ToArray();
        var chestNormal = Vector3.Transform(Vector3.UnitZ, before[TurnIkFixture.Chest].Rotation);
        var aim = before[hand].Position + chestNormal * .03f;
        var held = ClipArm.Solve(skeleton, local, model, chain!, aim, 0);
        check(held && Vector3.Distance(model[hand].Position, aim) < .001f && TurnIkFixture.Degrees(model[hand].Rotation, before[hand].Rotation) < .5f &&
              Degrees(Plane(model), Plane(before)) < 2,
            "a wrist aimed 3 cm out lands there, the hand keeps its turn and the elbow its plane");
        check(Matches(MotionEvaluator.ModelSpace(skeleton, local), model), "the solved local pose gives the solved model pose");

        // A wrist aim 3 cm off the arm's plane: the plane tilts only as far as the aim needs.
        local = BentArm(skeleton);
        model = MotionEvaluator.ModelSpace(skeleton, local);
        before = model.ToArray();
        aim = before[hand].Position + Plane(before) * .03f;
        held = ClipArm.Solve(skeleton, local, model, chain!, aim, 0);
        check(held && Vector3.Distance(model[hand].Position, aim) < .001f && TurnIkFixture.Degrees(model[hand].Rotation, before[hand].Rotation) < .5f &&
              Degrees(Plane(model), Plane(before)) < 6,
            "a wrist aimed 3 cm off the arm's plane lands there, the hand keeps its turn and the plane tilts little");

        // A swing of 20° with the wrist where it is: the elbow, bent about 73°, may swing about 82°, so it goes round all 20°.
        local = BentArm(skeleton);
        model = MotionEvaluator.ModelSpace(skeleton, local);
        before = model.ToArray();
        var bentForearm = local[elbow];
        ClipArm.Solve(skeleton, local, model, chain!, before[hand].Position, 20);
        check(MathF.Abs(Swung(before, model, before[hand].Position) - 20) < .5f && Vector3.Distance(model[hand].Position, before[hand].Position) < .001f &&
              TurnIkFixture.Degrees(model[hand].Rotation, before[hand].Rotation) < .5f && Matches(MotionEvaluator.ModelSpace(skeleton, local), model) &&
              TurnIkFixture.Degrees(local[elbow].Rotation, bentForearm.Rotation) < .01f && ClipFix.MaxSwing * Spun(before) > 20,
            $"a swing of 20° turns the elbow 20° about the shoulder-to-wrist line, the hand staying put, the forearm's turn kept (most {ClipFix.MaxSwing * Spun(before):0.0}°)");
        local = BentArm(skeleton);
        model = MotionEvaluator.ModelSpace(skeleton, local);
        before = model.ToArray();
        ClipArm.Solve(skeleton, local, model, chain!, before[hand].Position, -20);
        check(MathF.Abs(Swung(before, model, before[hand].Position) + 20) < .5f && Vector3.Distance(model[hand].Position, before[hand].Position) < .001f,
            "a swing of -20° turns the elbow the other way");

        // A swing on a slight bend would be nearly all spin about the upper arm's length: the arm turns only that little, whole, the
        // elbow staying a hinge (user rulings 2026-11-18, 2026-12-09).
        var slight = Straightish(skeleton, true, 5, 0);
        before = slight.Model.ToArray();
        var slightForearm = slight.Local[elbow];
        var slightMost = ClipFix.MaxSwing * Spun(before);
        ClipArm.Solve(skeleton, slight.Local, slight.Model, chain!, before[hand].Position, 60);
        var upperAxis = Vector3.Normalize(slight.Model[elbow].Position - slight.Model[shoulder].Position);
        var upperTurn = Quaternion.Normalize(slight.Model[shoulder].Rotation * Quaternion.Inverse(before[shoulder].Rotation));
        var spin = MathF.Abs(2 * MathF.Atan2(Vector3.Dot(new Vector3(upperTurn.X, upperTurn.Y, upperTurn.Z), upperAxis), upperTurn.W) * 180 / MathF.PI);
        var slightMoved = Vector3.Distance(slight.Model[elbow].Position, before[elbow].Position);
        check(MathF.Abs(Swung(before, slight.Model, before[hand].Position) - slightMost) < .1f && slightMoved < .001f &&
              Vector3.Distance(slight.Model[hand].Position, before[hand].Position) < .001f && TurnIkFixture.Degrees(slight.Model[hand].Rotation, before[hand].Rotation) < .5f &&
              spin <= slightMost + .1f && TurnIkFixture.Degrees(slight.Local[elbow].Rotation, slightForearm.Rotation) < .01f &&
              Matches(MotionEvaluator.ModelSpace(skeleton, slight.Local), slight.Model),
            $"a swing of 60° on an elbow bent 5° turns the arm only its most, {slightMost:0.00}°, the elbow moving {slightMoved * 1000:0.00} mm, the hand staying, " +
            $"the upper arm spinning {spin:0.00}° about its length, the forearm's turn kept");

        // A pure hinge bent 15°, 45° and 90° swung 30°, and 45° swung 60°: the forearm's turn on the upper arm stays bit for bit, and
        // the elbow goes round the swing, up to 90° by sin² of its bend.
        var hinges = new[] { (15f, 30f), (45f, 30f), (45f, 60f), (90f, 30f) }.Select(asked =>
        {
            var (degrees, swing) = asked;
            var hinged = Straightish(skeleton, true, degrees, 0);
            var was = hinged.Model.ToArray();
            var forearmWas = hinged.Local[elbow];
            ClipArm.Solve(skeleton, hinged.Local, hinged.Model, chain!, was[hand].Position, swing);
            var angles = JointLimits.Angles(skeleton.Bones[elbow].Reference.Rotation, hinged.Local[elbow].Rotation);
            var round = Swung(was, hinged.Model, was[hand].Position);
            var want = MathF.Min(swing, 90 * MathF.Pow(MathF.Sin(MathF.Min(degrees, 90) * MathF.PI / 180), 2));
            var ok = hinged.Local[elbow] == forearmWas && MathF.Abs(angles.X) < .01f && MathF.Abs(angles.Y) < .01f &&
                     Vector3.Distance(hinged.Model[hand].Position, was[hand].Position) <= NaturalJoints.HeldDistance &&
                     TurnIkFixture.Degrees(hinged.Model[hand].Rotation, was[hand].Rotation) < .01f && MathF.Abs(round - want) < .1f;
            return (ok, Text: $"{degrees:0}° swung {swing:0}°: round {round:0.00}° for {want:0.00}°, forearm ({angles.X:0.000}, {angles.Y:0.000})");
        }).ToArray();
        check(hinges.All(result => result.ok),
            $"a pure-hinge elbow keeps the forearm's turn, the wrist and the hand's turn, and goes round the swing up to the most its bend allows ({string.Join("; ", hinges.Select(result => result.Text))})");

        // The search's prediction of a swing (ClipFix.Carried) is where the solve then takes the arm: the forearm's turn and the
        // elbow's place, on an arm bent 45° (its most 45°) swung under and past its most.
        var predictions = new[] { 40f, 60f, -60f }.Select(swing =>
        {
            var hinged = Straightish(skeleton, true, 45, 0);
            var was = hinged.Model.ToArray();
            var predicted = ClipFix.Carried(was[shoulder].Position, was[elbow].Position, was[hand].Position, swing)!.Value;
            ClipArm.Solve(skeleton, hinged.Local, hinged.Model, chain!, was[hand].Position, swing);
            return (Place: Vector3.Distance(hinged.Model[elbow].Position, predicted.To), Turn: TurnIkFixture.Degrees(hinged.Model[elbow].Rotation, predicted.Turn * was[elbow].Rotation));
        }).ToArray();
        check(predictions.All(p => p.Place < 1e-4f && p.Turn < .01f),
            $"the search's prediction of a swing is where the solve takes the arm ({string.Join("; ", predictions.Select(p => $"{p.Place * 1000:0.000} mm, {p.Turn:0.000}°"))})");

        // On a well bent arm the swing turns the whole arm about the line, so the elbow stays a hinge.
        var bent = Straightish(skeleton, true, 100, 0);
        var bentLocal = bent.Local.ToArray();
        before = bent.Model.ToArray();
        ClipArm.Solve(skeleton, bent.Local, bent.Model, chain!, before[hand].Position, 20);
        check(MathF.Abs(Swung(before, bent.Model, before[hand].Position) - 20) < .5f && TurnIkFixture.Degrees(bent.Local[elbow].Rotation, bentLocal[elbow].Rotation) < .05f,
            "a swing of 20° on an elbow bent 100° keeps the forearm's turn on the upper arm");

        // An aim 10 cm beyond full reach.
        local = BentArm(skeleton);
        model = MotionEvaluator.ModelSpace(skeleton, local);
        before = model.ToArray();
        var reach = Vector3.Distance(before[elbow].Position, before[shoulder].Position) + Vector3.Distance(before[hand].Position, before[elbow].Position);
        aim = before[shoulder].Position + Vector3.Normalize(before[hand].Position - before[shoulder].Position + chestNormal * .05f) * (reach + .1f);
        var reached = ClipArm.Solve(skeleton, local, model, chain!, aim, 0);
        var side = Vector3.Dot(Vector3.Cross(model[elbow].Position - model[shoulder].Position, model[hand].Position - model[elbow].Position), Plane(before));
        var toAim = Vector3.Normalize(aim - before[shoulder].Position);
        Vector3 OffLine(MotionTransform[] pose)
        {
            var offset = pose[elbow].Position - pose[shoulder].Position;
            return offset - toAim * Vector3.Dot(offset, toAim);
        }
        check(!reached && MathF.Abs(Vector3.Distance(model[hand].Position, aim) - .1f) < .001f && side > 0 && Vector3.Dot(OffLine(model), OffLine(before)) > 0,
            "an aim beyond reach fails, the arm reaching as far as it goes toward it, the elbow on its own side of the line to the aim");

        // A slight bend keeps its own plane, even one mostly aside of the anatomical hinge.
        var nearly = Straightish(skeleton, true, .5f, 5);
        before = nearly.Model.ToArray();
        held = ClipArm.Solve(skeleton, nearly.Local, nearly.Model, chain!, Shorter(before, shoulder, hand, .01f), 0);
        check(held && Degrees(Plane(nearly.Model), Plane(before)) < 1 && Vector3.Distance(nearly.Model[elbow].Position, before[elbow].Position) > .005f,
            "an elbow 0.5° short of straight and swung 5° aside bends further in its own plane for a reach 1 cm shorter");

        // An elbow past straight keeps its side: a correction near none moves it near none, a larger one bends it further back, at
        // most 5° further (user ruling 2026-11-18), past which the wrist misses.
        var over = Straightish(skeleton, true, -6, 10);
        before = over.Model.ToArray();
        ClipArm.Solve(skeleton, over.Local, over.Model, chain!, before[hand].Position, 0);
        check(Vector3.Distance(over.Model[elbow].Position, before[elbow].Position) < .0001f,
            "an elbow 6° past straight and 10° aside stays put with the wrist aimed where it is");
        over = Straightish(skeleton, true, -6, 10);
        ClipArm.Solve(skeleton, over.Local, over.Model, chain!, before[hand].Position + new Vector3(0, .0001f, 0), 0);
        check(Vector3.Distance(over.Model[elbow].Position, before[elbow].Position) < .002f,
            "the same elbow moves under 2 mm for a wrist aimed 0.1 mm off, no flip to the other side");
        float Opened(MotionTransform[] pose) => Degrees(pose[elbow].Position - pose[shoulder].Position, pose[hand].Position - pose[elbow].Position);
        var (upperLength, foreLength, opened) = (Vector3.Distance(before[elbow].Position, before[shoulder].Position),
            Vector3.Distance(before[hand].Position, before[elbow].Position), Opened(before));
        float ReachAt(float bend) => MathF.Sqrt(upperLength * upperLength + foreLength * foreLength + 2 * upperLength * foreLength * MathF.Cos(bend * MathF.PI / 180));
        over = Straightish(skeleton, true, -6, 10);
        aim = Shorter(before, shoulder, hand, Vector3.Distance(before[hand].Position, before[shoulder].Position) - ReachAt(opened + 3));
        held = ClipArm.Solve(skeleton, over.Local, over.Model, chain!, aim, 0);
        check(held && Hinged(skeleton, before, true).Bend < 0 && Hinged(skeleton, over.Model, true).Bend < 0 && MathF.Abs(Opened(over.Model) - opened - 3) < .1f &&
              Degrees(Plane(over.Model), Plane(before)) < 1 && Vector3.Distance(over.Model[hand].Position, aim) < .001f,
            $"the same elbow bends 3° further back in its own plane for a reach that needs it, the wrist on its aim ({opened:0.0}° to {Opened(over.Model):0.0}°)");
        over = Straightish(skeleton, true, -6, 10);
        aim = Shorter(before, shoulder, hand, .03f);
        held = ClipArm.Solve(skeleton, over.Local, over.Model, chain!, aim, 0);
        check(!held && Hinged(skeleton, over.Model, true).Bend < 0 && MathF.Abs(Opened(over.Model) - opened - 5) < .1f &&
              Degrees(Plane(over.Model), Plane(before)) < 1 && Vector3.Distance(over.Model[hand].Position, aim) > NaturalJoints.HeldDistance,
            $"for a reach 3 cm shorter it bends back only 5° further and the wrist misses its aim ({opened:0.0}° to {Opened(over.Model):0.0}°)");

        var barely = Straightish(skeleton, true, -.5f, 0);
        before = barely.Model.ToArray();
        aim = Shorter(before, shoulder, hand, .03f);
        held = ClipArm.Solve(skeleton, barely.Local, barely.Model, chain!, aim, 0);
        check(held && Hinged(skeleton, before, true).Bend < 0 && Hinged(skeleton, barely.Model, true).Bend > 15 && Vector3.Distance(barely.Model[hand].Position, aim) < .001f,
            "an elbow 0.5° past straight has no side to keep and bends forward for a reach 3 cm shorter, the wrist on its aim");

        var straight = Straightish(skeleton, true, 0, 0);
        before = straight.Model.ToArray();
        aim = Shorter(before, shoulder, hand, .02f);
        held = ClipArm.Solve(skeleton, straight.Local, straight.Model, chain!, aim, 0);
        check(held && Hinged(skeleton, straight.Model, true).Bend > 15 && Vector3.Distance(straight.Model[hand].Position, aim) < .001f,
            "a straight elbow bends forward");

        var (plus, minus) = (Straightish(skeleton, true, .2f, 0), Straightish(skeleton, true, -.2f, 0));
        ClipArm.Solve(skeleton, plus.Local, plus.Model, chain!, Shorter(plus.Model.ToArray(), shoulder, hand, .02f), 0);
        ClipArm.Solve(skeleton, minus.Local, minus.Model, chain!, Shorter(minus.Model.ToArray(), shoulder, hand, .02f), 0);
        check(Vector3.Distance(plus.Model[elbow].Position, minus.Model[elbow].Position) < .005f,
            "elbows 0.2° either side of straight bend alike for the same shorter reach, no flip between them");

        // Arms 0.26 and 0.24 m, the wrist pushed in to 0.47 m from the shoulder, the elbow swept from 10° past straight to 10° bent
        // in 0.1° steps: no jump between neighbouring steps, where the cap meets the forward bend at Straight (review 2026-11-19).
        var longArm = skeleton with
        {
            Bones = skeleton.Bones
                .SetItem(elbow, skeleton.Bones[elbow] with { Reference = skeleton.Bones[elbow].Reference with { Position = new Vector3(.26f, 0, 0) } })
                .SetItem(hand, skeleton.Bones[hand] with { Reference = skeleton.Bones[hand].Reference with { Position = new Vector3(.24f, 0, 0) } }),
        };
        Vector3 Pushed(MotionTransform[] pose) => pose[shoulder].Position + Vector3.Normalize(pose[hand].Position - pose[shoulder].Position) * .47f;
        var elbows = new Vector3[201];
        for (var i = 0; i < elbows.Length; i++)
        {
            var swept = Straightish(longArm, true, -10 + .1f * i, 0);
            ClipArm.Solve(longArm, swept.Local, swept.Model, chain!, Pushed(swept.Model), 0);
            elbows[i] = swept.Model[elbow].Position;
        }
        var worstStep = Enumerable.Range(1, elbows.Length - 1).MaxBy(i => Vector3.Distance(elbows[i], elbows[i - 1]));
        var stepped = Vector3.Distance(elbows[worstStep], elbows[worstStep - 1]);
        check(stepped < .02f,
            $"an elbow swept through straight under a 3 cm push never jumps: at most {stepped * 100:0.00} cm a 0.1° step (near {-10 + .1f * worstStep:0.0}°)");
        // The same through straight with the elbow's plane 120° and 150° off its hinge: past Straight it eases onto the anatomical
        // hinge, where an elbow within Straight bends.
        var offSteps = new[] { 120f, 150f }.Select(off =>
        {
            var offElbows = Enumerable.Range(0, 26).Select(i =>
            {
                var planed = Planed(longArm, .5f + .1f * i, off);
                ClipArm.Solve(longArm, planed.Local, planed.Model, chain!, Pushed(planed.Model), 0);
                return planed.Model[elbow].Position;
            }).ToArray();
            return offElbows.Zip(offElbows.Skip(1), Vector3.Distance).Max();
        }).ToArray();
        check(offSteps.All(step => step < .02f),
            $"an elbow past straight aside of its hinge, swept through Straight, never jumps either ({string.Join(", ", offSteps.Select(step => $"{step * 1000:0.0}"))} mm a 0.1° step)");
        // And with the plane 60° and 90° off, which doesn't count as past straight: it eases onto the anatomical hinge too (review 2026-11-22).
        var asideSteps = new[] { 60f, 90f }.Select(off =>
        {
            var offElbows = Enumerable.Range(0, 26).Select(i =>
            {
                var planed = Planed(longArm, .5f + .1f * i, off);
                ClipArm.Solve(longArm, planed.Local, planed.Model, chain!, Pushed(planed.Model), 0);
                return planed.Model[elbow].Position;
            }).ToArray();
            return offElbows.Zip(offElbows.Skip(1), Vector3.Distance).Max();
        }).ToArray();
        check(asideSteps.All(step => step < .02f),
            $"an elbow aside of its hinge, not past straight, swept through Straight, never jumps ({string.Join(", ", asideSteps.Select(step => $"{step * 1000:0.0}"))} mm a 0.1° step)");

        // A 0.1 mm push on an elbow just past Straight moves it about as little as on one within Straight.
        float Nudged(float past)
        {
            var nudged = Straightish(longArm, true, -past, 0);
            var was = nudged.Model[elbow].Position;
            ClipArm.Solve(longArm, nudged.Local, nudged.Model, chain!, Shorter(nudged.Model.ToArray(), shoulder, hand, .0001f), 0);
            return Vector3.Distance(nudged.Model[elbow].Position, was);
        }
        var (within, easing) = (new[] { .3f, .6f, .99f }.Max(Nudged), new[] { 1.01f, 1.2f, 1.4f, 1.6f, 1.8f, 2, 2.5f, 3 }.Max(Nudged));
        check(easing < within + .001f,
            $"a 0.1 mm push moves an elbow just past Straight about as much as one within it ({easing * 1000:0.00} mm, within {within * 1000:0.00} mm)");
        var hyper = Straightish(longArm, true, -6, 0);
        held = ClipArm.Solve(longArm, hyper.Local, hyper.Model, chain!, Pushed(hyper.Model), 0);
        check(!held && MathF.Abs(Hinged(longArm, hyper.Model, true).Bend + 6 + 5) < .1f,
            $"the same arm 6° past straight keeps its side, bent back only 5° further ({Hinged(longArm, hyper.Model, true).Bend:0.00}°)");

        // An elbow bent 60° in a plane swept from 80° to 100° off the anatomical hinge, in 0.5° steps, aimed nearer than it folds:
        // the bend it may reach has no jump where the plane crosses square to the hinge (review 2026-11-19); nor has one bent 15°,
        // swept to 120°, which the cap takes in.
        float Allowed(float bend, float off)
        {
            var planed = Planed(skeleton, bend, off);
            ClipArm.Solve(skeleton, planed.Local, planed.Model, chain!, Shorter(planed.Model.ToArray(), shoulder, hand,
                Vector3.Distance(planed.Model[hand].Position, planed.Model[shoulder].Position) - .05f), 0);
            return Opened(planed.Model);
        }
        float[] wide = [.. Enumerable.Range(0, 41).Select(i => Allowed(60, 80 + .5f * i))];
        var wideStep = wide.Zip(wide.Skip(1), (a, b) => MathF.Abs(b - a)).Max();
        check(wideStep < 1 && wide.Min() > PinSolver.MaxBend - 1,
            $"a 60° elbow whose plane turns past square to its hinge may bend alike either side ({wide.Min():0.0}° to {wide.Max():0.0}°, at most {wideStep:0.00}° a step)");
        float[] small = [.. Enumerable.Range(0, 81).Select(i => Allowed(15, 80 + .5f * i))];
        var slightStep = small.Zip(small.Skip(1), (a, b) => MathF.Abs(b - a)).Max();
        check(slightStep < 10 && small[0] > PinSolver.MaxBend - 1 && MathF.Abs(small[^1] - 20) < .5f,
            $"a 15° elbow whose plane turns past square to its hinge eases into the cap ({small[0]:0.0}° to {small[^1]:0.0}°, at most {slightStep:0.00}° a step)");

        // An aim 5 cm from the shoulder: the elbow folds only to its most.
        var folded = Straightish(skeleton, true, 60, 0);
        aim = Shorter(folded.Model.ToArray(), shoulder, hand, Vector3.Distance(folded.Model[hand].Position, folded.Model[shoulder].Position) - .05f);
        reached = ClipArm.Solve(skeleton, folded.Local, folded.Model, chain!, aim, 0);
        check(!reached && MathF.Abs(Hinged(skeleton, folded.Model, true).Bend - PinSolver.MaxBend) < .5f,
            "an aim nearer the shoulder than the arm folds stops the elbow at its most bend");

        // The right arm, bent 40°, its wrist aimed 3 cm out along the chest's normal.
        var right = ClipArm.Chain(skeleton, index, left: false)!;
        var rightArm = Straightish(skeleton, false, 40, 0);
        before = rightArm.Model.ToArray();
        aim = before[TurnIkFixture.HandR].Position + chestNormal * .03f;
        held = ClipArm.Solve(skeleton, rightArm.Local, rightArm.Model, right, aim, 0);
        check(held && Vector3.Distance(rightArm.Model[TurnIkFixture.HandR].Position, aim) < .001f &&
              TurnIkFixture.Degrees(rightArm.Model[TurnIkFixture.HandR].Rotation, before[TurnIkFixture.HandR].Rotation) < .5f &&
              Hinged(skeleton, rightArm.Model, false).Bend > 30 && Matches(MotionEvaluator.ModelSpace(skeleton, rightArm.Local), rightArm.Model),
            "the right arm lands its wrist too, the hand keeping its turn and the elbow its side");
    }

    // The synthetic human's measured shapes: the torso's radius, and each palm a ball this far along the hand from the wrist.
    private const float Torso = .12f, PalmOut = .05f, PalmRadius = .04f;

    // A hand pointing back into the body from in front of it, and one pointing forward.
    private static readonly Quaternion IntoBody = TurnIkFixture.Q(Vector3.UnitY, 90), Forward = TurnIkFixture.Q(Vector3.UnitY, -90);

    /// <summary>The whole-clip pass: pushes, swings, the hands apart, smoothing and easing, loops, strength, marks and the wrist helper.</summary>
    private static void Fixing(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var body = Human();
        var rig = ClipRig.For(skeleton, body)!;
        const int hand = TurnIkFixture.HandL;

        var still = ClipOf(skeleton, 2, _ => Reaching(skeleton, (true, IntoChest(.04f), IntoBody)));
        check(MathF.Abs(Depth(rig, still, 0, ClipPart.PalmL) - .04f) < .004f, $"the fixture's palm 4 cm into the torso reads 4 cm deep ({Mm(Depth(rig, still, 0, ClipPart.PalmL))} mm)");

        // A palm 4 cm into the torso at every sample, sliding up.
        var deep = ClipOf(skeleton, 8, i => Reaching(skeleton, (true, IntoChest(.04f, y: 1.36f + .005f * i), IntoBody)));
        var deepFixed = Fixed(deep, Fixer(body, ClipChecks.Hands, 8));
        var depths = Enumerable.Range(0, 8).Select(i => Depth(rig, deepFixed, i, ClipPart.PalmL)).ToArray();
        check(depths.All(d => d is >= -.004f and <= -.002f), $"a palm 4 cm into the torso at every sample ends on the surface plus the gap ({string.Join(", ", depths.Select(Mm))} mm)");
        check(Enumerable.Range(0, 8).All(i => Enumerable.Range(TurnIkFixture.ClavicleR, 7).All(b => deepFixed.Get(i, b) == deep.Get(i, b))),
            "the other arm, clear of everything, stays bit for bit");
        var helperFollows = Enumerable.Range(0, 8).All(i => Close(deepFixed.Get(i, TurnIkFixture.HelperL).Rotation,
            PoseEdits.HelperTurn(skeleton, hand, deep.Get(i, hand).Rotation, deepFixed.Get(i, hand).Rotation, deep.Get(i, TurnIkFixture.HelperL).Rotation), 1e-4f));
        check(helperFollows && Enumerable.Range(0, 8).Any(i => TurnIkFixture.Degrees(deepFixed.Get(i, TurnIkFixture.HelperL).Rotation, deep.Get(i, TurnIkFixture.HelperL).Rotation) > .1f),
            "the wrist helper (n_hte_l) follows the pushed hand's roll as posing keys it");
        var measuredPoints = ClipBodies.Points(body);
        var twoSided = body with
        {
            Points = ClipBody.Pack([.. measuredPoints, .. measuredPoints.Where(point => point.Part == ClipPart.Body).Select(point => point with { Normal = -point.Normal })]),
        };
        check(Same(deep, Fixed(deep, Fixer(twoSided, ClipChecks.Hands, 8))), "a body whose neighbours' normals disagree (two-sided) gives no push");

        // In at samples 0 to 9, far out from 10: the samples past the ease stay bit for bit.
        var partly = ClipOf(skeleton, 30, i => Reaching(skeleton, (true, IntoChest(i < 10 ? .04f : -.10f), IntoBody)));
        var partlyFixed = Fixed(partly, Fixer(body, ClipChecks.All, 30));
        check(!Same(partly, partlyFixed, 0) && Enumerable.Range(10 + ClipFix.Ease, 30 - 10 - ClipFix.Ease).All(i => Same(partly, partlyFixed, i)),
            "samples whose hands are outside, past the ease, stay bit for bit");
        var away = ClipOf(skeleton, 10, i => Reaching(skeleton, (true, IntoChest(-.10f - .01f * i), IntoBody)));
        check(Same(away, Fixed(away, Fixer(body, ClipChecks.All, 10))), "a clip whose hands stay outside is unchanged");

        // The palm 1.5 cm off the chest, the fingers 5 cm into it.
        var finger = ClipOf(skeleton, 6, i => Reaching(skeleton, (true, IntoChest(-.015f, y: 1.36f + .005f * i), IntoBody)));
        check(Depth(rig, finger, 0, ClipPart.PalmL) is < -.01f and > -.02f && Same(finger, Fixed(finger, Fixer(body, ClipChecks.Hands, 6))),
            "a fingertip in the body with the palm outside moves nothing: fingers aren't measured");

        // A forearm through the torso, the hand outside.
        var through = ClipOf(skeleton, 6, i => Crossed(skeleton, .003f * i));
        var throughFixed = Fixed(through, Fixer(body, ClipChecks.All, 6));
        check(Depth(rig, through, 0, ClipPart.ForearmL) > .01f && Depth(rig, through, 0, ClipPart.PalmL) < -.01f,
            $"the fixture's forearm goes into the torso with the hand outside ({Mm(Depth(rig, through, 0, ClipPart.ForearmL))} mm)");
        var swung = Enumerable.Range(0, 6).Select(i => Swung(Model(through, i), Model(throughFixed, i), Wrist(through, i, true))).ToArray();
        check(Enumerable.Range(0, 6).All(i => Vector3.Distance(Wrist(throughFixed, i, true), Wrist(through, i, true)) <= .001f) &&
              Enumerable.Range(0, 6).All(i => !Inside(rig, throughFixed, i, ClipPart.ForearmL)) && swung.All(angle => MathF.Abs(angle) is > 1 and <= ClipFix.MaxSwing + 1),
            $"a forearm through the torso swings clear with the wrist kept ({string.Join(", ", Enumerable.Range(0, 6).Select(i => Mm(Depth(rig, throughFixed, i, ClipPart.ForearmL))))} mm; " +
            $"swung {string.Join(", ", swung.Select(angle => angle.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}°)");

        // Palms overlapping 3 cm in front of the chest.
        var grip = ClipOf(skeleton, 6, i => Reaching(skeleton, (true, new Vector3(.075f, 1.30f + .002f * i, .35f), TurnIkFixture.Q(Vector3.UnitY, 180)),
            (false, new Vector3(-.075f, 1.30f + .002f * i, .35f), Quaternion.Identity)));
        check(MathF.Abs(Depth(rig, grip, 0, ClipPart.PalmL, ClipPart.PalmR) - .03f) < .004f, $"the fixture's palms overlap 3 cm ({Mm(Depth(rig, grip, 0, ClipPart.PalmL, ClipPart.PalmR))} mm)");
        var gripFixed = Fixed(grip, Fixer(body, ClipChecks.All, 6));
        var moves = Enumerable.Range(0, 6).SelectMany(i => new[] { true, false }.Select(left => Vector3.Distance(Wrist(gripFixed, i, left), Wrist(grip, i, left)))).ToArray();
        check(moves.All(move => move is >= .014f and <= .016f) &&
              Enumerable.Range(0, 6).All(i => Depth(rig, gripFixed, i, ClipPart.PalmL, ClipPart.PalmR) <= .001f && Depth(rig, gripFixed, i, ClipPart.PalmR, ClipPart.PalmL) <= .001f),
            $"palms overlapping 3 cm move apart about 1.5 cm each and end apart ({string.Join(", ", moves.Select(Mm))} mm)");
        check(Same(grip, Fixed(grip, Fixer(body, ClipChecks.Hands, 6))), "with Hands alone the palms aren't pushed apart");

        // A hand resting 1 cm in, dipping 6 cm in at samples 10 to 12.
        var resting = ClipOf(skeleton, 20, i => Reaching(skeleton, (true, IntoChest(i is >= 10 and <= 12 ? .06f : .01f), IntoBody)));
        var restingFixed = Fixed(resting, Fixer(body, ClipChecks.Hands, 20));
        var rested = Enumerable.Range(0, 20).Select(i => Depth(rig, restingFixed, i, ClipPart.PalmL)).ToArray();
        check(rested.All(d => d is >= -.004f and <= -.002f),
            $"a resting hand next to a deep dip stays on the surface without hovering, the dip too ({string.Join(", ", rested.Select(Mm))} mm)");

        // A Customize+ profile lengthening and turning the left upper arm and reshaping the back: the hand as drawn lands on the surface.
        var plus = Profiles()[3].Plus;
        var shapedBody = Human(plus);
        var shapedRig = ClipRig.For(skeleton, shapedBody)!;
        var drawn = ClipOf(skeleton, 6, i => Reaching(skeleton, (true, IntoChest(.03f, y: 1.36f + .005f * i), IntoBody)));
        var drawnFixed = Fixed(drawn, Fixer(shapedBody, ClipChecks.Hands, 6));
        var drawnDepths = Enumerable.Range(0, 6).Select(i => Depth(shapedRig, drawnFixed, i, ClipPart.PalmL)).ToArray();
        check(Depth(shapedRig, drawn, 0, ClipPart.PalmL) > .01f && drawnDepths.All(d => d is >= -.004f and <= -.002f) &&
              Depth(rig, drawn, 0, ClipPart.PalmL) is var plain && MathF.Abs(plain - Depth(shapedRig, drawn, 0, ClipPart.PalmL)) > .005f,
            $"on a shaped skeleton the drawn hand ends on the surface plus the gap ({Mm(Depth(shapedRig, drawn, 0, ClipPart.PalmL))} mm in, unshaped " +
            $"{Mm(Depth(rig, drawn, 0, ClipPart.PalmL))}; after {string.Join(", ", drawnDepths.Select(Mm))} mm)");

        // A 3-sample dip, the hand coming in and going out 1.5 cm a sample.
        var dip = ClipOf(skeleton, 30, i => Reaching(skeleton, (true, IntoChest(Dip(i, 15)), IntoBody)));
        var dipFixed = Fixed(dip, Fixer(body, ClipChecks.Hands, 30), out var dipMarks);
        var steps = Enumerable.Range(0, 29).Select(i => (Own: Vector3.Distance(Wrist(dip, i + 1, true), Wrist(dip, i, true)),
            Now: Vector3.Distance(Wrist(dipFixed, i + 1, true), Wrist(dipFixed, i, true)))).ToArray();
        check(steps.All(step => step.Now <= 1.5f * step.Own + .005f) && Enumerable.Range(14, 3).All(i => Depth(rig, dipFixed, i, ClipPart.PalmL) <= 0),
            $"a 3-sample dip eases in and out with no step and ends outside ({string.Join(", ", steps.Select(step => Mm(step.Now)))} mm)");
        var dipChanged = Changed(dip, dipFixed);
        check(dipChanged.SetEquals(Enumerable.Range(14 - ClipFix.Ease, 3 + 2 * ClipFix.Ease)), $"the dip changes its samples and the ease's ({string.Join(", ", dipChanged.Order())})");
        check(Covered(dipMarks).SetEquals(dipChanged) && dipMarks.Spans.All(span => span is { Bone: "j_sebo_c", Moved: false, Degrees: > 2 and < 3 }),
            "the marks cover the changed frames, with the touched bone and the deepest touch in centimetres");

        // A loop clipping across its seam: samples 38, 39 (the first one's moment), 0 and 1.
        var loop = ClipOf(skeleton, 40, i => Reaching(skeleton, (true, IntoChest(Dip(Math.Min(i % 39, 39 - i % 39), 0)), IntoBody)), loops: true);
        var loopFixed = Fixed(loop, Fixer(body, ClipChecks.Hands, 40), out var loopMarks);
        var loopChanged = Changed(loop, loopFixed);
        check(loopChanged.SetEquals([.. Enumerable.Range(38 - ClipFix.Ease, ClipFix.Ease + 2), .. Enumerable.Range(0, 2 + ClipFix.Ease)]) &&
              new[] { 38, 39, 0, 1 }.All(i => Depth(rig, loopFixed, i, ClipPart.PalmL) <= 0),
            $"a loop clipping across its seam is corrected on both sides of it and eases on both ({string.Join(", ", loopChanged.Order())})");
        check(Covered(loopMarks).SetEquals(loopChanged), "the loop's marks cover its changed frames");

        // Strength.
        var half = Fixed(dip, Fixer(body, ClipChecks.Hands, 30, .5f));
        var ratios = Enumerable.Range(0, 30).Where(i => Vector3.Distance(Wrist(dipFixed, i, true), Wrist(dip, i, true)) > .005f)
            .Select(i => Vector3.Distance(Wrist(half, i, true), Wrist(dip, i, true)) / Vector3.Distance(Wrist(dipFixed, i, true), Wrist(dip, i, true))).ToArray();
        check(ratios.Length > 0 && ratios.All(ratio => ratio is >= .45f and <= .55f) && Changed(dip, half).SetEquals(dipChanged),
            $"strength 0.5 halves the push, with the same ease ({string.Join(", ", ratios.Select(r => r.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))})");
        check(Same(dip, Fixed(dip, Fixer(body, ClipChecks.Hands, 30, 0))) && Same(dip, Fixed(dip, Fixer(body, ClipChecks.None, 30))),
            "strength 0 and no checks change nothing");

        // A skeleton without the upper arms: no rig.
        var bare = TurnIkFixture.Bare();
        var bareClip = ClipOf(bare, 8, i => [.. Enumerable.Range(0, deep.Bones).Select(b => deep.Get(i, b))]);
        var bareBefore = bareClip.Clone();
        var bareMarks = ClipFix.Apply(bareClip, Fixer(body, ClipChecks.All, 8), 7, default)!;
        check(bareMarks.Spans.IsEmpty && Same(bareBefore, bareClip) && Same(bareBefore, Fixed(bareBefore, Fixer(body, ClipChecks.All, 8))),
            "a skeleton without arm bones leaves the clip as it is");
    }

    /// <summary>The review's cases: the elbow's plane, two contacts close together, an elbow whose way crosses over, the kept passes, a crease and an arm with no chain.</summary>
    private static void Fixing2(Action<bool, string> check)
    {
        var skeleton = TurnIkFixture.Body();
        var body = Human();
        var rig = ClipRig.For(skeleton, body)!;

        // A pushed palm keeps its elbow's plane.
        var deep = ClipOf(skeleton, 8, i => Reaching(skeleton, (true, IntoChest(.04f, y: 1.36f + .005f * i), IntoBody)));
        var deepFixed = Fixed(deep, Fixer(body, ClipChecks.Hands, 8));
        var planes = Enumerable.Range(0, 8).Select(i => Degrees(Plane(Model(deepFixed, i)), Plane(Model(deep, i)))).ToArray();
        check(planes.All(angle => angle < 6), $"a pushed hand's elbow keeps its plane ({string.Join(", ", planes.Select(angle => angle.ToString("0.0", Invariant)))}°)");

        // Two contacts of different depth five samples apart: the correction goes from one to the other, no dip between.
        // The second comes in steeply, so its first sample (14) is deeper than the first contact's last (8).
        static float Pat(int i) => Math.Max(.01f - .015f * Math.Abs(i - 8), i <= 15 ? .04f - .025f * (15 - i) : .04f - .015f * (i - 15));
        var pat = ClipOf(skeleton, 24, i => Reaching(skeleton, (true, IntoChest(Pat(i)), IntoBody)));
        var patFixed = Fixed(pat, Fixer(body, ClipChecks.Hands, 24));
        var patSteps = Enumerable.Range(0, 23).Select(i => (Own: Vector3.Distance(Wrist(pat, i + 1, true), Wrist(pat, i, true)),
            Now: Vector3.Distance(Wrist(patFixed, i + 1, true), Wrist(patFixed, i, true)))).ToArray();
        var lifted = Enumerable.Range(0, 24).Select(i => Vector3.Distance(Wrist(patFixed, i, true), Wrist(pat, i, true))).ToArray();
        // Between the ends' corrections, rising from the first's to the second's.
        var gapLifts = lifted[8..15];
        check(lifted[14] > lifted[8] + .002f && patSteps.All(step => step.Now <= 1.5f * step.Own + .005f) &&
              Enumerable.Range(0, 24).All(i => Depth(rig, patFixed, i, ClipPart.PalmL) <= 0) &&
              gapLifts.Zip(gapLifts.Skip(1)).All(pair => pair.Second >= pair.First - .001f),
            $"two contacts close together are bridged with no step, no dip between and nothing left inside ({string.Join(", ", lifted.Select(Mm))} mm)");

        // A forearm through the torso whose own elbow turns across the middle of the swings that clear it: clear 8° one way or 90° the other at rest.
        var chain = ClipArm.Chain(skeleton, MotionEvaluator.Index(skeleton), true)!;
        MotionTransform[] Turned(int i)
        {
            var local = Crossed(skeleton, .02f);
            var model = MotionEvaluator.ModelSpace(skeleton, local);
            ClipArm.Solve(skeleton, local, model, chain, model[TurnIkFixture.HandL].Position, -60 + 5 * i);
            return local;
        }
        var crossing = ClipOf(skeleton, 8, Turned);
        var crossingFixed = Fixed(crossing, Fixer(body, ClipChecks.Forearms, 8));
        var ways = Enumerable.Range(0, 8).Select(i => Swung(Model(crossing, i), Model(crossingFixed, i), Wrist(crossing, i, true))).ToArray();
        var elbowSteps = Enumerable.Range(0, 7).Select(i =>
            Vector3.Distance(Model(crossingFixed, i + 1)[TurnIkFixture.ForearmL].Position, Model(crossingFixed, i)[TurnIkFixture.ForearmL].Position)).ToArray();
        check(Enumerable.Range(0, 8).All(i => Depth(rig, crossing, i, ClipPart.ForearmL) > .005f) &&
              (ways.All(angle => angle > 1) || ways.All(angle => angle < -1)) && elbowSteps.All(step => step <= .02f) &&
              Enumerable.Range(0, 8).All(i => !Inside(rig, crossingFixed, i, ClipPart.ForearmL)),
            $"an elbow keeps its way through a contact whose nearer way crosses over ({string.Join(", ", ways.Select(angle => angle.ToString("0", Invariant)))}°; " +
            $"elbow steps {string.Join(", ", elbowSteps.Select(Mm))} mm)");

        // A forearm through the torso wobbling half a millimetre: the elbow swings about as little, not a whole step more on some samples.
        var wobble = ClipOf(skeleton, 30, i => Crossed(skeleton, .015f + .0005f * MathF.Sin(i)));
        var wobbleFixed = Fixed(wobble, Fixer(body, ClipChecks.All, 30));
        var elbowOffsets = Enumerable.Range(0, 30)
            .Select(i => Model(wobbleFixed, i)[TurnIkFixture.ForearmL].Position - Model(wobble, i)[TurnIkFixture.ForearmL].Position).ToArray();
        var elbowJerks = Enumerable.Range(1, 28).Select(i => (elbowOffsets[i - 1] + elbowOffsets[i + 1] - 2 * elbowOffsets[i]).Length()).ToArray();
        check(Enumerable.Range(0, 30).All(i => Depth(rig, wobble, i, ClipPart.ForearmL) > .005f && Depth(rig, wobbleFixed, i, ClipPart.ForearmL) <= -.002f) &&
              elbowJerks.All(jerk => jerk <= .001f),
            $"a forearm wobbling in the torso swings out by as little, with no back and forth, and keeps the gap " +
            $"(elbow wobble {string.Join(", ", elbowJerks.Select(Mm))} mm)");

        // A palm in clear air 15 cm before the chest, drifting a millimetre and a half, with one stray body point facing away about 9.9 cm
        // in front of it, as a lone hip point does on a measured body: it drifts in and out of reach, too few points to tell, no push.
        var drift = ClipOf(skeleton, 20, i => Reaching(skeleton, (true, IntoChest(-.15f - .0015f * MathF.Sin(i)), IntoBody)));
        var front = Posed(rig, Shaped(rig, skeleton, [.. Enumerable.Range(0, drift.Bones).Select(b => drift.Get(0, b))]), ClipPart.PalmL).At.MaxBy(at => at.Z);
        var stray = body with
        {
            Points = ClipBody.Pack([.. ClipBodies.Points(body),
                new ClipPoint(front + new Vector3(0, 0, .099f), Vector3.UnitZ, ClipPart.Body, ClipBodies.Points(body)[0].B0, 0, 0, 0, 255, 0, 0, 0)]),
        };
        check(Same(drift, Fixed(drift, Fixer(body, ClipChecks.All, 20))) && Same(drift, Fixed(drift, Fixer(stray, ClipChecks.All, 20))),
            "a palm in clear air with one stray body point at the edge of reach isn't pushed");

        // A straight arm whose forearm skin bulges 1.5 cm to one side, as a real forearm's does, into a ball: swinging about the
        // shoulder-to-wrist line only spins the forearm about its own length, which is no way out, so the arm doesn't twist.
        var restModel = MotionEvaluator.ModelSpace(skeleton, TurnIkFixture.Rest(skeleton));
        var restAlong = Vector3.Normalize(restModel[TurnIkFixture.HandL].Position - restModel[TurnIkFixture.ForearmL].Position);
        var bulge = Vector3.Normalize(Vector3.Cross(restAlong, Vector3.UnitY)) * .015f;
        var bulging = body with
        {
            Points = ClipBody.Pack([.. ClipBodies.Points(body).Select(point => point.Part == ClipPart.ForearmL ? point with { Position = point.Position + bulge } : point)]),
        };
        var bulgingRig = ClipRig.For(skeleton, bulging)!;
        var straight = Straightish(skeleton, true, 0, 0).Local;
        var skin = Posed(bulgingRig, Shaped(bulgingRig, skeleton, straight), ClipPart.ForearmL).At;
        var (elbowAt, wristAt) = (MotionEvaluator.ModelSpace(skeleton, straight)[TurnIkFixture.ForearmL].Position, MotionEvaluator.ModelSpace(skeleton, straight)[TurnIkFixture.HandL].Position);
        var axis = Vector3.Normalize(wristAt - elbowAt);
        var middle = skin.Aggregate(Vector3.Zero, (sum, at) => sum + at) / skin.Length;
        var side = Vector3.Normalize(middle - elbowAt - axis * Vector3.Dot(middle - elbowAt, axis));
        var top = skin.MaxBy(at => Vector3.Dot(at - elbowAt, side));
        var (ballAt, ballNormals) = Ball(top + side * .03f, .04f, 600);
        var bumped = bulging with
        {
            Points = ClipBody.Pack([.. ClipBodies.Points(bulging), .. ballAt.Select((at, i) =>
                new ClipPoint(at, ballNormals[i], ClipPart.Body, ClipBodies.Points(body)[0].B0, 0, 0, 0, 255, 0, 0, 0))]),
        };
        var bumpedRig = ClipRig.For(skeleton, bumped)!;
        var straightClip = ClipOf(skeleton, 6, _ => Straightish(skeleton, true, 0, 0).Local);
        var straightFixed = Fixed(straightClip, Fixer(bumped, ClipChecks.Forearms, 6));
        var twisted = Enumerable.Range(0, 6).Select(i => TurnIkFixture.Degrees(straightFixed.Get(i, TurnIkFixture.UpperArmL).Rotation, straightClip.Get(i, TurnIkFixture.UpperArmL).Rotation)).ToArray();
        check(Depth(bumpedRig, straightClip, 0, ClipPart.ForearmL) > .005f && twisted.All(angle => angle < .5f),
            $"a straight arm's off-centre forearm skin in a ball doesn't twist the arm (in {Mm(Depth(bumpedRig, straightClip, 0, ClipPart.ForearmL))} mm; " +
            $"upper arm turned {string.Join(", ", twisted.Select(angle => angle.ToString("0.0", Invariant)))}°)");

        // Kept passes: replayed for the same layer and motion, also where only kept ones may apply; a changed motion or a new layer misses.
        var dip = ClipOf(skeleton, 30, i => Reaching(skeleton, (true, IntoChest(Dip(i, 15)), IntoBody)));
        var kept = Fixer(body, ClipChecks.Hands, 30);
        var first = Fixed(dip, kept);
        var replay = dip.Clone();
        var left = new List<string>();
        check(MotionEvaluator.Apply(replay, [kept], clipOnlyCached: true, clippingLeftOut: left.Add) && left.Count == 0 && Same(first, replay) &&
              Same(first, Fixed(dip, kept)) && !Same(dip, first),
            "a pass already worked out replays bit for bit, also where only kept passes apply");
        var altered = dip.Clone();
        altered.Set(3, TurnIkFixture.Root, altered.Get(3, TurnIkFixture.Root) with { Position = altered.Get(3, TurnIkFixture.Root).Position + new Vector3(0, 1e-4f, 0) });
        var alteredBefore = altered.Clone();
        check(MotionEvaluator.Apply(altered, [kept], clipOnlyCached: true, clippingLeftOut: left.Add) && left.SequenceEqual([kept.Key]) && Same(alteredBefore, altered),
            "a changed motion finds no kept pass: where only kept ones apply the layer is left out, and the bake says so");
        var empty = dip.Clone();
        left.Clear();
        check(MotionEvaluator.Apply(empty, [kept with { }], clipOnlyCached: true, clippingLeftOut: left.Add) && left.Count == 1 && Same(dip, empty),
            "a layer with no pass kept is left out where only kept ones apply");

        // The draw thread's bake: with no pass kept it leaves the layer out and keeps that bake, until a pass is kept.
        var waiting = new LayerBake();
        var later = kept with { };
        var bakeA = waiting.Get(dip, [later], null, false, false, out var completeA);
        var bakeB = waiting.Get(dip, [later], null, false, false, out var completeB);
        var worked = Fixed(dip, later);
        var bakeC = waiting.Get(dip, [later], null, false, false, out var completeC);
        check(ReferenceEquals(bakeA, bakeB) && !completeA && !completeB && Same(dip, bakeA) &&
              !ReferenceEquals(bakeA, bakeC) && completeC && Same(worked, bakeC) && ReferenceEquals(bakeC, waiting.Get(dip, [later], null, false, false, out _)),
            "the draw thread's bake without a kept pass is kept, not baked every frame, and baked again once a pass is kept");

        // A one-off ask after the draw thread's bake left the layer out: it works the pass out rather than take that bake.
        var asked = new LayerBake();
        var once = kept with { };
        var leftBake = asked.Get(dip, [once], null, false, false, out var leftComplete);
        var askedBake = asked.Get(dip, [once], null, false, false, out var askedComplete, search: true);
        check(!leftComplete && Same(dip, leftBake) && askedComplete && !ReferenceEquals(leftBake, askedBake) && Same(Fixed(dip, once), askedBake),
            "a one-off ask never takes a bake that left the layer out: it works the pass out");

        // The marks search works the pass out on its own task, so with Live off the draw thread's bake takes it and is complete.
        var marked = kept with { };
        var drawn = new LayerBake();
        drawn.Get(dip, [marked], null, false, false, out var beforeSearch);
        var search = new NaturalMarkSearch { Start = action => { action(); return Task.CompletedTask; } };
        var found = search.Find("decode", dip, new TimelineDocument(30, 30, null, [], 1) { Motion = [marked] }, gesture: false);
        var searchedBake = drawn.Get(dip, [marked], null, false, false, out var afterSearch);
        check(!beforeSearch && found != null && found.TryGetValue(marked.Key, out var markedSpans) && !markedSpans.Spans.IsEmpty &&
              afterSearch && Same(Fixed(dip, marked), searchedBake),
            "the marks search finds a Fix clipping layer's marks and keeps its pass for the draw thread's bake");

        // The bodies a pass keeps for its re-tests stay within its budget; a pass that keeps none comes out the same.
        var budget = ClipFix.KeepBudget;
        MotionClip unkept;
        ClipFix.KeepBudget = 1;
        try
        {
            unkept = Fixed(pat, Fixer(body, ClipChecks.All, 24));
        }
        finally
        {
            ClipFix.KeepBudget = budget;
        }
        check(Same(unkept, Fixed(pat, Fixer(body, ClipChecks.All, 24))) && !Same(pat, unkept), "a pass past its budget for kept bodies poses them again, to the same result");

        // A loop with a smooth before the layer and a Close loop after: Live's pass is found by the draw thread's bake of the layers before.
        var loop = ClipOf(skeleton, 40, i => Reaching(skeleton, (true, IntoChest(Dip(Math.Min(i % 39, 39 - i % 39), 0)), IntoBody)), loops: true);
        var smooth = SmoothMotionFixture.Smooth(6, 1, 0, 39) with { Key = "s1" };
        var looped = Fixer(body, ClipChecks.Hands, 40) with { Key = "c2" };
        var close = CloseLoopFixture.CloseLayer(JoinPlacement.Centered, 8) with { Key = "k1", Start = 31, End = 39 };
        MotionLayer[] document = [smooth, looped, close];
        MotionEvaluator.Apply(loop.Clone(), document);
        var seamBake = new LayerBake().Get(loop, BonePosing.Earlier(document, 2), null, MotionEvaluator.Closes(loop, document), false, out var seamComplete);
        new LayerBake().Get(loop, BonePosing.Earlier(document, 2), null, false, false, out var unclosedComplete);
        check(MotionEvaluator.Closes(loop, document) && seamComplete && !unclosedComplete && !Same(loop, seamBake),
            "on a loop with a Close loop, the bake of the layers before reads the seam as Live does and finds Live's pass");

        // A body with a point a kilometre off: no grid that size, and the layer changes nothing.
        var far = body with
        {
            Points = ClipBody.Pack([.. ClipBodies.Points(body), new ClipPoint(new Vector3(1000, 1.3f, 0), Vector3.UnitX, ClipPart.Body, ClipBodies.Points(body)[0].B0, 0, 0, 0, 255, 0, 0, 0)]),
        };
        var farLayer = Fixer(far, ClipChecks.Hands, 8);
        check(ClipFix.Apply(deep.Clone(), farLayer, 7, default) is { Spans.IsEmpty: true } && Same(deep, Fixed(deep, farLayer)),
            "a body spread too far for its grid builds none, and the layer changes nothing");

        // A palm in the crease between a lap and the belly: the probe shortcut changes nothing.
        var lapBody = Human(lap: true);
        var lapRig = ClipRig.For(skeleton, lapBody)!;
        var down = TurnIkFixture.Q(Vector3.UnitZ, -90);
        var lap = ClipOf(skeleton, 8, i => Reaching(skeleton, (true, new Vector3(.05f, 1.25f + .004f * i, .15f), down)));
        var withShortcut = Fixed(lap, Fixer(lapBody, ClipChecks.All, 8));
        MotionClip without;
        ClipFix.Covering = false;
        try
        {
            without = Fixed(lap, Fixer(lapBody, ClipChecks.All, 8));
        }
        finally
        {
            ClipFix.Covering = true;
        }
        check(Depth(lapRig, lap, 0, ClipPart.PalmL) > .005f && !Same(lap, withShortcut) && Same(withShortcut, without),
            $"a palm in a crease comes out the same with the probe shortcut and without it ({Mm(Depth(lapRig, lap, 0, ClipPart.PalmL))} mm in)");

        // A hand hung under the clavicle: the rig builds, the arm has no chain, nothing changes.
        var broken = skeleton with { Bones = skeleton.Bones.SetItem(TurnIkFixture.HandL, skeleton.Bones[TurnIkFixture.HandL] with { Parent = TurnIkFixture.ClavicleL }) };
        var brokenClip = ClipOf(broken, 8, i => [.. Enumerable.Range(0, deep.Bones).Select(b => deep.Get(i, b))]);
        var brokenBefore = brokenClip.Clone();
        check(ClipRig.For(broken, body) != null && ClipArm.Chain(broken, MotionEvaluator.Index(broken), true) == null &&
              ClipFix.Apply(brokenClip, Fixer(body, ClipChecks.All, 8), 7, default) is { Spans.IsEmpty: true } && Same(brokenBefore, brokenClip),
            "an arm with no chain to bend leaves the clip as it is");
    }

    private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>Prints how long the pass takes on an 812-sample clip whose hands go in and out of the chest.</summary>
    private static void Timing()
    {
        var skeleton = TurnIkFixture.Body();
        var body = Human();
        var dance = ClipOf(skeleton, 812, i => Reaching(skeleton,
            (true, IntoChest(.03f * MathF.Sin(i * .1f) - .01f, y: 1.36f + .02f * MathF.Sin(i * .03f)), IntoBody),
            (false, IntoChest(.03f * MathF.Cos(i * .07f) - .01f, -.06f, 1.34f), IntoBody)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Fixed(dance, Fixer(body, ClipChecks.All, 812), out var marks);
        Console.WriteLine($"[INFO] Fix clipping on an 812-sample clip: {watch.ElapsedMilliseconds} ms, {marks.Spans.Length} marks");
    }

    /// <summary>The depth into the chest of a dip centred on sample <paramref name="centre"/>: 2.5 cm there, 1.5 cm less each sample away.</summary>
    private static float Dip(int i, int centre) => .025f - .015f * Math.Abs(i - centre);

    /// <summary>The left wrist that puts the palm's deepest point <paramref name="depth"/> into the torso's front, the hand pointing back into it.</summary>
    private static Vector3 IntoChest(float depth, float x = .05f, float y = 1.38f)
    {
        var from = Torso + PalmRadius - depth;
        return new Vector3(x, y, MathF.Sqrt(from * from - x * x) + PalmOut);
    }

    /// <summary>The synthetic human at rest with each listed hand turned to a model turn and its wrist brought to a place.</summary>
    private static MotionTransform[] Reaching(SkeletonDescription skeleton, params (bool Left, Vector3 Wrist, Quaternion Turn)[] hands)
    {
        var local = TurnIkFixture.Rest(skeleton);
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        var index = MotionEvaluator.Index(skeleton);
        foreach (var (left, wrist, turn) in hands)
        {
            var chain = ClipArm.Chain(skeleton, index, left)!;
            PinSolver.HoldTurn(skeleton, local, model, chain.End, turn);
            ClipArm.Solve(skeleton, local, model, chain, wrist, 0);
        }
        return local;
    }

    /// <summary>The left forearm in through the torso's front at the elbow and out at the wrist, raised by <paramref name="lift"/>, the hand pointing forward.</summary>
    private static MotionTransform[] Crossed(SkeletonDescription skeleton, float lift)
    {
        var local = TurnIkFixture.Rest(skeleton);
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        var elbow = new Vector3(.06f, 1.2905f + lift, .10f);
        var wrist = elbow + Vector3.Normalize(new Vector3(-.1f, 0, .18f)) * .211f;
        Aim(skeleton, local, model, TurnIkFixture.UpperArmL, TurnIkFixture.ForearmL, elbow);
        // The upper arm twisted about itself so the elbow's hinge (the forearm's rest -Z) bends the forearm toward the wrist, as an elbow can.
        var along = Vector3.Normalize(elbow - model[TurnIkFixture.UpperArmL].Position);
        var hinge = Vector3.Transform(-Vector3.UnitZ, model[TurnIkFixture.UpperArmL].Rotation * skeleton.Bones[TurnIkFixture.ForearmL].Reference.Rotation);
        hinge = Vector3.Normalize(hinge - along * Vector3.Dot(hinge, along));
        var want = Vector3.Normalize(Vector3.Cross(along, wrist - elbow));
        var twist = MathF.Atan2(Vector3.Dot(Vector3.Cross(hinge, want), along), Vector3.Dot(hinge, want));
        PinSolver.HoldTurn(skeleton, local, model, TurnIkFixture.UpperArmL,
            Quaternion.Normalize(Quaternion.CreateFromAxisAngle(along, twist) * model[TurnIkFixture.UpperArmL].Rotation));
        Aim(skeleton, local, model, TurnIkFixture.ForearmL, TurnIkFixture.HandL, wrist);
        PinSolver.HoldTurn(skeleton, local, model, TurnIkFixture.HandL, Forward);
        return local;
    }

    /// <summary>Turns <paramref name="bone"/> the least way so <paramref name="child"/> lies toward <paramref name="target"/>.</summary>
    private static void Aim(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, int child, Vector3 target) =>
        PinSolver.HoldTurn(skeleton, local, model, bone,
            Quaternion.Normalize(PinSolver.Between(model[child].Position - model[bone].Position, target - model[bone].Position) * model[bone].Rotation));

    /// <summary>A clip of these poses at 30 samples a second, one per frame, rotations on one hemisphere as the evaluator leaves them.</summary>
    private static MotionClip ClipOf(SkeletonDescription skeleton, int samples, Func<int, MotionTransform[]> pose, bool loops = false)
    {
        var clip = new MotionClip(skeleton, (samples - 1) / 30f, samples) { Loops = loops };
        for (var i = 0; i < samples; i++)
        {
            var at = pose(i);
            for (var b = 0; b < at.Length; b++)
                clip.Set(i, b, at[b]);
        }
        MotionEvaluator.Continuity(clip);
        return clip;
    }

    private static MotionLayer Fixer(ClipBody body, ClipChecks checks, int samples, float strength = 1) =>
        new("c1", MotionLayerKind.Fix, "Fix clipping", 0, samples - 1, 0, 0, strength, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth,
            Fix: new MotionFix(MotionFixKind.Clipping, Clip: checks, Gap: .003f, Body: body));

    private static MotionClip Fixed(MotionClip clip, MotionLayer layer) => Fixed(clip, layer, out _);

    /// <summary>A copy of <paramref name="clip"/> with <paramref name="layer"/> applied through the evaluator, and the marks it gave.</summary>
    private static MotionClip Fixed(MotionClip clip, MotionLayer layer, out NaturalMarks marks)
    {
        var copy = clip.Clone();
        NaturalMarks? given = null;
        MotionEvaluator.Apply(copy, [layer], naturalMarks: (_, found) => given = found);
        marks = given ?? NaturalMarks.None;
        return copy;
    }

    /// <summary>The deepest of a part's points at a sample against the body, or other parts, as the fix reads them (not unsure, with points near); -1 with none near.</summary>
    private static float Depth(ClipRig rig, MotionClip clip, int sample, ClipPart part, params ClipPart[] against)
    {
        var hits = Probes(rig, clip, sample, part, against);
        return hits.Length == 0 ? -1 : hits.Max(hit => hit.Depth);
    }

    /// <summary>Whether a part's point at a sample lies inside the body by the surface's vote.</summary>
    private static bool Inside(ClipRig rig, MotionClip clip, int sample, ClipPart part) =>
        Probes(rig, clip, sample, part, []).Any(hit => hit.Contact == ClipContact.Inside);

    private static ClipHit[] Probes(ClipRig rig, MotionClip clip, int sample, ClipPart part, ClipPart[] against)
    {
        var model = Shaped(rig, clip.Skeleton, [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))]);
        var (points, _) = Posed(rig, model, part);
        var obstacles = (against.Length == 0 ? [ClipPart.Body] : against).Select(other => Posed(rig, model, other)).ToArray();
        var surface = new ClipSurface();
        surface.Build([.. obstacles.SelectMany(posed => posed.At)], [.. obstacles.SelectMany(posed => posed.Normals)]);
        return [.. points.Select(surface.Probe).Where(hit => hit.Contact != ClipContact.Unsure && hit.Nearest >= 0)];
    }

    private static MotionTransform[] Model(MotionClip clip, int sample) =>
        MotionEvaluator.ModelSpace(clip.Skeleton, [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))]);

    private static Vector3 Wrist(MotionClip clip, int sample, bool left) => Model(clip, sample)[left ? TurnIkFixture.HandL : TurnIkFixture.HandR].Position;

    /// <summary>Whether two clips' samples are alike bit for bit: one sample, or all of them.</summary>
    private static bool Same(MotionClip a, MotionClip b, int sample = -1)
    {
        var stride = a.Bones * MotionClip.Stride;
        var (from, length) = sample < 0 ? (0, a.Values.Length) : (sample * stride, stride);
        return a.Values.Length == b.Values.Length &&
               MemoryMarshal.AsBytes(a.Values.Slice(from, length)).SequenceEqual(MemoryMarshal.AsBytes(b.Values.Slice(from, length)));
    }

    private static HashSet<int> Changed(MotionClip before, MotionClip after) => [.. Enumerable.Range(0, before.Samples).Where(i => !Same(before, after, i))];

    private static HashSet<int> Covered(NaturalMarks marks) => [.. marks.Spans.SelectMany(span => Enumerable.Range(span.First, span.Last - span.First + 1))];

    private static string Mm(float metres) => (metres * 1000).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The synthetic human measured at rest, shaped by <paramref name="plus"/> when given, each point riding one bone: the torso
    /// (<see cref="Torso"/>) and the thighs as capsules (with <paramref name="lap"/>, one more across the belly's front, making a crease
    /// with it), each palm a ball, the forearms and upper arms as capsules short of their
    /// joints, and fingers, which the capture leaves out.
    /// </summary>
    private static ClipBody Human(Dictionary<string, PhysicsPlusBone>? plus = null, bool lap = false)
    {
        var skeleton = TurnIkFixture.Body();
        var physics = PhysicsSkeleton.From(skeleton);
        var places = plus == null ? PhysicsBody.RestPose(physics) : PhysicsPose.Reference(physics, plus, Vector3.One);
        var model = skeleton.Bones.Select(bone => places[bone.Name] is var place ? new MotionTransform(place.Position, place.Rotation, place.Scale) : default).ToArray();
        var points = new List<(Vector3 At, Vector3 Normal, string Bone)>();
        Capsule(points, model[TurnIkFixture.SpineB].Position, model[TurnIkFixture.Neck].Position, Torso, .012f, "j_sebo_c");
        if (lap)
            Capsule(points, new Vector3(-.12f, 1.12f, .17f), new Vector3(.15f, 1.12f, .17f), .06f, .012f, "j_asi_a_l");
        foreach (var (thigh, knee, upper, forearm, hand, side) in new[]
                 {
                     (TurnIkFixture.ThighL, TurnIkFixture.KneeL, TurnIkFixture.UpperArmL, TurnIkFixture.ForearmL, TurnIkFixture.HandL, "l"),
                     (TurnIkFixture.ThighR, TurnIkFixture.KneeR, TurnIkFixture.UpperArmR, TurnIkFixture.ForearmR, TurnIkFixture.HandR, "r"),
                 })
        {
            Capsule(points, model[thigh].Position, model[knee].Position, .07f, .012f, $"j_asi_a_{side}");
            var (shoulder, elbow, wrist) = (model[upper].Position, model[forearm].Position, model[hand].Position);
            var (alongUpper, alongForearm) = (Vector3.Normalize(elbow - shoulder), Vector3.Normalize(wrist - elbow));
            Capsule(points, shoulder + alongUpper * .04f, elbow - alongUpper * .03f, .035f, .01f, $"j_ude_a_{side}");
            Capsule(points, elbow + alongForearm * .03f, wrist - alongForearm * .05f, .025f, .01f, $"j_ude_b_{side}");
            var pointing = Vector3.Transform(Vector3.UnitX, model[hand].Rotation);
            Sphere(points, wrist + pointing * PalmOut, PalmRadius, .01f, $"j_te_{side}");
            Capsule(points, wrist + pointing * .10f, wrist + pointing * .16f, .01f, .01f, $"j_hito_a_{side}");
        }
        var bones = points.Select(point => point.Bone).Distinct().ToArray();
        var pointBones = new int[points.Count * PhysicsBody.Influences];
        Array.Fill(pointBones, -1);
        var weights = new float[pointBones.Length];
        for (var p = 0; p < points.Count; p++)
        {
            pointBones[p * PhysicsBody.Influences] = Array.IndexOf(bones, points[p].Bone);
            weights[p * PhysicsBody.Influences] = 1;
        }
        var measured = PhysicsBody.Of(bones, [.. points.Select(point => point.At)], pointBones, weights, new float[points.Count], places,
            [.. points.Select(point => point.Normal)]);
        return ClipCapture.From(measured, physics, plus, Vector3.One, new HashSet<string>());
    }

    /// <summary>Points about <paramref name="spacing"/> apart over a capsule from <paramref name="a"/> to <paramref name="b"/>, with outward normals.</summary>
    private static void Capsule(List<(Vector3 At, Vector3 Normal, string Bone)> points, Vector3 a, Vector3 b, float radius, float spacing, string bone)
    {
        var length = Vector3.Distance(a, b);
        var along = (b - a) / length;
        var u = Vector3.Normalize(Vector3.Cross(along, MathF.Abs(along.Y) < .9f ? Vector3.UnitY : Vector3.UnitX));
        var v = Vector3.Cross(along, u);
        var around = Math.Max(6, (int)MathF.Ceiling(2 * MathF.PI * radius / spacing));
        var steps = Math.Max(1, (int)MathF.Ceiling(length / spacing));
        for (var t = 0; t <= steps; t++)
            for (var k = 0; k < around; k++)
            {
                var angle = 2 * MathF.PI * k / around;
                var normal = u * MathF.Cos(angle) + v * MathF.Sin(angle);
                points.Add((a + along * (length * t / steps) + normal * radius, normal, bone));
            }
        var rings = Math.Max(1, (int)MathF.Ceiling(MathF.PI / 2 * radius / spacing));
        foreach (var (end, pole) in new[] { (a, -along), (b, along) })
            for (var ring = 1; ring <= rings; ring++)
            {
                var latitude = MathF.PI / 2 * ring / rings;
                var count = Math.Max(1, (int)MathF.Ceiling(2 * MathF.PI * radius * MathF.Cos(latitude) / spacing));
                for (var k = 0; k < count; k++)
                {
                    var angle = 2 * MathF.PI * k / count;
                    var normal = (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * MathF.Cos(latitude) + pole * MathF.Sin(latitude);
                    points.Add((end + normal * radius, Vector3.Normalize(normal), bone));
                }
            }
    }

    /// <summary>Points about <paramref name="spacing"/> apart over a ball, with outward normals.</summary>
    private static void Sphere(List<(Vector3 At, Vector3 Normal, string Bone)> points, Vector3 centre, float radius, float spacing, string bone)
    {
        var (normals, _) = Ball(Vector3.Zero, 1, (int)MathF.Ceiling(4 * MathF.PI * radius * radius / (spacing * spacing)));
        foreach (var normal in normals)
            points.Add((centre + normal * radius, normal, bone));
    }

    /// <summary>The elbow's swing in degrees between two poses about the line from the shoulder (as before) to <paramref name="wrist"/>, right-handed.</summary>
    private static float Swung(MotionTransform[] before, MotionTransform[] after, Vector3 wrist)
    {
        var shoulder = before[TurnIkFixture.UpperArmL].Position;
        var line = Vector3.Normalize(wrist - shoulder);
        Vector3 Across(MotionTransform[] pose)
        {
            var offset = pose[TurnIkFixture.ForearmL].Position - shoulder;
            return Vector3.Normalize(offset - line * Vector3.Dot(offset, line));
        }
        var (from, to) = (Across(before), Across(after));
        return MathF.Atan2(Vector3.Dot(Vector3.Cross(from, to), line), Vector3.Dot(from, to)) * 180 / MathF.PI;
    }

    /// <summary>The share of a swing the left elbow goes round by: the square of its bend's sine, all of it from 90°.</summary>
    private static float Spun(MotionTransform[] model)
    {
        var bend = Degrees(model[TurnIkFixture.ForearmL].Position - model[TurnIkFixture.UpperArmL].Position,
            model[TurnIkFixture.HandL].Position - model[TurnIkFixture.ForearmL].Position);
        return bend >= 90 ? 1 : MathF.Pow(MathF.Sin(bend * MathF.PI / 180), 2);
    }

    /// <summary>An aim on the line from the shoulder to the wrist, <paramref name="by"/> nearer the shoulder than the wrist.</summary>
    private static Vector3 Shorter(MotionTransform[] model, int shoulder, int hand, float by)
    {
        var line = model[hand].Position - model[shoulder].Position;
        return model[shoulder].Position + Vector3.Normalize(line) * (line.Length() - by);
    }

    /// <summary>
    /// The synthetic human at rest with one elbow bent <paramref name="bend"/>° from straight on its hinge (negative past straight) and
    /// the forearm swung <paramref name="aside"/>° off the hinge's plane, in local and model space.
    /// </summary>
    private static (MotionTransform[] Local, MotionTransform[] Model) Straightish(SkeletonDescription skeleton, bool left, float bend, float aside)
    {
        var local = TurnIkFixture.Rest(skeleton);
        var forearm = left ? TurnIkFixture.ForearmL : TurnIkFixture.ForearmR;
        local[forearm] = local[forearm] with
        {
            Rotation = Quaternion.Normalize(skeleton.Bones[forearm].Reference.Rotation * TurnIkFixture.Q(-Vector3.UnitZ, bend - 12.6f) * TurnIkFixture.Q(Vector3.UnitY, aside)),
        };
        return (local, MotionEvaluator.ModelSpace(skeleton, local));
    }

    /// <summary>
    /// The synthetic human at rest with the left elbow bent <paramref name="bend"/>° from straight about a hinge turned
    /// <paramref name="off"/>° from the anatomical one about the upper arm's length, in local and model space.
    /// </summary>
    private static (MotionTransform[] Local, MotionTransform[] Model) Planed(SkeletonDescription skeleton, float bend, float off)
    {
        var local = TurnIkFixture.Rest(skeleton);
        var reference = skeleton.Bones[TurnIkFixture.ForearmL].Reference.Rotation;
        var hinge = Vector3.Transform(Vector3.Transform(-Vector3.UnitZ, reference), TurnIkFixture.Q(Vector3.UnitX, off));
        local[TurnIkFixture.ForearmL] = local[TurnIkFixture.ForearmL] with
        {
            Rotation = Quaternion.Normalize(TurnIkFixture.Q(hinge, bend) * reference * TurnIkFixture.Q(-Vector3.UnitZ, -12.6f)),
        };
        return (local, MotionEvaluator.ModelSpace(skeleton, local));
    }

    /// <summary>
    /// An arm's elbow against its anatomical hinge (the forearm's rest -Z as the upper arm carries it): the bend about it in degrees,
    /// forward positive, and how far the forearm swings off its plane.
    /// </summary>
    private static (float Bend, float Off) Hinged(SkeletonDescription skeleton, MotionTransform[] model, bool left)
    {
        var (upper, forearm, hand) = left
            ? (TurnIkFixture.UpperArmL, TurnIkFixture.ForearmL, TurnIkFixture.HandL)
            : (TurnIkFixture.UpperArmR, TurnIkFixture.ForearmR, TurnIkFixture.HandR);
        var axis = Vector3.Normalize(Vector3.Transform(-Vector3.UnitZ, model[upper].Rotation * skeleton.Bones[forearm].Reference.Rotation));
        var along = Vector3.Normalize(model[forearm].Position - model[upper].Position);
        var lower = Vector3.Normalize(model[hand].Position - model[forearm].Position);
        var flat = lower - axis * Vector3.Dot(lower, axis);
        return (MathF.Atan2(Vector3.Dot(Vector3.Cross(along, flat), axis), Vector3.Dot(along, flat)) * 180 / MathF.PI,
            MathF.Asin(Math.Clamp(MathF.Abs(Vector3.Dot(lower, axis)), 0, 1)) * 180 / MathF.PI);
    }

    /// <summary>The synthetic human at rest with the left upper arm twisted so the elbow bends forward, and the elbow bent 60° past its rest bend.</summary>
    private static MotionTransform[] BentArm(SkeletonDescription skeleton)
    {
        var local = TurnIkFixture.Rest(skeleton);
        local[TurnIkFixture.UpperArmL] = local[TurnIkFixture.UpperArmL] with
        {
            Rotation = Quaternion.Normalize(local[TurnIkFixture.UpperArmL].Rotation * TurnIkFixture.Q(Vector3.UnitX, -90)),
        };
        local[TurnIkFixture.ForearmL] = local[TurnIkFixture.ForearmL] with
        {
            Rotation = Quaternion.Normalize(local[TurnIkFixture.ForearmL].Rotation * TurnIkFixture.Q(-Vector3.UnitZ, 60)),
        };
        return local;
    }

    /// <summary>The left arm's plane: the normal of shoulder, elbow and wrist.</summary>
    private static Vector3 Plane(MotionTransform[] model)
    {
        var (shoulder, elbow, hand) = (model[TurnIkFixture.UpperArmL].Position, model[TurnIkFixture.ForearmL].Position, model[TurnIkFixture.HandL].Position);
        return Vector3.Normalize(Vector3.Cross(elbow - shoulder, hand - elbow));
    }

    /// <summary>Two model poses alike within 0.01 mm and 0.01°.</summary>
    private static bool Matches(MotionTransform[] a, MotionTransform[] b) =>
        a.Length == b.Length && a.Select((t, i) => Vector3.Distance(t.Position, b[i].Position) < 1e-5f && TurnIkFixture.Degrees(t.Rotation, b[i].Rotation) < .01f).All(ok => ok);

    /// <summary>Points spread evenly over a ball's surface, with outward normals.</summary>
    private static (Vector3[] Points, Vector3[] Normals) Ball(Vector3 centre, float radius, int count)
    {
        var normals = new Vector3[count];
        var golden = MathF.PI * (3 - MathF.Sqrt(5));
        for (var i = 0; i < count; i++)
        {
            var y = 1 - 2 * (i + .5f) / count;
            var ring = MathF.Sqrt(1 - y * y);
            normals[i] = new Vector3(ring * MathF.Cos(golden * i), y, ring * MathF.Sin(golden * i));
        }
        return ([.. normals.Select(n => centre + n * radius)], normals);
    }

    private static float Degrees(Vector3 a, Vector3 b) =>
        MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1, 1)) * 180 / MathF.PI;

    /// <summary>
    /// An upper arm scaled to 1.2, the hips moved 2 cm up and the back turned 10°, with their carries on and off, a turn whose
    /// bone carries only its move with a non-uniform scale carried on its own, and everything carried with non-uniform scales.
    /// </summary>
    private static List<(string Name, Dictionary<string, PhysicsPlusBone> Plus)> Profiles() =>
    [
        ("carried", new(StringComparer.Ordinal)
        {
            ["j_ude_a_l"] = Change(scale: new Vector3(1.2f), carryScale: true),
            ["j_kosi"] = Change(move: new Vector3(0, .02f, 0), carryMove: true),
            ["j_sebo_b"] = Change(turn: new Vector3(0, 0, 10), carryTurn: true),
        }),
        ("not carried", new(StringComparer.Ordinal)
        {
            ["j_ude_a_l"] = Change(scale: new Vector3(1.2f)),
            ["j_kosi"] = Change(move: new Vector3(0, .02f, 0)),
            ["j_sebo_b"] = Change(turn: new Vector3(0, 0, 10)),
        }),
        ("move carried, turn not", new(StringComparer.Ordinal)
        {
            ["j_sebo_b"] = Change(move: new Vector3(.01f, 0, 0), turn: new Vector3(10, 0, 0), carryMove: true),
            ["j_ude_a_l"] = Change(scale: new Vector3(1.2f, 1, 1.1f), child: new Vector3(1.1f, 1, 1), carryScale: true),
            ["j_kubi"] = Change(turn: new Vector3(0, 15, 0)),
        }),
        ("all carried", new(StringComparer.Ordinal)
        {
            ["j_sebo_b"] = Change(new Vector3(.01f, .02f, 0), new Vector3(5, 10, 0), new Vector3(1.1f, 1, .95f), carryMove: true, carryTurn: true, carryScale: true),
            ["j_ude_a_l"] = Change(scale: new Vector3(1.2f), turn: new Vector3(0, 0, -20), carryMove: true, carryTurn: true, carryScale: true),
            ["j_kosi"] = Change(move: new Vector3(0, .02f, 0), carryMove: true, carryTurn: true, carryScale: true),
        }),
    ];

    private static PhysicsPlusBone Change(Vector3 move = default, Vector3 turn = default, Vector3? scale = null, Vector3? child = null, bool carryMove = false,
        bool carryTurn = false, bool carryScale = false) =>
        new(move, turn, scale ?? Vector3.One, child ?? Vector3.One, child != null, carryMove, carryTurn, carryScale);

    /// <summary>A body measured on the skeleton's rest pose shaped by the profile and bust, every skeleton bone stored, with these points.</summary>
    private static ClipBody Measured(SkeletonDescription skeleton, Dictionary<string, PhysicsPlusBone> plus, Vector3 bust,
        params (Vector3 At, Vector3 Normal, ClipPart Part, (string Bone, byte Weight)[] On)[] points)
    {
        var places = PhysicsPose.Reference(PhysicsSkeleton.From(skeleton), plus, bust);
        var bones = skeleton.Bones.Select(bone => new ClipBone(bone.Name, PhysicsSkeleton.ParentName(skeleton, bone.Parent), places[bone.Name].Position,
            places[bone.Name].Rotation, places[bone.Name].Scale)).ToImmutableArray();
        var names = skeleton.Bones.Select(bone => bone.Name).ToList();
        ushort B(int i, (string Bone, byte Weight)[] on) => i < on.Length ? (ushort)names.IndexOf(on[i].Bone) : (ushort)0;
        byte W(int i, (string Bone, byte Weight)[] on) => i < on.Length ? on[i].Weight : (byte)0;
        var packed = points.Select(p => new ClipPoint(p.At, p.Normal, p.Part, B(0, p.On), B(1, p.On), B(2, p.On), B(3, p.On), W(0, p.On), W(1, p.On), W(2, p.On), W(3, p.On))).ToArray();
        return new ClipBody(ClipBody.CurrentVersion, bones, plus.ToImmutableDictionary(StringComparer.Ordinal), bust, ClipBody.Pack(packed));
    }

    private static MotionTransform[] Shaped(ClipRig rig, SkeletonDescription skeleton, MotionTransform[] local)
    {
        var shaped = new MotionTransform[local.Length];
        rig.Shape(local, shaped);
        return MotionEvaluator.ModelSpace(skeleton, shaped);
    }

    private static (Vector3[] At, Vector3[] Normals) Posed(ClipRig rig, MotionTransform[] model, ClipPart part)
    {
        var at = new Vector3[rig.Count(part)];
        var normals = new Vector3[at.Length];
        rig.Pose(model, part, at, normals);
        return (at, normals);
    }

    private static PhysicsFrame Frame(MotionTransform model) => new(model.Position, model.Rotation, model.Scale);

    /// <summary>Every bone's model place matches the reference's within 0.1 mm, 0.05° and a scale of 1e-4.</summary>
    private static bool Same(SkeletonDescription skeleton, MotionTransform[] model, Dictionary<string, PhysicsFrame> reference) =>
        skeleton.Bones.Select((bone, b) => reference[bone.Name] is var want && Vector3.Distance(model[b].Position, want.Position) < 1e-4f &&
                                           TurnIkFixture.Degrees(model[b].Rotation, want.Rotation) < .05f &&
                                           Vector3.Distance(model[b].Scale, want.Scale) < 1e-4f).All(ok => ok);

    /// <summary>Two rotations alike within <paramref name="tolerance"/> on every component, either sign.</summary>
    private static bool Close(Quaternion a, Quaternion b, float tolerance)
    {
        static float Most(Quaternion q) => MathF.Max(MathF.Max(MathF.Abs(q.X), MathF.Abs(q.Y)), MathF.Max(MathF.Abs(q.Z), MathF.Abs(q.W)));
        return MathF.Min(Most(a - b), Most(a + b)) < tolerance;
    }

    /// <summary>The synthetic human of the Turn IK tests, with a body mod's hand bone, a skirt bone and a body mod's finger bone.</summary>
    private static PhysicsSkeleton Skeleton() => PhysicsSkeleton.From(TurnIkFixture.Body(), otherParents: new Dictionary<string, string>
    {
        ["iv_te_twist_l"] = "j_te_l", ["j_sk_f_a_l"] = "j_kosi", ["iv_hito_x_l"] = "j_hito_b_l",
    });

    /// <summary>The skeleton at rest with the left hand moved, turned and scaled, and places for the added bones.</summary>
    private static Dictionary<string, PhysicsFrame> Pose(PhysicsSkeleton skeleton)
    {
        var pose = PhysicsBody.RestPose(skeleton);
        pose["j_te_l"] = new PhysicsFrame(new Vector3(-.5f, 1.3f, .1f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .4f), new Vector3(1.1f, 1, .9f));
        pose["iv_te_twist_l"] = PhysicsFrame.Rest(new Vector3(-.52f, 1.3f, .1f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f));
        pose["j_sk_f_a_l"] = PhysicsFrame.Rest(new Vector3(.1f, .9f, .1f), Quaternion.Identity);
        return pose;
    }

    private static (Vector3 At, (string Bone, float Weight)[] On) P(Vector3 at, params (string Bone, float Weight)[] on) => (at, on);

    /// <summary>A measured body of these points, each on its bones heaviest first, each with its own normal.</summary>
    private static PhysicsBody Made(string[] bones, IReadOnlyDictionary<string, PhysicsFrame> pose, params (Vector3 At, (string Bone, float Weight)[] On)[] points)
    {
        var pointBones = new int[points.Length * PhysicsBody.Influences];
        var weights = new float[pointBones.Length];
        Array.Fill(pointBones, -1);
        for (var p = 0; p < points.Length; p++)
            for (var i = 0; i < points[p].On.Length; i++)
            {
                pointBones[p * PhysicsBody.Influences + i] = Array.IndexOf(bones, points[p].On[i].Bone);
                weights[p * PhysicsBody.Influences + i] = points[p].On[i].Weight;
            }
        return PhysicsBody.Of(bones, points.Select(p => p.At).ToArray(), pointBones, weights, new float[points.Length], pose,
            points.Select((_, i) => Vector3.Normalize(new Vector3(1, i % 7, 2))).ToArray());
    }

    private static ClipPoint[] Captured(PhysicsBody body, PhysicsSkeleton skeleton) =>
        ClipBodies.Points(ClipCapture.From(body, skeleton, null, Vector3.One, Driven));
}
