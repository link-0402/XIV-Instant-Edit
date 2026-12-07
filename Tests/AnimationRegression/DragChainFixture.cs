using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Pose;

/// <summary>The chain a gizmo drag bends: a strand up to where the skeleton forks or the head, never the body or the face; pins keep their own.</summary>
internal static class DragChainFixture
{
    public static void Run(Action<bool, string> check)
    {
        var body = Body();
        var index = MotionEvaluator.Index(body);
        string[] Drag(SkeletonDescription skeleton, string bone) =>
            [.. PinChains.DragChain(skeleton, MotionEvaluator.Index(skeleton), bone).Bones.Select(b => skeleton.Bones[b].Name)];
        string[] Pin(string bone) => [.. PinChains.Chain(body, new MotionPin(bone)).Bones.Select(b => body.Bones[b].Name)];

        check(Drag(body, "n_sippo_d").SequenceEqual(["n_sippo_a", "n_sippo_b", "n_sippo_c"]) && Pin("n_sippo_d").SequenceEqual(["n_sippo_b", "n_sippo_c"]),
            "a tail drag bends the whole tail up to the hips; a pin on it keeps bending two bones");
        check(Drag(body, "j_ex_h_c").SequenceEqual(["j_ex_h_a", "j_ex_h_b"]), "a hair strand bends up to the head, not the head or the neck");
        check(Drag(body, "j_mimi_l").SequenceEqual(["j_kubi", "j_kao"]), "a bone right on the head bends as far as a pin would, so it never slides");
        check(Drag(body, "j_hito_c_l").SequenceEqual(["j_hito_a_l", "j_hito_b_l"]), "a finger bends up to the hand");
        check(Drag(body, "j_asi_e_l").SequenceEqual(Pin("j_asi_e_l")) && Drag(body, "j_asi_c_l").SequenceEqual(Pin("j_asi_c_l")) &&
              Drag(body, "j_ude_b_l").SequenceEqual(Pin("j_ude_b_l")),
            "toes, a calf and an elbow bend as far as a pin would: a strand never runs on through a limb");
        check(Drag(body, "j_sebo_c").SequenceEqual(["j_sebo_a", "j_sebo_b"]) && Drag(body, "j_mune_l").SequenceEqual(["j_sebo_a", "j_sebo_b"]),
            "the chest and a breast bend the back; a breast with no bones of its own doesn't fork the back");
        bool Same(PinChain a, PinChain b) => a.End == b.End && a.Shape == b.Shape && a.Root == b.Root && a.Mid == b.Mid && a.Bones.SequenceEqual(b.Bones);
        check(Same(PinChains.DragChain(body, index, "j_te_l"), PinChains.Chain(body, index, new MotionPin("j_te_l"))) &&
              PinChains.DragChain(body, index, "j_asi_d_l").Shape == PinChainShape.Limb,
            "a hand or a foot bends its limb as a pin does");
        check(new[] { "j_sebo_a", "j_kosi", "n_hara" }.All(b => PinChains.DragChain(body, index, b).Shape == PinChainShape.None),
            "a bone right under the body has nothing to bend");
        check(Same(PoseEdits.Limb(body, "n_sippo_d").Chain, PinChains.DragChain(body, index, "n_sippo_d")), "the gizmo's drag bends the drag chain");

        // A face: the jaw and what hangs from it bend; never the face itself, and a tongue never bends the jaw.
        var face = Face();
        check(Drag(face, "j_f_dlip_02_l").SequenceEqual(["j_f_ago", "j_f_dlip_01_l"]) && Drag(face, "j_f_dlip_01_l").SequenceEqual(["j_f_ago"]) &&
              Drag(face, "j_f_bero_03").SequenceEqual(["j_f_bero_01", "j_f_bero_02"]) && Drag(face, "j_f_bero_02").SequenceEqual(["j_f_bero_01"]),
            "a lower lip bends the jaw; the tongue bends only the tongue");
        check(new[] { "j_f_ago", "j_f_mayu_l", "j_f_face", "j_f_bero_01" }.All(b => PinChains.DragChain(face, MotionEvaluator.Index(face), b).Shape == PinChainShape.None),
            "a bone right under the face, and the tongue's base, have nothing to bend");
        TongueSlides(check, face);

        // A hair skeleton of its own: a long strand from the head bends whole.
        var hair = Hair();
        check(Drag(hair, "j_ex_h_e").SequenceEqual(["j_ex_h_a", "j_ex_h_b", "j_ex_h_c", "j_ex_h_d"]) && Drag(hair, "j_ex_s_b").SequenceEqual(["j_ex_s_a"]),
            "a hair skeleton's strand bends whole, up to the head");

        // The tail drag lands near its aim, bending every bone.
        var start = body.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
        var model = MotionEvaluator.ModelSpace(body, start);
        var (chain, rest) = PoseEdits.Limb(body, "n_sippo_d");
        // Within the tail's reach: 25.5 cm from its first joint, the tail 30 cm long.
        var aim = model[index["n_sippo_d"]].Position + new Vector3(.1f, .08f, .08f);
        var local = start.ToArray();
        PinSolver.Reach(body, local, model, chain, aim, rest, 1);
        var landed = MotionEvaluator.ModelSpace(body, local)[index["n_sippo_d"]].Position;
        check(Vector3.Distance(landed, aim) < .005f && chain.Bones.All(b => local[b].Rotation != start[b].Rotation),
            $"a tail drag lands near the aim, turning every tail bone (off by {Vector3.Distance(landed, aim) * 1000:0.0} mm)");
    }

    // The tongue's tip dragged out of the mouth: past the tongue's reach its base slides by the rest, the jaw never turns or moves.
    private static void TongueSlides(Action<bool, string> check, SkeletonDescription face)
    {
        var index = MotionEvaluator.Index(face);
        int jaw = index["j_f_ago"], root = index["j_f_bero_01"], tip = index["j_f_bero_03"];
        var chain = PinChains.DragChain(face, index, "j_f_bero_03");
        (Vector3 Slide, MotionTransform[] Local, Vector3 Landed) Solve(MotionTransform[] start, Vector3 aim)
        {
            var local = start.ToArray();
            var model = MotionEvaluator.ModelSpace(face, local);
            var slide = PinSolver.ReachSliding(face, local, model, chain, aim);
            return (slide, local, MotionEvaluator.ModelSpace(face, local)[tip].Position);
        }
        var rest = face.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
        var restTip = MotionEvaluator.ModelSpace(face, rest)[tip].Position;

        // Straight out, 3 cm past a tongue 2 cm long.
        var outAim = restTip + new Vector3(0, 0, .03f);
        var (slide, local, landed) = Solve(rest, outAim);
        check(Vector3.Distance(landed, outAim) < .0005f && Vector3.Distance(slide, new Vector3(0, 0, .03f)) < .0005f &&
              local[root].Position != rest[root].Position && local[jaw] == rest[jaw],
            $"a tongue dragged out of the mouth slides its base and lands on the aim, the jaw untouched (off by {Vector3.Distance(landed, outAim) * 1000:0.0} mm)");

        // Within reach the tongue only bends.
        var nearAim = restTip + new Vector3(0, -.008f, -.006f);
        (slide, local, landed) = Solve(rest, nearAim);
        check(Vector3.Distance(landed, nearAim) < .0005f && slide == Vector3.Zero && local[root].Position == rest[root].Position && local[jaw] == rest[jaw],
            "a tongue aimed within its reach bends without sliding");

        // A tongue already moved down slides on from where it is.
        var lowered = rest.ToArray();
        lowered[root] = lowered[root] with { Position = lowered[root].Position + new Vector3(0, -.01f, 0) };
        var loweredAim = MotionEvaluator.ModelSpace(face, lowered)[tip].Position + new Vector3(0, 0, .03f);
        (slide, local, landed) = Solve(lowered, loweredAim);
        check(Vector3.Distance(landed, loweredAim) < .0005f && Vector3.Distance(slide, new Vector3(0, 0, .03f)) < .0005f && local[jaw] == rest[jaw],
            "a tongue whose base was moved slides on from there");
    }

    // HipDragFixture's body with a neck, a head, an ear and a hair strand on it, fingers on the left hand and a breast on the back.
    private static SkeletonDescription Body()
    {
        var body = HipDragFixture.Body();
        const int Chest = 15, SpineB = 14, HandL = 19, Neck = 28, Head = 29;
        return body with
        {
            Bones = body.Bones.AddRange(
                new SkeletonBone("j_kubi", Chest, 0, T(new Vector3(0, .15f, 0))),
                new SkeletonBone("j_kao", Neck, 0, T(new Vector3(0, .1f, 0))),
                new SkeletonBone("j_ex_h_a", Head, 0, T(new Vector3(0, .05f, -.05f))),
                new SkeletonBone("j_ex_h_b", 30, 0, T(new Vector3(0, -.05f, 0))),
                new SkeletonBone("j_ex_h_c", 31, 0, T(new Vector3(0, -.05f, 0))),
                new SkeletonBone("j_mimi_l", Head, 0, T(new Vector3(.06f, .05f, 0))),
                new SkeletonBone("j_hito_a_l", HandL, 0, T(new Vector3(.08f, 0, 0))),
                new SkeletonBone("j_hito_b_l", 34, 0, T(new Vector3(.03f, 0, 0))),
                new SkeletonBone("j_hito_c_l", 35, 0, T(new Vector3(.02f, 0, 0))),
                new SkeletonBone("j_oya_a_l", HandL, 0, T(new Vector3(.03f, 0, .02f))),
                new SkeletonBone("j_oya_b_l", 37, 0, T(new Vector3(.03f, 0, 0))),
                new SkeletonBone("j_mune_l", SpineB, 0, T(new Vector3(.05f, .05f, .08f)))),
        };
    }

    private static SkeletonDescription Face() => new("face", "face-fingerprint",
    [
        new("j_kao", -1, 0, T(Vector3.Zero)),
        new("j_f_face", 0, 0, T(Vector3.Zero)),
        new("j_f_ago", 1, 0, T(new Vector3(0, -.03f, .02f))),
        new("j_f_dlip_01_l", 2, 0, T(new Vector3(.005f, -.01f, .03f))),
        new("j_f_dlip_02_l", 3, 0, T(new Vector3(.01f, 0, 0))),
        new("j_f_bero_01", 2, 0, T(new Vector3(0, 0, .01f))),
        new("j_f_bero_02", 5, 0, T(new Vector3(0, 0, .01f))),
        new("j_f_bero_03", 6, 0, T(new Vector3(0, 0, .01f))),
        new("j_f_mayu_l", 1, 0, T(new Vector3(.02f, .04f, .05f))),
    ], [], [], []);

    private static SkeletonDescription Hair() => new("hair", "hair-fingerprint",
    [
        new("j_kao", -1, 0, T(Vector3.Zero)),
        new("j_ex_h_a", 0, 0, T(new Vector3(0, .05f, -.05f))),
        new("j_ex_h_b", 1, 0, T(new Vector3(0, -.05f, 0))),
        new("j_ex_h_c", 2, 0, T(new Vector3(0, -.05f, 0))),
        new("j_ex_h_d", 3, 0, T(new Vector3(0, -.05f, 0))),
        new("j_ex_h_e", 4, 0, T(new Vector3(0, -.05f, 0))),
        new("j_ex_s_a", 0, 0, T(new Vector3(.05f, 0, 0))),
        new("j_ex_s_b", 6, 0, T(new Vector3(0, -.05f, 0))),
    ], [], [], []);

    private static BoneTransform T(Vector3 position) => new(position, Quaternion.Identity, Vector3.One);
}
