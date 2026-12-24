using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;

/// <summary>
/// A rebuild for another race converts the clip as the game does and plants the feet (user ruling 2026-11-25), and a save moves a
/// whole-body turn the hips carry onto n_hara. Neutral skeletons whose rests differ the way the races' do: 7 degrees at the hips,
/// thigh, ankle and toe, every length 0.93 times as long.
/// </summary>
internal static class RaceConversionFixture
{
    public static void Run(Action<bool, string> check)
    {
        Conversion(check);
        Feet(check);
        UntrackedLegs(check);
        Additive(check);
        OtherParent(check);
        Turn(check);
    }

    private static readonly Quaternion Tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 7 * MathF.PI / 180);
    private const float Ratio = .93f;

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))))) * 180 / MathF.PI;

    private static void Conversion(Action<bool, string> check)
    {
        var turn = Quaternion.CreateFromYawPitchRoll(.4f, .2f, -.3f);
        var value = new BoneTransform(new(.3f, .5f, -.1f), turn, Vector3.One);
        var (sourceRest, targetRest) = (new BoneTransform(new(0, .4f, 0), Quaternion.Identity, Vector3.One), new BoneTransform(new(0, .3f, 0), Tilt, Vector3.One));
        var converted = AnimationRetarget.Convert(value, sourceRest, targetRest);
        check(converted.Rotation == value.Rotation && Vector3.Distance(converted.Position, new(.225f, .375f, -.075f)) < 1e-6f,
            "a race conversion copies the rotation and maps the translation by the rests' lengths, as the game converts a borrowed clip");
        // Live undoes the game's conversion: the converted motion handed back to the clip's own skeleton is the motion.
        static SkeletonDescription S(string name, BoneTransform rest) => new(name, name,
            [new("n_root", -1, 0, new(Vector3.Zero, Quaternion.Identity, Vector3.One)), new("j_te_l", 0, 0, rest)], [], [], []);
        var (from, to) = (S("source", sourceRest), S("target", targetRest));
        var rebuilt = new MotionClip(to, 1, 2);
        for (var s = 0; s < 2; s++)
        {
            rebuilt.Set(s, 0, MotionTransform.Identity);
            rebuilt.Set(s, 1, MotionTransform.From(converted));
        }
        var back = LiveConversion.ToSource(rebuilt, from, [1]).Get(0, 1);
        check(Vector3.Distance(back.Position, value.Position) < 1e-5f && Degrees(back.Rotation, value.Rotation) < .01f,
            "Live hands a converted motion back to the clip's skeleton exactly");
    }

    /// <summary>A leg rig built from model-space rests: the source's, or the other race's (shorter, its hips, thigh, ankle and toe tilted).</summary>
    internal static SkeletonDescription Rig(bool other)
    {
        (string Name, int Parent, Vector3 Position, Quaternion Rotation)[] bones =
        [
            ("n_root", -1, Vector3.Zero, Quaternion.Identity),
            ("n_hara", 0, new(0, 1, 0), Quaternion.Identity),
            ("j_kosi", 1, new(0, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_a_l", 2, new(.1f, .95f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_b_l", 3, new(.1f, .52f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_c_l", 4, new(.1f, .5f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_d_l", 5, new(.1f, .09f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_e_l", 6, new(.1f, .015f, .12f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)),
            ("j_asi_a_r", 2, new(-.1f, .95f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_b_r", 8, new(-.1f, .52f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_c_r", 9, new(-.1f, .5f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_d_r", 10, new(-.1f, .09f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)),
            ("j_asi_e_r", 11, new(-.1f, .015f, .12f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)),
        ];
        var tilted = new HashSet<string> { "j_kosi", "j_asi_a_l", "j_asi_a_r", "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r" };
        var model = bones.Select(b => new MotionTransform(other ? b.Position * Ratio : b.Position,
            other && tilted.Contains(b.Name) ? Quaternion.Normalize(Tilt * b.Rotation) : b.Rotation, Vector3.One)).ToArray();
        var description = new SkeletonDescription(other ? "other" : "source", other ? "other" : "source",
            [.. bones.Select(b => new SkeletonBone(b.Name, (short)b.Parent, 0, new(Vector3.Zero, Quaternion.Identity, Vector3.One)))], [], [], []);
        var local = MotionEvaluator.LocalSpace(description, model);
        return description with { Bones = [.. description.Bones.Select((b, i) => b with { Reference = local[i].ToBone() })] };
    }

    /// <summary>
    /// A pose on <paramref name="rig"/>: the hips <paramref name="drop"/> lower and turned <paramref name="yaw"/> degrees on n_hara, each
    /// foot brought back to its rest spot turned with the body and held flat, the left one lifted by <paramref name="lift"/>.
    /// </summary>
    internal static BoneTransform[] Pose(SkeletonDescription rig, float drop, float yaw, float lift = 0, float tip = 0)
    {
        var index = MotionEvaluator.Index(rig);
        var local = rig.Bones.Select(b => MotionTransform.From(b.Reference)).ToArray();
        var rest = MotionEvaluator.ModelSpace(rig, local);
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * MathF.PI / 180);
        local[index["n_hara"]] = new(local[index["n_hara"]].Position - new Vector3(0, drop, 0), turn, Vector3.One);
        var model = MotionEvaluator.ModelSpace(rig, local);
        foreach (var side in new[] { "l", "r" })
        {
            var foot = "j_asi_d_" + side;
            var chain = PinLayers.Chain(rig, index, new MotionPin(foot));
            var spot = Vector3.Transform(rest[index[foot]].Position, turn) + (side == "l" ? new Vector3(0, lift, 0) : Vector3.Zero);
            PinSolver.Reach(rig, local, model, chain, spot, PinSolver.Rest(rig, index, chain));
            var tipped = side == "l" ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, tip * MathF.PI / 180) : Quaternion.Identity;
            PinSolver.HoldTurn(rig, local, model, index[foot], Quaternion.Normalize(turn * tipped * rest[index[foot]].Rotation));
            PinSolver.HoldTurn(rig, local, model, index["j_asi_e_" + side], Quaternion.Normalize(turn * rest[index["j_asi_e_" + side]].Rotation));
        }
        return [.. local.Select(l => l.ToBone())];
    }

    private static void Feet(Action<bool, string> check)
    {
        var (source, other) = (Rig(false), Rig(true));
        var channels = new AnimationChannels("rig", [], [], [], null, null);
        var convert = new AnimationRetarget(source, other, channels, dropMissing: true, convertsRace: true);
        var restModel = MotionEvaluator.ModelSpace(other, other.Bones.Select(b => MotionTransform.From(b.Reference)).ToArray());
        var index = MotionEvaluator.Index(other);
        foreach (var yaw in new[] { 0f, 170f })
        {
            var pose = Pose(source, .04f, yaw);
            var model = MotionEvaluator.ModelSpace(other, convert.Map(pose).Select(MotionTransform.From).ToArray());
            var sourceModel = MotionEvaluator.ModelSpace(source, pose.Select(MotionTransform.From).ToArray());
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * MathF.PI / 180);
            var worst = new[] { "l", "r" }.Max(side =>
            {
                var (toe, ankle) = (index["j_asi_e_" + side], index["j_asi_d_" + side]);
                return Math.Max(Math.Abs(model[toe].Position.Y - restModel[toe].Position.Y),
                    Vector2.Distance(new(model[ankle].Position.X, model[ankle].Position.Z),
                        new(sourceModel[ankle].Position.X * Ratio, sourceModel[ankle].Position.Z * Ratio)));
            });
            var flat = new[] { "l", "r" }.Max(side => Degrees(model[index["j_asi_d_" + side]].Rotation, turn * restModel[index["j_asi_d_" + side]].Rotation));
            check(worst < .001f && flat < .1f,
                $"a standing pose rebuilt for another race keeps its feet flat on the floor where the source's stand, the body turned {yaw:0} degrees " +
                $"(worst {worst * 1000:0.00} mm, {flat:0.00} degrees)");
        }
        var raised = Pose(source, .04f, 0, lift: .3f);
        var mapped = convert.Map(raised);
        var copied = new[] { "j_asi_a_l", "j_asi_b_l", "j_asi_d_l", "j_asi_e_l" }.Max(bone =>
            Degrees(mapped[index[bone]].Rotation, raised[MotionEvaluator.Index(source)[bone]].Rotation));
        var right = MotionEvaluator.ModelSpace(other, mapped.Select(MotionTransform.From).ToArray())[index["j_asi_e_r"]].Position.Y - restModel[index["j_asi_e_r"]].Position.Y;
        check(copied < .01f && Math.Abs(right) < .001f, "a foot lifted off the floor keeps the copied rotations while the other stays planted");
        var still = new AnimationRetarget(source, other, channels with { Bones = [2] }, dropMissing: true, convertsRace: true)
            .Map([.. source.Bones.Select(b => b.Reference)]);
        // The calf link (5): untracked, and the feet's planting doesn't turn it.
        check(Degrees(still[2].Rotation, source.Bones[2].Reference.Rotation) < .01f && Degrees(still[5].Rotation, other.Bones[5].Reference.Rotation) < .01f &&
              Degrees(source.Bones[2].Reference.Rotation, other.Bones[2].Reference.Rotation) > 6,
            "a tracked bone at the source's rest keeps that rotation, as the game copies it; an untracked one sits at the target's rest");
        var kneeling = Pose(source, .04f, 0, tip: 60);
        var kept = convert.Map(kneeling);
        check(new[] { "j_asi_a_l", "j_asi_b_l", "j_asi_d_l" }.Max(bone => Degrees(kept[index[bone]].Rotation, kneeling[MotionEvaluator.Index(source)[bone]].Rotation)) < .01f,
            "a foot tipped well off flat on the floor (kneeling, sitting on the heels) keeps the copied rotations");
    }

    /// <summary>
    /// An upper-body emote tracks no leg bone: planted, its resting legs would become tracks over whatever the legs are doing. A layer
    /// that moves one, applied after the rebuild, still does, from the target's rest.
    /// </summary>
    private static void UntrackedLegs(Action<bool, string> check)
    {
        var (source, other) = (Rig(false), Rig(true));
        AnimationRetarget Retarget(params short[] bones) =>
            new(source, other, new AnimationChannels("rig", [.. bones], [], [], null, null), dropMissing: true, convertsRace: true);
        bool AtRest(BoneTransform[] pose, params int[] bones) => bones.All(b => pose[b] == other.Bones[b].Reference);
        BoneTransform[] rest = [.. source.Bones.Select(b => b.Reference)];
        var upper = Retarget(2);
        check(AtRest(upper.Map(rest), 3, 4, 5, 6, 7, 8, 9, 10, 11, 12), "a clip without leg tracks rebuilt for another race leaves the legs at rest");

        var standing = Pose(source, .04f, 0);
        var both = Retarget(1, 2, 3, 4, 6, 7, 8, 9, 11, 12).Map(standing);
        var left = Retarget(1, 2, 3, 4, 6, 7).Map([.. standing.Select((value, b) => b < 8 ? value : rest[b])]);
        check(AtRest(left, 5, 8, 9, 10, 11, 12) && left.Take(8).SequenceEqual(both.Take(8)) && !AtRest(left, 3),
            "with one leg tracked, that foot is planted as with both and the other leg stays at rest");

        var clip = AnimationBakeRules.LayerClip(other, 1f / 30, 2, false, upper.MapTracks([2]), hipsOnHara: true);
        var mapped = upper.Map(rest);
        for (var s = 0; s < clip.Samples; s++)
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(s, b, MotionTransform.From(mapped[b]));
        var before = clip.Clone();
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .5f);
        AnimationBakeRules.ApplyLayers(clip, [new("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, [],
            [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_asi_a_l", new BoneTransform(Vector3.Zero, turn, Vector3.One)))])], default, null);
        var moved = Enumerable.Range(0, clip.Bones).Where(b => AnimationBakeRules.Changed(before.Get(1, b), clip.Get(1, b))).ToArray();
        check(moved.SequenceEqual([3]) && Math.Abs(Degrees(clip.Get(1, 3).Rotation, other.Bones[3].Reference.Rotation) - .5f * 180 / MathF.PI) < .05f,
            "a layer on an untracked leg of a race copy turns that bone from the target's rest and no other");
    }

    /// <summary>
    /// An additive clip stores moves off the reference, not poses: with the source's rotations copied, a frame without motion
    /// turned the hips and legs by what the two races' rests differ. Live hands back the turns the save writes.
    /// </summary>
    private static void Additive(Action<bool, string> check)
    {
        var (source, other) = (Rig(false), Rig(true));
        var channels = new AnimationChannels("rig", [], [], [], null, null);
        var turn = Quaternion.CreateFromYawPitchRoll(.2f, .1f, 0);
        foreach (var hint in new sbyte[] { 1, 2 })
        {
            var retarget = new AnimationRetarget(source, other, channels, dropMissing: true, convertsRace: true, blendHint: hint);
            BoneTransform[] pose = [.. source.Bones.Select(b => b.Reference)];
            var still = Moves(retarget.Map(pose), hint);
            check(still.Saved.All(move => Off(move) < .05f), $"an additive clip (hint {hint}) without motion moves no bone on another race");
            check(still.Live.All(move => Off(move) < .05f), $"Live shows an additive clip (hint {hint}) without motion as no move too");

            var thigh = pose[3];
            pose[3] = hint == 1 ? thigh with { Position = Vector3.Transform(thigh.Position, turn), Rotation = turn * thigh.Rotation }
                : thigh with { Rotation = thigh.Rotation * turn };
            var (saved, live) = Moves(retarget.Map(pose), hint);
            check(Math.Abs(Degrees(saved[3].Rotation, Quaternion.Identity) - Degrees(turn, Quaternion.Identity)) < .05f &&
                  saved.Where((_, b) => b != 3).All(move => Off(move) < .05f),
                $"an additive clip's (hint {hint}) own turn keeps its size on another race, and no foot is planted");
            check(saved.Zip(live).All(pair => Degrees(pair.First.Rotation, pair.Second.Rotation) < .05f),
                $"Live hands back the turns a save of an additive clip (hint {hint}) writes");
        }

        // The moves a save writes for the pose, and the ones Live writes on the clip's own skeleton.
        (MotionTransform[] Saved, MotionTransform[] Live) Moves(BoneTransform[] pose, sbyte hint)
        {
            var rebuilt = new MotionClip(other, 1f / 30, 2) { BlendHint = hint };
            for (var s = 0; s < rebuilt.Samples; s++)
                for (var b = 0; b < pose.Length; b++)
                    rebuilt.Set(s, b, MotionTransform.From(pose[b]));
            MotionTransform[] Encoded(MotionClip clip) =>
                [.. clip.Skeleton.Bones.Select((bone, b) => AnimationRetarget.Encode(clip.Get(1, b), MotionTransform.From(bone.Reference), hint))];
            return (Encoded(rebuilt), Encoded(LiveConversion.ToSource(rebuilt, source, [])));
        }
        // How far a move is from none: the larger of its turn in degrees and its shift and scale in thousandths.
        static float Off(MotionTransform move) =>
            Math.Max(Degrees(move.Rotation, Quaternion.Identity), Math.Max(move.Position.Length(), Vector3.Distance(move.Scale, Vector3.One)) * 1000);
    }

    /// <summary>
    /// The IVCS pec bones hang from j_sebo_b on some races and j_sebo_c on the others, resting about 83 degrees apart. A tracked one took
    /// the whole body's travel turned by that: 50 cm off the chest with the hips 40 cm down (measured offline 2026-12-23).
    /// </summary>
    private static void OtherParent(Action<bool, string> check)
    {
        static SkeletonDescription Chest(bool other)
        {
            var ratio = other ? Ratio : 1;
            (string Name, int Parent, Vector3 Position, Quaternion Rotation)[] bones =
            [
                ("n_root", -1, Vector3.Zero, Quaternion.Identity),
                ("n_hara", 0, new(0, 1, 0), Quaternion.Identity),
                ("j_sebo_b", 1, new(0, 1.2f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2)),
                ("j_sebo_c", 2, new(0, 1.35f, -.02f), Quaternion.CreateFromYawPitchRoll(0, .3f, MathF.PI / 2)),
                ("iv_kyokin_phys_l", other ? 3 : 2, new(.08f, 1.33f, .1f), other ? Quaternion.CreateFromYawPitchRoll(1.4f, .2f, .3f) : Quaternion.Identity),
            ];
            var name = other ? "other" : "source";
            var description = new SkeletonDescription(name, name,
                [.. bones.Select(b => new SkeletonBone(b.Name, (short)b.Parent, 0, new(Vector3.Zero, Quaternion.Identity, Vector3.One)))], [], [], []);
            var local = MotionEvaluator.LocalSpace(description, [.. bones.Select(b => new MotionTransform(b.Position * ratio, b.Rotation, Vector3.One))]);
            return description with { Bones = [.. description.Bones.Select((b, i) => b with { Reference = local[i].ToBone() })] };
        }
        static MotionTransform[] Model(SkeletonDescription rig, IEnumerable<BoneTransform> pose) =>
            MotionEvaluator.ModelSpace(rig, [.. pose.Select(MotionTransform.From)]);
        const int Hips = 1, Upper = 3, Pec = 4;
        var channels = new AnimationChannels("rig", [], [], [], null, null);
        var swing = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new(1, .5f, 0)), .25f);
        var shift = new Vector3(.01f, -.02f, .015f);
        foreach (var reverse in new[] { false, true })
        {
            var (source, other) = (Chest(reverse), Chest(!reverse));
            var (rest, otherRest) = (Model(source, source.Bones.Select(b => b.Reference)), Model(other, other.Bones.Select(b => b.Reference)));
            var size = reverse ? 1 / Ratio : Ratio;
            BoneTransform[] pose = [.. source.Bones.Select(b => b.Reference)];
            // The pec's own move, in the body's axes, with the rest of the body at rest.
            var moved = rest.ToArray();
            moved[Pec] = moved[Pec] with { Position = rest[Pec].Position + shift, Rotation = Quaternion.Normalize(swing * rest[Pec].Rotation) };
            var own = MotionEvaluator.LocalSpace(source, moved)[Pec].ToBone();
            bool Kept(BoneTransform pec)
            {
                var chest = other.Bones.Select(b => b.Reference).ToArray();
                chest[Pec] = pec;
                var got = Model(other, chest)[Pec];
                return Vector3.Distance(got.Position, otherRest[Pec].Position + shift * size) < 1e-4f &&
                    Degrees(got.Rotation, swing * otherRest[Pec].Rotation) < .05f;
            }
            foreach (var hint in new sbyte[] { 0, 1 })
            {
                var retarget = new AnimationRetarget(source, other, channels, dropMissing: true, convertsRace: true, blendHint: hint);
                var what = $"{(hint == 0 ? "a clip" : "an additive clip")} rebuilt for a race whose chest bone {(reverse ? "hangs lower" : "hangs higher")}";
                var lowered = pose.ToArray();
                lowered[Hips] = lowered[Hips] with { Position = lowered[Hips].Position - new Vector3(0, .4f, 0) };
                lowered[Upper] = lowered[Upper] with { Rotation = Quaternion.Normalize(lowered[Upper].Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .35f)) };
                var still = retarget.Map(lowered)[Pec];
                check(Vector3.Distance(still.Position, other.Bones[Pec].Reference.Position) < 1e-4f && Degrees(still.Rotation, other.Bones[Pec].Reference.Rotation) < .05f,
                    $"{what} leaves a resting chest bone on the body, with the hips down and the spine bent");
                lowered[Pec] = own;
                check(Kept(retarget.Map(lowered)[Pec]), $"{what} keeps the chest bone's own move, in the body's axes and at its size");
                var layer = new MotionLayer("m1", MotionLayerKind.Pose, "Pose 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, [],
                    [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("iv_kyokin_phys_l", own)) { Moved = ["iv_kyokin_phys_l"] }]);
                check(Kept(RaceCopies.LayersFor([layer], other, source, hint)[0].Keys[0].Bones["iv_kyokin_phys_l"]), $"{what} puts a posed chest bone where the clip's own goes");
            }
        }
    }

    private static void Turn(Action<bool, string> check)
    {
        static SkeletonBone B(string name, short parent, Vector3 position, Quaternion rotation) => new(name, parent, 0, new(position, rotation, Vector3.One));
        var hipsRest = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2);
        var spineRest = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        var skeleton = new SkeletonDescription("rig", "rig",
        [
            B("n_root", -1, Vector3.Zero, Quaternion.Identity), B("n_hara", 0, new(0, 1, 0), Quaternion.Identity),
            B("j_kosi", 1, Vector3.Zero, hipsRest), B("j_sebo_a", 1, new(0, .05f, .02f), spineRest),
            B("j_asi_a_l", 2, new(.05f, .1f, 0), Quaternion.Identity), B("n_extra", 1, new(.05f, 0, .03f), Quaternion.Identity),
        ], [], [], []);
        MotionClip Clip(float[] hips, float spine)
        {
            var clip = new MotionClip(skeleton, 1, hips.Length);
            for (var s = 0; s < hips.Length; s++)
            {
                for (var b = 0; b < skeleton.Bones.Length; b++)
                    clip.Set(s, b, MotionTransform.From(skeleton.Bones[b].Reference));
                clip.Set(s, 2, clip.Get(s, 2) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, hips[s] * MathF.PI / 180) * hipsRest });
                clip.Set(s, 3, clip.Get(s, 3) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, spine * MathF.PI / 180) * spineRest });
                clip.Set(s, 4, clip.Get(s, 4) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, .3f * s) });
            }
            return clip;
        }
        // The standing clip: hips 165 degrees one way round, the spine 168 the other; the hips pass 180 on the way, as a turning clip does.
        var turned = Clip([165, 172, 179, 186, 193], -168);
        check(BodyTurn.Turns(turned) && !BodyTurn.Turns(Clip([30, 30], 20)) && turned.Get(0, 1).Rotation == Quaternion.Identity,
            "the check a save without layers makes tells a turned body from a plain one, and leaves the clip as it is");
        var before = Enumerable.Range(0, turned.Samples).Select(s => MotionEvaluator.ModelSpace(skeleton,
            Enumerable.Range(0, skeleton.Bones.Length).Select(b => turned.Get(s, b)).ToArray())).ToArray();
        var moved = BodyTurn.Move(turned);
        var worst = 0f;
        var worstBone = "";
        for (var s = 0; s < turned.Samples; s++)
        {
            var after = MotionEvaluator.ModelSpace(skeleton, Enumerable.Range(0, skeleton.Bones.Length).Select(b => turned.Get(s, b)).ToArray());
            for (var b = 0; b < skeleton.Bones.Length; b++)
            {
                // n_hara takes the turn: only its spot stays.
                var off = Math.Max(Vector3.Distance(after[b].Position, before[s][b].Position) * 1000, b == 1 ? 0 : Degrees(after[b].Rotation, before[s][b].Rotation));
                if (off > worst) (worst, worstBone) = (off, $"{skeleton.Bones[b].Name} at {s}");
            }
        }
        var hipsOff = Enumerable.Range(0, turned.Samples).Max(s => Degrees(turned.Get(s, 2).Rotation, hipsRest));
        var spineOff = Degrees(turned.Get(0, 3).Rotation, spineRest);
        var steps = Enumerable.Range(1, turned.Samples - 1).Max(s => Degrees(turned.Get(s, 1).Rotation, turned.Get(s - 1, 1).Rotation));
        check(moved && worst < .01f && hipsOff < .01f && Math.Abs(spineOff - 27) < .1f && Math.Abs(Degrees(turned.Get(0, 1).Rotation, Quaternion.Identity) - 165) < .1f && steps < 7.1f,
            $"a whole-body turn on the hips moves onto n_hara, every bone where it was, the spine left 27 degrees off, the turn continuous through 180 " +
            $"(worst {worst:0.000} {worstBone}, hips {hipsOff:0.00}, spine {spineOff:0.0}, step {steps:0.0})");
        var small = Clip([30, 30], 20);
        var copy = small.Clone();
        check(!BodyTurn.Move(small) && Enumerable.Range(0, 2).All(s => Enumerable.Range(0, skeleton.Bones.Length).All(b => small.Get(s, b) == copy.Get(s, b))),
            "a clip whose hips turn less than 90 degrees keeps its n_hara as it is");
        var over = Clip([150, 150], -150);
        for (var s = 0; s < 2; s++)
            over.Set(s, 2, over.Get(s, 2) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, (178 + 2 * s) * MathF.PI / 180) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, 150 * MathF.PI / 180) * hipsRest });
        check(!BodyTurn.Move(over), "hips tipped upside down have no clear turn about the up axis, so the clip keeps its n_hara");
        var detached = skeleton with { Bones = skeleton.Bones.SetItem(2, skeleton.Bones[2] with { Parent = 3 }) };
        check(BodyTurn.Bones(detached).Length == 0, "a skeleton whose hips don't hang from n_hara has no body turn to move");
    }
}
