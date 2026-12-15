using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Use for's carry of a baked face to another face folder (<see cref="FaceTransfer"/>): turns kept in head space whatever a bone's rest axes,
/// own moves carried through the parents' base frames and scaled by the chain's length, bones matched by name, and the cases it refuses. The rigs
/// turn about different axes on purpose (parents about Y, rest differences about Z, the motion about X), so a turn composed in the wrong order fails.
/// </summary>
internal static class FaceTransferFixture
{
    private const int Samples = 5;

    public static void Run(Action<bool, string> check)
    {
        var saver = SaverRig();
        var other = OtherRig();
        var saverBase = Still(saver);
        var otherBase = Still(other);
        var face = Face(saver);
        var carried = FaceTransfer.Transfer(face, saverBase, otherBase);
        check(carried != null && ReferenceEquals(carried.Skeleton, other) && carried.Samples == face.Samples && carried.Duration == face.Duration,
            "face transfer: the carried face is on the other face's skeleton, as long as the saved face");
        if (carried == null)
            return;

        // The jaw turns the same way in head space, though its rest axes differ there (Z) under a parent resting about Y.
        var turned = Enumerable.Range(0, Samples).All(i => Angle(
            HeadOf(saver, b => face.Get(i, b).Rotation, "j_f_ago") * Quaternion.Inverse(HeadOf(saver, b => saverBase.Get(0, b).Rotation, "j_f_ago")),
            HeadOf(other, b => carried.Get(i, b).Rotation, "j_f_ago") * Quaternion.Inverse(HeadOf(other, b => otherBase.Get(0, b).Rotation, "j_f_ago"))) < 0.0002f);
        check(turned, "face transfer: a bone turns in head space as it turned on the saver's face, whatever its rest axes");
        // The jaw's turn copied in its own frame (as an Offset layer applies it) would turn it elsewhere: the rigs tell the two apart.
        var jaw = Bone(saver, "j_f_ago");
        var local = Quaternion.Inverse(saverBase.Get(0, jaw).Rotation) * face.Get(Samples - 1, jaw).Rotation;
        var naive = otherBase.Get(0, Bone(other, "j_f_ago")).Rotation * local;
        check(Angle(naive, carried.Get(Samples - 1, Bone(other, "j_f_ago")).Rotation) > 1 * MathF.PI / 180,
            "face transfer: the fixture's turn differs from one copied in the bone's own frame");

        // The tongue base rides the jaw (no turn of its own): its rotation stays the other face's; the next bone doesn't move at all.
        check(Enumerable.Range(0, Samples).All(i => Angle(carried.Get(i, Bone(other, "j_f_bero_01")).Rotation, otherBase.Get(0, Bone(other, "j_f_bero_01")).Rotation) < 0.00001f &&
                                                     carried.Get(i, Bone(other, "j_f_bero_02")) == otherBase.Get(0, Bone(other, "j_f_bero_02"))),
            "face transfer: a bone that only rides its parent keeps the other face's local");

        // Own moves go from the saver's parent frame into the other face's through head space, times the chain's length ratio.
        check(Moved(carried, otherBase, saver, other, "j_f_bero_01", "j_f_ago", 2.5f, u => new Vector3(0, 0, .004f * u)),
            "face transfer: a move is carried through the parents' base frames and scaled by the length of the chain below it");
        check(Moved(carried, otherBase, saver, other, "j_f_bero_03", "j_f_bero_02", 3, u => new Vector3(.002f * u, 0, 0)),
            "face transfer: a bone without descendants scales its move by its own offset");
        check(Moved(carried, otherBase, saver, other, "j_f_dot", "j_f_face", 1, u => new Vector3(0, .001f * u, 0)),
            "face transfer: a bone with no length moves 1:1");

        // Turns down a chain in the same sample (the jaw, the tongue base and its next link each about another axis): each keeps its
        // head-space turn, so each bone is made local against its parent as built in that sample, not as it rests.
        var chain = WithScale(saver, "j_f_bero_03", .5f);
        var chainBase = Still(chain);
        var twisting = Twisting(chain);
        check(FaceTransfer.Transfer(twisting, chainBase, otherBase) is { } twisted && new[] { "j_f_ago", "j_f_bero_01", "j_f_bero_02" }.All(name =>
                Enumerable.Range(0, Samples).All(i => Angle(
                    HeadOf(chain, b => twisting.Get(i, b).Rotation, name) * Quaternion.Inverse(HeadOf(chain, b => chainBase.Get(0, b).Rotation, name)),
                    HeadOf(other, b => twisted.Get(i, b).Rotation, name) * Quaternion.Inverse(HeadOf(other, b => otherBase.Get(0, b).Rotation, name))) < 0.0002f)),
            "face transfer: bones turning under turning parents keep their head-space turns");
        // The tip grows to 1.2 times its base along X on a saver whose tip rests at half size: the other face's tip grows by that ratio.
        check(FaceTransfer.Transfer(twisting, chainBase, otherBase) is { } grown && Enumerable.Range(0, Samples).All(i =>
                Vector3.Distance(grown.Get(i, Bone(other, "j_f_bero_03")).Scale, new Vector3(1 + .2f * i / (Samples - 1), 1, 1)) < 1e-5f),
            "face transfer: a bone's scale changes by the saved face's ratio to its base, on the other face's base");

        check(new[] { "j_kao", "j_f_face", "j_zer_a_l", "j_f_mayu_l" }.All(name =>
                Enumerable.Range(0, Samples).All(i => carried.Get(i, Bone(other, name)) == otherBase.Get(0, Bone(other, name)))),
            "face transfer: bones the saved face lacks or doesn't move keep the other face's base, and bones only it has are left out");

        var floating = WithFloats(Still(other));
        var withFloats = FaceTransfer.Transfer(face, saverBase, floating);
        check(withFloats is { FloatTracks: 1, BlendHint: 1, TrackFloats: { Length: Samples } values } && values.All(v => v == .7f) &&
              withFloats.SourceTracks.SequenceEqual(floating.SourceTracks),
            "face transfer: the carried face keeps the other face's tracks, blend hint and float values");

        // Refusals: a base that moves or lasts longer than a pose, a rig without the face root, one without any bone the face moves.
        check(FaceTransfer.Transfer(face, saverBase, Moving(other)) == null && FaceTransfer.Transfer(face, Moving(saver), otherBase) == null,
            "face transfer: a moving base gives none");
        check(FaceTransfer.Transfer(face, saverBase, Still(other, 10)) == null && !FaceTransfer.Still(Still(other, 10)),
            "face transfer: a still base longer than a pose gives none");
        var tipless = FaceTransfer.Transfer(face, saverBase, Still(Without(other, "j_f_bero_03")));
        var old = Still(Rig("old-face", [("j_kao", -1, new Vector3(0, 1, 0), Root), ("j_f_mayu_l", 0, new Vector3(.02f, .04f, .05f), Quaternion.Identity)]));
        // A file's own noise on a bone the old rig shares (0.01 degrees) is no motion it could show.
        var jittered = Face(saver);
        var brow = Bone(saver, "j_f_mayu_l");
        jittered.Set(2, brow, jittered.Get(2, brow) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(.01f)) * jittered.Get(2, brow).Rotation });
        check(tipless != null && tipless.Bones == other.Bones.Length - 1 &&
              FaceTransfer.Transfer(face, saverBase, old) == null && FaceTransfer.Transfer(jittered, saverBase, old) == null,
            "face transfer: a rig without some bones the face moves takes the others; one without any, noise aside, gives none");

        // The same turns stored with the other sign (another file's choice) give the same face, sign for sign.
        var flipped = Face(saver);
        for (var i = 0; i < Samples; i++)
            flipped.Set(i, jaw, flipped.Get(i, jaw) with { Rotation = -flipped.Get(i, jaw).Rotation });
        check(FaceTransfer.Transfer(flipped, saverBase, otherBase) is { } again && Enumerable.Range(0, Samples).All(i => Enumerable.Range(0, other.Bones.Length).All(b =>
                  Vector4.Distance(Components(again.Get(i, b).Rotation), Components(carried.Get(i, b).Rotation)) < 1e-5f)),
            "face transfer: a saved face storing its turns with the other sign gives the same rotations");
        check(FaceTransfer.Transfer(face, saverBase, Still(Renamed(other, "j_kao", "n_root"))) == null,
            "face transfer: a rig without the face root gives none");

        // The game's still faces move a little between their two samples (up to 0.056 degrees): still, and the same as a face made from them.
        var noisy = Still(saver);
        noisy.Set(1, jaw, noisy.Get(1, jaw) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(.056f)) * noisy.Get(1, jaw).Rotation });
        check(FaceTransfer.Still(noisy) && !FaceTransfer.Differs(noisy, saverBase) && FaceTransfer.Differs(face, saverBase),
            "face transfer: a face is still, and the same as its base, within the game's own noise; a moving face differs");

        // Closest: a face made from a base whose brow rests turned 8 degrees, its jaw opening 20. The base itself wins over one with the brow half
        // as turned, and over one with the brow at rest but the jaw held at the face's mean opening, which counting the moving bones would pick.
        var browed = Turned(Face(saver), "j_f_mayu_l", Vector3.UnitY, 8);
        var made = Turned(Still(saver), "j_f_mayu_l", Vector3.UnitY, 8);
        var half = Turned(Still(saver), "j_f_mayu_l", Vector3.UnitY, 4);
        var open = Turned(Still(saver), "j_f_ago", Vector3.UnitX, 10);
        check(FaceTransfer.Closest(browed, [half, open, made]) == 2 && FaceTransfer.Closest(browed, [made, half, open]) == 0,
            "face transfer: the closest still face matches the saved face's rest bones");
        check(Closest(browed, [open, made]) is [_, var openScore, var madeScore] && madeScore < .0001f && openScore > Radians(7),
            "face transfer: the bones the face moves count for no candidate");
        check(FaceTransfer.Closest(browed, [made, Turned(Still(saver), "j_f_mayu_l", Vector3.UnitY, 8)]) == 0,
            "face transfer: of equally close still faces the earlier wins");
        check(FaceTransfer.Closest(browed, [Still(other), Moving(saver), made]) == 2 && FaceTransfer.Closest(browed, [Still(other), Moving(saver)]) == -1,
            "face transfer: a moving face or one on another skeleton isn't a candidate; none left gives none");
        check(FaceTransfer.Closest(Still(saver), [Still(saver), Still(saver)]) == -1,
            "face transfer: with every bone at rest in the face and the candidates, nothing is closest");
    }

    /// <summary><see cref="FaceTransfer.Closest"/>'s pick, then each counted candidate's score by its index.</summary>
    private static float[] Closest(MotionClip face, MotionClip[] candidates)
    {
        var scores = new float[candidates.Length + 1];
        scores[0] = FaceTransfer.Closest(face, candidates, (at, score) => scores[at + 1] = score);
        return scores;
    }

    /// <summary><paramref name="clip"/> with <paramref name="name"/> turned <paramref name="degrees"/> about <paramref name="axis"/> in its own frame in every sample.</summary>
    private static MotionClip Turned(MotionClip clip, string name, Vector3 axis, float degrees)
    {
        var b = Bone(clip.Skeleton, name);
        for (var i = 0; i < clip.Samples; i++)
            clip.Set(i, b, clip.Get(i, b) with { Rotation = clip.Get(i, b).Rotation * Quaternion.CreateFromAxisAngle(axis, Radians(degrees)) });
        return clip;
    }

    /// <summary>
    /// Whether <paramref name="name"/> moved by <paramref name="move"/> (in the saver's parent frame, at each sample's share of the clip) went
    /// over through <paramref name="parent"/>'s base head rotations on both rigs, times <paramref name="k"/>, onto the other face's base position.
    /// </summary>
    private static bool Moved(MotionClip carried, MotionClip otherBase, SkeletonDescription saver, SkeletonDescription other, string name, string parent,
        float k, Func<float, Vector3> move)
    {
        var from = HeadOf(saver, b => saver.Bones[b].Reference.Rotation, parent);
        var to = HeadOf(other, b => other.Bones[b].Reference.Rotation, parent);
        var bone = Bone(other, name);
        return Enumerable.Range(0, Samples).All(i =>
        {
            var expected = otherBase.Get(0, bone).Position + k * Vector3.Transform(Vector3.Transform(move(i / (float)(Samples - 1)), from), Quaternion.Inverse(to));
            return Vector3.Distance(carried.Get(i, bone).Position, expected) < 1e-6f;
        });
    }

    /// <summary>The saver's face rig: the jaw rests about Z under a face bone resting about Y, a tongue of two 1 cm links.</summary>
    private static SkeletonDescription SaverRig() => Rig("saver-face",
    [
        ("j_kao", -1, new Vector3(0, 1.5f, 0), Root),
        ("j_f_face", 0, new Vector3(0, .05f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(20))),
        ("j_f_ago", 1, new Vector3(0, -.03f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(10))),
        ("j_f_bero_01", 2, new Vector3(0, .005f, .015f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(5))),
        ("j_f_bero_02", 3, new Vector3(0, 0, .01f), Quaternion.Identity),
        ("j_f_bero_03", 4, new Vector3(0, 0, .01f), Quaternion.Identity),
        ("j_f_mayu_l", 1, new Vector3(.02f, .04f, .05f), Quaternion.Identity),
        ("j_f_dot", 1, Vector3.Zero, Quaternion.Identity),
        ("j_f_saver_only", 1, new Vector3(.01f, 0, 0), Quaternion.Identity),
    ]);

    /// <summary>Another race's face rig, its bones in another order: other rest axes, a tongue of 2 and 3 cm links, a bone the saver lacks.</summary>
    private static SkeletonDescription OtherRig() => Rig("other-face",
    [
        ("j_kao", -1, new Vector3(0, .8f, 0), Root),
        ("j_f_face", 0, new Vector3(0, .04f, .015f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(35))),
        ("j_zer_a_l", 1, new Vector3(.03f, .06f, 0), Quaternion.Identity),
        ("j_f_mayu_l", 1, new Vector3(.015f, .03f, .04f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(3))),
        ("j_f_dot", 1, Vector3.Zero, Quaternion.Identity),
        ("j_f_ago", 1, new Vector3(0, -.025f, .018f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(30))),
        ("j_f_bero_01", 5, new Vector3(0, .004f, .012f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(12))),
        ("j_f_bero_02", 6, new Vector3(0, 0, .02f), Quaternion.Identity),
        ("j_f_bero_03", 7, new Vector3(0, 0, .03f), Quaternion.Identity),
    ]);

    private static readonly Quaternion Root = Quaternion.Normalize(new Quaternion(.7071f, 0, .7071f, 0));

    private static SkeletonDescription Rig(string name, (string Name, short Parent, Vector3 Position, Quaternion Rotation)[] bones) =>
        new(name, name + "-fingerprint", [.. bones.Select(b => new SkeletonBone(b.Name, b.Parent, 0, new BoneTransform(b.Position, b.Rotation, Vector3.One)))], [], [], []);

    /// <summary>A rig without <paramref name="name"/>, a leaf.</summary>
    private static SkeletonDescription Without(SkeletonDescription rig, string name) =>
        rig with { Fingerprint = rig.Fingerprint + "-" + name, Bones = rig.Bones.RemoveAt(Bone(rig, name)) };

    private static SkeletonDescription Renamed(SkeletonDescription rig, string name, string to) =>
        rig with { Fingerprint = rig.Fingerprint + "-" + to, Bones = rig.Bones.SetItem(Bone(rig, name), rig.Bones[Bone(rig, name)] with { Name = to }) };

    /// <summary>A still face at rest, two samples over <paramref name="frames"/> frames, as the game's are.</summary>
    private static MotionClip Still(SkeletonDescription rig, int frames = 1)
    {
        var pose = rig.Bones.Select(b => b.Reference).ToArray();
        return MotionClip.FromPoses(rig, frames / (float)TimelineDocument.Fps, [pose, pose]);
    }

    /// <summary>A base on <paramref name="rig"/> whose jaw turns between its samples.</summary>
    private static MotionClip Moving(SkeletonDescription rig)
    {
        var clip = Still(rig);
        var b = Bone(rig, "j_f_ago");
        clip.Set(1, b, clip.Get(1, b) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(5)) * clip.Get(1, b).Rotation });
        return clip;
    }

    /// <summary><paramref name="clip"/> again with a float track held at 0.7, three tracks and an additive blend hint.</summary>
    private static MotionClip WithFloats(MotionClip clip)
    {
        var rig = clip.Skeleton with { FloatNames = ["f"], ReferenceFloats = [0f] };
        var copy = new MotionClip(rig, clip.Duration, clip.Samples, Enumerable.Repeat(.7f, clip.Samples).ToArray(), 1)
            { SourceTracks = [0, 5, 6], BlendHint = 1 };
        for (var i = 0; i < clip.Samples; i++)
            for (var b = 0; b < clip.Bones; b++)
                copy.Set(i, b, clip.Get(i, b));
        return copy;
    }

    /// <summary>
    /// The saved face: the jaw turns 20 degrees about X, the tongue base slides out 4 mm and its tip 2 mm sideways, a bone of no length rises
    /// 1 mm and a bone only the saver has turns; the rest stays.
    /// </summary>
    private static MotionClip Face(SkeletonDescription rig)
    {
        var poses = new List<BoneTransform[]>();
        for (var i = 0; i < Samples; i++)
        {
            var u = i / (float)(Samples - 1);
            poses.Add([.. rig.Bones.Select(bone =>
            {
                var r = bone.Reference;
                return bone.Name switch
                {
                    "j_f_ago" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(20 * u)) * r.Rotation },
                    "j_f_bero_01" => r with { Position = r.Position + new Vector3(0, 0, .004f * u) },
                    "j_f_bero_03" => r with { Position = r.Position + new Vector3(.002f * u, 0, 0) },
                    "j_f_dot" => r with { Position = r.Position + new Vector3(0, .001f * u, 0) },
                    "j_f_saver_only" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(30 * u)) },
                    _ => r,
                };
            })]);
        }
        return MotionClip.FromPoses(rig, (Samples - 1) / (float)TimelineDocument.Fps, poses);
    }

    /// <summary>
    /// A face turning down the tongue chain: the jaw 20 degrees about X, the tongue base 15 degrees about its own Y and the next link 25
    /// degrees about its own Z, all at once, while the tip grows 1.2 times along X.
    /// </summary>
    private static MotionClip Twisting(SkeletonDescription rig)
    {
        var poses = new List<BoneTransform[]>();
        for (var i = 0; i < Samples; i++)
        {
            var u = i / (float)(Samples - 1);
            poses.Add([.. rig.Bones.Select(bone =>
            {
                var r = bone.Reference;
                return bone.Name switch
                {
                    "j_f_ago" => r with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(20 * u)) * r.Rotation },
                    "j_f_bero_01" => r with { Rotation = r.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(15 * u)) },
                    "j_f_bero_02" => r with { Rotation = r.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(25 * u)) },
                    "j_f_bero_03" => r with { Scale = r.Scale * new Vector3(1 + .2f * u, 1, 1) },
                    _ => r,
                };
            })]);
        }
        return MotionClip.FromPoses(rig, (Samples - 1) / (float)TimelineDocument.Fps, poses);
    }

    /// <summary>A rig whose <paramref name="name"/> rests at <paramref name="scale"/> times its size.</summary>
    private static SkeletonDescription WithScale(SkeletonDescription rig, string name, float scale)
    {
        var bone = rig.Bones[Bone(rig, name)];
        return rig with
        {
            Fingerprint = rig.Fingerprint + "-scaled",
            Bones = rig.Bones.SetItem(Bone(rig, name), bone with { Reference = bone.Reference with { Scale = new Vector3(scale) } }),
        };
    }

    /// <summary>A bone's rotation relative to j_kao, from the local rotations <paramref name="local"/> gives.</summary>
    private static Quaternion HeadOf(SkeletonDescription rig, Func<int, Quaternion> local, string name)
    {
        var head = Quaternion.Identity;
        for (var at = Bone(rig, name); rig.Bones[at].Name != "j_kao"; at = rig.Bones[at].Parent)
            head = local(at) * head;
        return Quaternion.Normalize(head);
    }

    private static int Bone(SkeletonDescription rig, string name) => rig.Bones.Select((b, i) => (b.Name, i)).Single(p => p.Name == name).i;

    private static float Angle(Quaternion a, Quaternion b)
    {
        var turn = Quaternion.Conjugate(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        return 2 * MathF.Asin(MathF.Min(1, new Vector3(turn.X, turn.Y, turn.Z).Length()));
    }

    private static float Radians(float degrees) => degrees * MathF.PI / 180;

    private static Vector4 Components(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
}
