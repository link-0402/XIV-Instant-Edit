using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A giving penetration layer in Follow: the hips move toward an opening out of the shaft's reach, keeping the depth it last had, with
/// the held feet planted. Also the layers his shaft track runs and the body's left on hips turned at rest.
/// </summary>
internal static class PenetrationFollowFixture
{
    private static readonly Guid Partner = new("8d41f2b6-5c07-4e93-a1d8-2f6b9e0c7a54");
    private const string Clip = "chara/human/c0101/animation/a0001/bt_common/emote/pose01_loop.pap";

    // His body: HipDragFixture.Body with a 15 cm shaft under the hips, its top 5 cm below and in front of them, six bones 2.5 cm apart along +Z.
    private static readonly SkeletonDescription Body = His();
    private static readonly Dictionary<string, int> Index = MotionEvaluator.Index(Body);
    private static readonly int Hips = Index[PinChains.Hips], Hara = Index[PinChains.Body], Back = Index[HipSolver.BackBase];
    private static readonly int[] Feet = [Index[PinChains.FootL], Index[PinChains.FootR]];
    private static readonly ImmutableArray<int> Shaft = MotionPenetrations.Shaft(Body, Index);
    // The way from the shaft's top to the opening: nearly straight on along the shaft.
    private static readonly Vector3 Ahead = Vector3.Normalize(new Vector3(0, .05f, 1));

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Table(check);
        Standing(check);
        Loop(check);
        OnHara(check);
        Wiring(check);
        Layers(check);
        BodyLeft(check);
    }

    /// <summary>The five-frame table: the opening 12, 14.5, 18, 16 and 13 cm from the top of a 15 cm shaft.</summary>
    private static void Table(Action<bool, string> check)
    {
        var clip = Crouched(5, 4 / 30f);
        check(MathF.Abs(PenetrationSolver.Length(ShaftPoints(clip, 0)) - .15f) < 1e-5f, "penetration follow: his shaft is 15 cm long");
        var top = Model(clip, 0)[Shaft[0]].Position;
        float[] reach = [.12f, .145f, .18f, .16f, .13f];
        float[] moves = [0, 0, .035f, .015f, 0];
        var set = Set(Openings(clip, i => top + Ahead * reach[i]));
        var follow = Layer(Follow(), clip);
        var baked = Applied(clip, follow, set);
        var off = Enumerable.Range(0, clip.Samples).Select(i => Vector3.Distance(Moved(clip, baked, i), Ahead * moves[i])).ToArray();
        check(off.All(o => o < 1e-3f), $"penetration follow: the hips move 0, 0, 3.5, 1.5 and 0 cm toward the opening (at most {off.Max() * 1000:F3} mm off)");
        float Off(MotionLayer layer, float[] expected)
        {
            var got = Applied(clip, layer, set);
            return Enumerable.Range(0, clip.Samples).Max(i => Vector3.Distance(Moved(clip, got, i), Ahead * expected[i]));
        }
        var half = Off(follow with { Amount = .5f }, [0, 0, .0175f, .0075f, 0]);
        check(half < 1e-3f, $"penetration follow: at 50% the hips move 0, 0, 1.75, 0.75 and 0 cm ({half * 1000:F3} mm off at most)");
        var late = Off(follow with { Start = 2 }, [0, 0, .03f, .01f, 0]);
        check(late < 1e-3f, $"penetration follow: a layer from frame 2 keeps no depth from before it, the hips moving 0, 0, 3, 1 and 0 cm ({late * 1000:F3} mm off at most)");
        var worst = (Distance: 0f, Degrees: 0f);
        for (var i = 0; i < clip.Samples; i++)
            foreach (var foot in Feet)
                worst = (Math.Max(worst.Distance, Vector3.Distance(Model(baked, i)[foot].Position, Model(clip, i)[foot].Position)),
                    Math.Max(worst.Degrees, Degrees(Model(baked, i)[foot].Rotation, Model(clip, i)[foot].Rotation)));
        check(worst.Distance < 1e-3f && worst.Degrees < .5f,
            $"penetration follow: the held feet stay where the clip has them ({worst.Distance * 1000:F3} mm, {worst.Degrees:F3}° at most)");
        var loose = Applied(clip, Layer(Follow() with { Holds = [] }, clip), set);
        check(Moved(clip, loose, 2).Length() > .03f && All(clip, i => Feet.All(foot =>
                  Vector3.Distance(Model(loose, i)[foot].Position - Model(clip, i)[foot].Position, Moved(clip, loose, i)) < 1e-4f)),
            "penetration follow: with nothing held the feet go with the hips");
        check(Toward(clip, baked, set), "penetration follow: the hips never move away from the opening");
        var angle = Applied(clip, Layer(Follow() with { Mode = PenetrationMode.AngleOnly }, clip), set);
        check(All(clip, i => Enumerable.Range(0, clip.Bones).Where(b => !Shaft.Contains(b)).All(b => angle.Get(i, b) == clip.Get(i, b))),
            "penetration follow: angle only on the same clip leaves the hips and every bone but the shaft bit for bit");

        // Out of reach from the first sample: no depth to keep, so the hips bring the tip to the opening.
        var far = top + Ahead * .2f;
        var reached = Applied(clip, follow, Set(Openings(clip, _ => far)));
        var tips = Enumerable.Range(0, clip.Samples).Select(i => Vector3.Distance(ShaftPoints(reached, i)[^1], far)).ToArray();
        check(tips.All(t => t < 1e-3f), $"penetration follow: an opening out of reach from the first sample gives depth 0 (the tip {tips.Max() * 1000:F3} mm off it at most)");
    }

    /// <summary>
    /// Standing, the legs nearly straight: an opening 5 cm out of reach asks more of the legs than they reach. The hips go toward her only
    /// as far as the held feet stay planted, so the shaft goes shallower instead of the feet slipping; an unticked foot sets no limit.
    /// </summary>
    private static void Standing(Action<bool, string> check)
    {
        var clip = MotionClip.FromPoses(Body, 4 / 30f, [.. Enumerable.Range(0, 5).Select(_ => Body.Bones.Select(bone => bone.Reference).ToArray())]);
        var top = Model(clip, 0)[Shaft[0]].Position;
        // The opening 15, 17.5, 20, 17.5 and 15 cm from the top: 0, 2.5, 5, 2.5 and 0 cm out of reach.
        float[] reach = [.15f, .175f, .2f, .175f, .15f];
        var set = Set(Openings(clip, i => top + Ahead * reach[i]));
        var baked = Applied(clip, Layer(Follow(), clip), set);
        var slip = Enumerable.Range(0, clip.Samples).Max(i => Feet.Max(foot => Vector3.Distance(Model(baked, i)[foot].Position, Model(clip, i)[foot].Position)));
        var far = Vector3.Dot(Moved(clip, baked, 2), Ahead);
        check(slip <= MotionPenetrations.PlantedMiss + 1e-4f && far > .005f && far < .045f,
            $"penetration follow: standing, the held feet stay planted ({slip * 1000:F2} mm at most) and the hips go only as far as the legs reach ({far * 100:F2} cm of 5)");
        check(Toward(clip, baked, set) && Moved(clip, baked, 1).Length() <= Moved(clip, baked, 2).Length() + 1e-5f,
            "penetration follow: standing, the hips never move away from her, and less as she comes back");
        var oneHeld = Applied(clip, Layer(Follow() with { Holds = [PinChains.FootR] }, clip), set);
        var right = Enumerable.Range(0, clip.Samples).Max(i => Vector3.Distance(Model(oneHeld, i)[Feet[1]].Position, Model(clip, i)[Feet[1]].Position));
        var left = Vector3.Distance(Model(oneHeld, 2)[Feet[0]].Position, Model(clip, 2)[Feet[0]].Position);
        check(right <= MotionPenetrations.PlantedMiss + 1e-4f && left > .005f,
            $"penetration follow: standing with only the right foot held, it stays planted ({right * 1000:F2} mm) and the left goes with the hips ({left * 100:F2} cm)");
        var loose = Applied(clip, Layer(Follow() with { Holds = [] }, clip), set);
        var whole = Vector3.Distance(Moved(clip, loose, 2), Ahead * .05f);
        check(whole < 1e-3f, $"penetration follow: standing with nothing held the hips go the whole 5 cm ({whole * 1000:F3} mm off)");
    }

    /// <summary>A loop out of reach at its seam: the depth kept goes round the loop, so the last sample is the first.</summary>
    private static void Loop(Action<bool, string> check)
    {
        var clip = Crouched(31, 1, loops: true);
        var top = Model(clip, 0)[Shaft[0]].Position;
        var set = Set(Openings(clip, i => top + Ahead * (.15f + .03f * MathF.Cos(2 * MathF.PI * i / 30))));
        var layer = Layer(Follow(), clip);
        var baked = Applied(clip, layer, set);
        var seam = Moved(clip, baked, 0).Length();
        check(MotionEvaluator.Wraps(layer, 30) && Close(Row(baked, 0), Row(baked, 30), 1e-4f) && seam > .032f,
            $"penetration follow: a looping clip's last sample is its first, the seam keeping the depth from before she left reach (the hips {seam * 100:F3} cm on)");
        check(Toward(clip, baked, set), "penetration follow: round a loop the hips never move away from the opening");
    }

    /// <summary>On a clip whose hips' move goes onto n_hara: n_hara carries the move, the hips keep their spot and the back rides along.</summary>
    private static void OnHara(Action<bool, string> check)
    {
        var plainClip = Crouched(5, 4 / 30f);
        var haraClip = Crouched(5, 4 / 30f, onHara: true);
        var top = Model(plainClip, 0)[Shaft[0]].Position;
        float[] reach = [.12f, .145f, .18f, .16f, .13f];
        var set = Set(Openings(plainClip, i => top + Ahead * reach[i]));
        var plain = Applied(plainClip, Layer(Follow(), plainClip), set);
        var carried = Applied(haraClip, Layer(Follow(), haraClip), set);
        check(Moved(plainClip, plain, 2).Length() > .03f && All(haraClip, i => carried.Get(i, Hips).Position == haraClip.Get(i, Hips).Position &&
                  Vector3.Distance(carried.Get(i, Hara).Position, haraClip.Get(i, Hara).Position + Moved(plainClip, plain, i)) < 1e-5f),
            "penetration follow: on an n_hara clip the hips keep their own spot and n_hara carries the move");
        check(All(haraClip, i => Vector3.Distance(carried.Get(i, Back).Position, haraClip.Get(i, Back).Position) < 1e-6f &&
                                 Vector3.Distance(Model(carried, i)[Back].Position, Model(haraClip, i)[Back].Position + Moved(plainClip, plain, i)) < 1e-4f),
            "penetration follow: on an n_hara clip j_sebo_a is where the clip has it on the moved body");
        check(All(haraClip, i => new[] { Hips, Feet[0], Feet[1], Shaft[0] }.All(b => Vector3.Distance(Model(carried, i)[b].Position, Model(plain, i)[b].Position) < 1e-4f)),
            "penetration follow: on an n_hara clip the hips, the feet and the shaft land where they do on any clip");
    }

    /// <summary>The Bones window, one pose, and his shaft track.</summary>
    private static void Wiring(Action<bool, string> check)
    {
        var clip = Crouched(5, 4 / 30f);
        var top = Model(clip, 0)[Shaft[0]].Position;
        var far = top + Ahead * .2f;
        var set = Set(Openings(clip, _ => far));
        var follow = Layer(Follow(), clip);
        check(BonePosing.TakesWholeClip([follow], set) && !BonePosing.TakesWholeClip([Layer(Follow() with { Mode = PenetrationMode.AngleOnly }, clip)], set) &&
              BonePosing.TakesWholeClip([Layer(new MotionPenetration(PenetrationRole.Receiving, PenetrationTarget.Vagina, Partner, Clip, 1), clip)], set) &&
              !BonePosing.TakesWholeClip([Layer(new MotionPenetration(PenetrationRole.Receiving, PenetrationTarget.Vagina, Partner, Clip, 1, Spread: 0), clip)], set),
            "penetration follow: the Bones window reads a baked clip for a giving follow and for receiving (it eases shut), not for angle only or a spread of 0");
        var pose = clip.Pose(2);
        var one = MotionEvaluator.ApplyAt(Body, pose, [follow], 2, links: set);
        check(Enumerable.Range(0, pose.Length).Where(b => !Shaft.Contains(b)).All(b => one[b] == pose[b]), "penetration follow: one pose leaves the hips alone");

        // Her opening 20 cm from his shaft's top: his track carries the 5 cm his hips follow her by.
        var her = Her(far);
        var herClip = MotionClip.FromPoses(her, clip.Duration, [.. Enumerable.Range(0, clip.Samples).Select(_ => her.Bones.Select(bone => bone.Reference).ToArray())]);
        var track = MotionPenetrations.ShaftTrack(clip, [follow], herClip, [], Partner, PenetrationTarget.Vagina, Clip, 1, 1, CancellationToken.None);
        var w = track.Width;
        check(Enumerable.Range(0, track.Samples).All(i => Vector3.Distance(track.After[i * w].Position, track.Before[i * w].Position + Ahead * .05f) < 1e-3f),
            "penetration follow: his shaft track carries the hips' move");

        // At ratio 1.25 on a clip whose hips ride n_hara, with an Offset on her hips: the track is his layer applied on its own.
        var hara = Crouched(5, 4 / 30f, onHara: true);
        const float ratio = 1.25f;
        var herFar = Her((Model(hara, 0)[Shaft[0]].Position + Ahead * .2f) * ratio);
        var herFarClip = MotionClip.FromPoses(herFar, hara.Duration, [.. Enumerable.Range(0, hara.Samples).Select(_ => herFar.Bones.Select(bone => bone.Reference).ToArray())]);
        ImmutableArray<MotionLayer> herLayers = [Offset("m9", "j_kosi", new Vector3(0, -.01f, -.02f))];
        var seam = MotionPenetrations.ShaftTrack(hara, [follow], herFarClip, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None);
        var alone = Applied(hara, follow, Set(MotionLinks.Track(herFarClip, MotionLooks.PartnerOwn(herLayers), "iv_omanko", 1 / ratio, CancellationToken.None)));
        var off = 0f;
        var moved = 0f;
        for (var i = 0; i < hara.Samples; i++)
        {
            var points = ShaftPoints(alone, i);
            for (var k = 0; k < points.Length; k++)
                off = Math.Max(off, Vector3.Distance(seam.After[i * seam.Width + k].Position, points[k] * ratio));
            moved = Math.Max(moved, Vector3.Distance(seam.After[i * seam.Width].Position, seam.Before[i * seam.Width].Position));
        }
        check(off < 1e-5f && moved > .02f,
            $"penetration follow: at ratio 1.25 on an n_hara clip his shaft track is his layer applied on its own ({off * 1000:F4} mm off), the hips' move in it ({moved * 100:F2} cm)");
    }

    /// <summary>The layers his shaft track runs: his own edits, with the layer giving into her where it stands.</summary>
    private static void Layers(Action<bool, string> check)
    {
        var clip = Crouched(5, 4 / 30f);
        var before = Offset("m1", "j_kosi", new Vector3(0, 0, .01f));
        var link = new MotionLayer("m2", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Link: new MotionLink("iv_ochinko_c", Partner, "iv_omanko", Clip, 1));
        var look = new MotionLayer("m3", MotionLayerKind.LookAt, "Look 1", 0, 30, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Bones: [MotionLooks.KeyBone], Look: new MotionLook("iv_omanko", 80, new MotionLookPartner(Partner, Clip, 1)));
        var giving = Layer(Follow(), clip) with { Key = "m4" };
        var receiving = Layer(new MotionPenetration(PenetrationRole.Receiving, PenetrationTarget.Vagina, Partner, Clip, 1), clip) with { Key = "m5" };
        var second = Layer(Follow() with { Target = PenetrationTarget.Anus }, clip) with { Key = "m6" };
        var after = Offset("m7", "j_kosi", new Vector3(0, .01f, 0));
        var pins = new MotionLayer("m8", MotionLayerKind.Pin, "Pin 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Pins: [new MotionPin("iv_ochinko_f", RelativeTo: "iv_omanko", Planted: true, Partner: new MotionLookPartner(Partner, Clip, 1)), new MotionPin("j_te_l")]);
        var kept = MotionPenetrations.ShaftLayers([before, link, look, giving, receiving, second, after, pins], giving);
        check(kept.Length == 4 && ReferenceEquals(kept[0], before) && ReferenceEquals(kept[1], giving) && ReferenceEquals(kept[2], after) &&
              kept[3].Key == "m8" && kept[3].Pins is [{ Bone: "j_te_l" }],
            "penetration follow: his shaft track runs his own edits and the giving layer where it stands, a pin layer without its partner pins");
    }

    /// <summary>
    /// The back opening's sides part along the body's left on hips turned 180° at rest, with j_asi_a_l at local +X and so on -X in
    /// model space: the left is model -X, and +Z with the hips turned 90° about +Y.
    /// </summary>
    private static void BodyLeft(Action<bool, string> check)
    {
        var her = Turned();
        var index = MotionEvaluator.Index(her);
        int hips = index[PinChains.Hips], opening = index["iv_koumon"], left = index["iv_koumon_l"];
        var rest = MotionEvaluator.ModelSpace(her, Rest(her));
        check(rest[index["j_asi_a_l"]].Position.X < rest[hips].Position.X && her.Bones[index["j_asi_a_l"]].Reference.Position.X > 0,
            "penetration left: the turned rest has j_asi_a_l at local +X, on -X in model space");
        foreach (var (name, turn, expected) in new[] { ("unturned", Quaternion.Identity, -Vector3.UnitX), ("turned 90°", Q(Vector3.UnitY, 90), Vector3.UnitZ) })
        {
            var pose = Rest(her);
            pose[hips] = pose[hips] with { Rotation = Quaternion.Normalize(turn * pose[hips].Rotation) };
            var clip = MotionClip.FromPoses(her, 2 / 30f, [.. Enumerable.Range(0, 3).Select(_ => pose.Select(value => value.ToBone()).ToArray())]);
            var model = Model(clip, 0);
            var canal = PenetrationSolver.Inward(model[opening]);
            ImmutableArray<MotionTransform> shaft =
                [.. Enumerable.Range(0, clip.Samples * 7).Select(k => new MotionTransform(model[opening].Position + canal * (.03f - .15f + .025f * (k % 7)), Quaternion.Identity, Vector3.One))];
            var layer = Layer(new MotionPenetration(PenetrationRole.Receiving, PenetrationTarget.Anus, Partner, Clip, 1), clip);
            var baked = Applied(clip, layer, Set(new LinkTrack(shaft, shaft, clip.Duration, 7)));
            var aside = Vector3.Normalize(expected - Vector3.Dot(expected, canal) * canal);
            var move = Model(baked, 1)[left].Position - model[left].Position;
            check(MathF.Abs(move.Length() - MotionPenetrations.DefaultSpread) < 1e-5f && Vector3.Dot(Vector3.Normalize(move), aside) > 1 - 1e-5f,
                $"penetration left: {name}, iv_koumon_l parts along the body's left ({Vector3.Dot(Vector3.Normalize(move), aside):F6})");
        }
    }

    /// <summary>A shaft following an opening that moves in and out of its reach, and one only turned toward it (<see cref="WholeClipFixture"/>).</summary>
    internal static IEnumerable<(string Name, MotionClip Clip, MotionLayer Layer, MotionLinkSet Links)> Examples()
    {
        var clip = Crouched(31, 1);
        var top = Model(clip, 0)[Shaft[0]].Position;
        var links = Set(Openings(clip, i => top + Ahead * (.15f + .03f * MathF.Sin(i * .2f)) + new Vector3(.02f, 0, 0)));
        var layer = Layer(Follow(), clip);
        yield return ("penetration following", clip, layer, links);
        yield return ("penetration turning", clip, layer with { Penetration = Follow() with { Mode = PenetrationMode.AngleOnly } }, links);
    }

    private static MotionPenetration Follow() =>
        new(PenetrationRole.Giving, PenetrationTarget.Vagina, Partner, Clip, 1, PenetrationMode.Follow, [PinChains.FootL, PinChains.FootR]);

    private static MotionLayer Layer(MotionPenetration penetration, MotionClip clip) =>
        new("m1", MotionLayerKind.Penetration, "Penetration 1", 0, (int)MathF.Round(clip.Frame(clip.Samples - 1)), 0, 0, 1, PoseComponents.None,
            MotionInterpolation.Linear, Penetration: penetration);

    private static MotionLayer Offset(string key, string bone, Vector3 move) =>
        new(key, MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, T(move)))]);

    private static SkeletonDescription His()
    {
        var body = HipDragFixture.Body();
        var kosi = MotionEvaluator.Index(body)[PinChains.Hips];
        var built = body.Bones.ToBuilder();
        foreach (var bone in MotionPenetrations.ShaftBones)
        {
            var top = bone == MotionPenetrations.ShaftBones[0];
            built.Add(new SkeletonBone(bone, (short)(top ? kosi : built.Count - 1), 0, T(top ? new Vector3(0, -.05f, .05f) : new Vector3(0, 0, .025f))));
        }
        return body with { Bones = built.ToImmutable() };
    }

    /// <summary>His body held still, the hips 15 cm lower and the feet where they were, so the knees bend and the legs reach the feet from hips moved a few centimetres.</summary>
    private static MotionClip Crouched(int samples, float duration, bool loops = false, bool onHara = false)
    {
        var local = Rest(Body);
        var start = MotionEvaluator.ModelSpace(Body, local);
        var model = start.ToArray();
        HipSolver.Solve(Body, local, model, Hips, start[Hips].Position - new Vector3(0, .15f, 0), HipSolver.Anchors(Body, [PinChains.FootL, PinChains.FootR]).AsSpan(), start);
        var clip = new MotionClip(Body, duration, samples) { Loops = loops, HipsOnHara = onHara };
        for (var i = 0; i < samples; i++)
            for (var b = 0; b < local.Length; b++)
                clip.Set(i, b, local[b]);
        return clip;
    }

    /// <summary>Her body with the front opening at <paramref name="opening"/>, its canal <see cref="Ahead"/>.</summary>
    private static SkeletonDescription Her(Vector3 opening) => new("her", "her-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", 0, 0, T(opening)),
        new("j_kosi", 1, 0, T(Vector3.Zero)),
        new("iv_omanko", 2, 0, T(Vector3.Zero, PinSolver.Between(-Vector3.UnitX, Ahead))),
    ], [], [], []);

    /// <summary>Her body with the hips turned 180° about Y at rest, so j_asi_a_l at local +X lies on -X, and the back opening's sides on its own spot.</summary>
    private static SkeletonDescription Turned() => new("turned", "turned-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", 0, 0, T(new Vector3(0, 1, 0))),
        new("j_kosi", 1, 0, T(Vector3.Zero, Q(Vector3.UnitY, 180))),
        new("j_asi_a_l", 2, 0, T(new Vector3(.1f, -.1f, 0))),
        new("j_asi_a_r", 2, 0, T(new Vector3(-.1f, -.1f, 0))),
        new("iv_koumon", 2, 0, T(new Vector3(0, -.1f, -.05f), PinSolver.Between(-Vector3.UnitX, Vector3.Normalize(new Vector3(0, .6f, -.8f))))),
        new("iv_koumon_l", 5, 0, T(Vector3.Zero)),
        new("iv_koumon_r", 5, 0, T(Vector3.Zero)),
    ], [], [], []);

    /// <summary>A track of an opening at <paramref name="at"/> per sample of <paramref name="clip"/>, its canal <see cref="Ahead"/>.</summary>
    private static LinkTrack Openings(MotionClip clip, Func<int, Vector3> at)
    {
        ImmutableArray<MotionTransform> openings =
            [.. Enumerable.Range(0, clip.Samples).Select(i => new MotionTransform(at(i), PinSolver.Between(-Vector3.UnitX, Ahead), Vector3.One))];
        return new LinkTrack(openings, openings, clip.Duration);
    }

    private static MotionLinkSet Set(LinkTrack track) => new(ImmutableDictionary<string, LinkTrack>.Empty.WithComparers(StringComparer.Ordinal).Add("m1", track));

    /// <summary>How far the layer moved the hips at <paramref name="sample"/>, in model space.</summary>
    private static Vector3 Moved(MotionClip clip, MotionClip baked, int sample) => Model(baked, sample)[Hips].Position - Model(clip, sample)[Hips].Position;

    /// <summary>Whether no sample moves the hips away from the opening: the move along the way from the shaft's top to it is never below 0.</summary>
    private static bool Toward(MotionClip clip, MotionClip baked, MotionLinkSet set) => All(clip, i =>
        Vector3.Dot(Moved(clip, baked, i), set.For("m1")!.At(clip.Frame(i)).After.Position - Model(clip, i)[Shaft[0]].Position) >= -1e-6f);

    /// <summary>The shaft's joints and tip at a sample of <paramref name="clip"/>, in model space.</summary>
    private static Vector3[] ShaftPoints(MotionClip clip, int sample)
    {
        var local = Row(clip, sample);
        var points = new Vector3[Shaft.Length + 1];
        PenetrationSolver.Points(clip.Skeleton, local, MotionEvaluator.ModelSpace(clip.Skeleton, local), Shaft.AsSpan(), points);
        return points;
    }

    private static MotionClip Applied(MotionClip clip, MotionLayer layer, MotionLinkSet links)
    {
        var copy = clip.Clone();
        MotionEvaluator.Apply(copy, [layer], links: links);
        return copy;
    }

    private static bool Close(MotionTransform[] a, MotionTransform[] b, float tolerance) => a.Length == b.Length && a.Zip(b).All(pair =>
    {
        var (x, y) = pair;
        var turn = MotionEvaluator.Align(y.Rotation, x.Rotation);
        return Vector3.Distance(x.Position, y.Position) <= tolerance && Vector4.Distance(new Vector4(x.Rotation.X, x.Rotation.Y, x.Rotation.Z, x.Rotation.W),
            new Vector4(turn.X, turn.Y, turn.Z, turn.W)) <= tolerance && Vector3.Distance(x.Scale, y.Scale) <= tolerance;
    });

    private static MotionTransform[] Rest(SkeletonDescription skeleton) => [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static MotionTransform[] Row(MotionClip clip, int sample) => [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))];

    private static MotionTransform[] Model(MotionClip clip, int sample) => MotionEvaluator.ModelSpace(clip.Skeleton, Row(clip, sample));

    private static bool All(MotionClip clip, Func<int, bool> sample) => Enumerable.Range(0, clip.Samples).All(sample);

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))))) * 180 / MathF.PI;

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);
}
