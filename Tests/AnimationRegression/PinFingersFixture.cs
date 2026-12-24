using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A hand pin's Fingers setting: which bones it holds, the turns it holds them at, how it saves, and the evaluator holding
/// them while the hand is held.
/// </summary>
internal static class PinFingersFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        FingerBones(check);
        StretchTurns(check);
        HeldBlend(check);
        KeyTurns(check);
        HoldPose(check);
        Edits(check);
        Journals(check);
        Planted(check);
        Keyed(check);
        Partner(check);
    }

    /// <summary>The arm still for 2 seconds (61 samples, a frame a sample) while every finger bone curls 25 degrees times sin(t) about Z.</summary>
    private static MotionClip Curling(SkeletonDescription skeleton)
    {
        var fingers = PinFingers.Bones(skeleton, new MotionPin(Hand, Fingers: true));
        var poses = new List<BoneTransform[]>();
        for (var i = 0; i < 61; i++)
        {
            var pose = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
            foreach (var b in fingers)
                pose[b] = pose[b] with { Rotation = Quaternion.Normalize(pose[b].Rotation * Q(Vector3.UnitZ, 25 * MathF.Sin(i / 30f))) };
            poses.Add([.. pose.Select(value => value.ToBone())]);
        }
        return MotionClip.FromPoses(skeleton, 2, poses);
    }

    private static MotionClip Applied(MotionClip source, MotionLayer layer, MotionLinkSet? links = null)
    {
        var clip = source.Clone();
        MotionEvaluator.Apply(clip, [layer], links: links);
        return clip;
    }

    private static MotionTransform[] Row(MotionClip clip, int sample) => [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))];

    private static bool Same(MotionClip a, MotionClip b) =>
        Enumerable.Range(0, a.Samples).All(i => Enumerable.Range(0, a.Bones).All(bone => a.Get(i, bone) == b.Get(i, bone)));

    private static void Planted(Action<bool, string> check)
    {
        var arm = Arm();
        var source = Curling(arm);
        var index = MotionEvaluator.Index(arm);
        var fingers = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true));
        var layer = PinLayer([new(Hand, Planted: true, Fingers: true)], end: 60);
        check(MotionEvaluator.Planted(source, layer).TryGetValue(Hand, out var path) && path.Stretches is [{ First: 0, Last: 60 }],
            "fingers eval: the still hand is planted the whole clip");
        var held = Applied(source, layer);
        var steady = fingers.All(b => Enumerable.Range(0, 61).All(i => Degrees(held.Get(i, b).Rotation, held.Get(30, b).Rotation) < .5f));
        var tip = index["j_hito_b_r"];
        var drift = Enumerable.Range(0, 61).Max(i => Vector3.Distance(MotionEvaluator.ModelSpace(arm, Row(held, i))[tip].Position,
            MotionEvaluator.ModelSpace(arm, Row(held, 30))[tip].Position));
        check(steady && drift < .001f && Degrees(source.Get(0, fingers[0]).Rotation, held.Get(0, fingers[0]).Rotation) > 5,
            $"fingers eval: a planted hand holds its fingers' curl ({drift * 1000:F2} mm)");
        var off = Applied(source, PinLayer([new(Hand, Planted: true)], end: 60));
        check(fingers.All(b => Enumerable.Range(0, 61).All(i => off.Get(i, b) == source.Get(i, b))), "fingers eval: off leaves the fingers as the motion has them");
        check(Same(Applied(source, PinLayer([new(PinChains.FootL, Planted: true, Fingers: true)], end: 60)),
                Applied(source, PinLayer([new(PinChains.FootL, Planted: true)], end: 60))),
            "fingers eval: Fingers on a foot pin changes nothing");
        var half = Applied(source, PinLayer([new(Hand, Planted: true, Fingers: true)], end: 60, amount: .5f));
        var b0 = fingers[0];
        check(Math.Abs(Degrees(half.Get(45, b0).Rotation, source.Get(45, b0).Rotation) - Degrees(held.Get(45, b0).Rotation, source.Get(45, b0).Rotation) / 2) < .5f,
            "fingers eval: at half pull the fingers go halfway to their held curl");
    }

    private static void Keyed(Action<bool, string> check)
    {
        var arm = Arm();
        var source = Curling(arm);
        var hand = MotionEvaluator.Index(arm)[Hand];
        var b0 = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true))[0];
        var spot = MotionEvaluator.ModelSpace(arm, Row(source, 0))[hand].ToBone();
        MotionKey Key(int frame) => new(frame, ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create(Hand, spot)]));
        var held = Applied(source, PinLayer([new(Hand, Fingers: true)], [Key(0), Key(60)], end: 60));
        var halfway = Quaternion.Slerp(source.Get(0, b0).Rotation, source.Get(60, b0).Rotation, .5f);
        check(Degrees(held.Get(0, b0).Rotation, source.Get(0, b0).Rotation) < .05f && Degrees(held.Get(60, b0).Rotation, source.Get(60, b0).Rotation) < .05f &&
              Degrees(held.Get(30, b0).Rotation, halfway) < 1 && Degrees(held.Get(30, b0).Rotation, source.Get(30, b0).Rotation) > 5,
            "fingers eval: a keyed hand holds the fingers as they are at its keys, eased between them");
        // The fingers curl one way all along, so between keys that flow they go on curling through the middle one.
        float Through(MotionInterpolation ease)
        {
            var keyed = Applied(source, PinLayer([new(Hand, Fingers: true)], [Key(0), Key(20), Key(45)], end: 60) with { Interpolation = ease });
            return Degrees(keyed.Get(19, b0).Rotation, keyed.Get(21, b0).Rotation);
        }
        check(Through(MotionInterpolation.Flow) > .8f && Through(MotionInterpolation.Smooth) < .3f, "fingers eval: keys that flow don't stop the fingers either");
    }

    private static void Partner(Action<bool, string> check)
    {
        var arm = Arm();
        var source = Curling(arm);
        var b0 = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true))[0];
        var start = MotionEvaluator.ModelSpace(arm, Row(source, 0))[MotionEvaluator.Index(arm)[Hand]];
        var after = Enumerable.Range(0, 61).Select(i => start with { Position = start.Position + new Vector3(0, .04f * i / 60, 0) }).ToImmutableArray();
        var links = new MotionLinkSet(ImmutableDictionary.CreateRange(StringComparer.Ordinal,
            [KeyValuePair.Create("m1/" + Hand, new LinkTrack([.. Enumerable.Repeat(start, 61)], after, 2))]));
        var key = new MotionKey(0, ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create(Hand, MotionTransform.Identity.ToBone())]));
        var pin = new MotionPin(Hand, RelativeTo: "j_sebo_a", Partner: new MotionLookPartner(new Guid("c3e9a1f4-6b27-4d8e-a05c-7f12d4b9e836"), "chara/x.pap", 0), Fingers: true);
        var held = Applied(source, PinLayer([pin], [key], end: 60), links);
        check(Enumerable.Range(0, 61).All(i => Degrees(held.Get(i, b0).Rotation, source.Get(0, b0).Rotation) < .05f),
            "fingers eval: a hand pinned on a partner holds its fingers as its key has them");
    }

    private const string Hand = "j_te_r", HitoA = "j_hito_a_r";

    /// <summary>A right arm under the body down to a hand with four fingers and a thumb (the vanilla hand's offsets), and a left leg.</summary>
    private static SkeletonDescription Arm(bool fingers = true)
    {
        var half = MathF.Sqrt(.5f);
        var wrist = Quaternion.CreateFromRotationMatrix(new Matrix4x4(-half, -half, 0, 0, 0, 0, -1, 0, half, -half, 0, 0, 0, 0, 0, 1));
        var bones = new List<(string Name, string? Parent, Vector3 Position, Quaternion Rotation)>
        {
            ("n_root", null, Vector3.Zero, Quaternion.Identity),
            ("n_hara", "n_root", new(0, 1, 0), Quaternion.Identity),
            ("j_sebo_a", "n_hara", new(0, .1f, 0), Quaternion.Identity),
            ("j_ude_a_r", "j_sebo_a", new(-.2f, .3f, 0), Quaternion.Identity),
            ("j_ude_b_r", "j_ude_a_r", new(-.28f, 0, 0), Quaternion.Identity),
            (Hand, "j_ude_b_r", new(-.25f, 0, 0), wrist),
            ("j_asi_a_l", "n_hara", new(.1f, -.1f, 0), Quaternion.Identity),
            ("j_asi_b_l", "j_asi_a_l", new(0, -.45f, 0), Quaternion.Identity),
            (PinChains.FootL, "j_asi_b_l", new(0, -.4f, 0), Quaternion.Identity),
        };
        if (fingers)
            bones.AddRange([
                (HitoA, Hand, new(.0937f, -.03f, -.0011f), Quaternion.Identity),
                ("j_hito_b_r", HitoA, new(.0509f, 0, 0), Quaternion.Identity),
                ("j_naka_a_r", Hand, new(.0938f, -.007f, -.0032f), Quaternion.Identity),
                ("j_naka_b_r", "j_naka_a_r", new(.0541f, 0, 0), Quaternion.Identity),
                ("j_kusu_a_r", Hand, new(.0936f, .0161f, -.0021f), Quaternion.Identity),
                ("j_kusu_b_r", "j_kusu_a_r", new(.0519f, 0, 0), Quaternion.Identity),
                ("j_ko_a_r", Hand, new(.0912f, .0384f, .0024f), Quaternion.Identity),
                ("j_ko_b_r", "j_ko_a_r", new(.0392f, 0, 0), Quaternion.Identity),
                ("j_oya_a_r", Hand, new(.016f, -.0312f, .0192f), new(.9319431f, -.25743356f, .24743347f, -.063140385f)),
                ("j_oya_b_r", "j_oya_a_r", new(.078f, 0, 0), Quaternion.Identity),
            ]);
        var names = bones.Select(bone => bone.Name).ToList();
        return new SkeletonDescription("arm", "arm", [.. bones.Select(bone => new SkeletonBone(bone.Name, (short)(bone.Parent == null ? -1 : names.IndexOf(bone.Parent)), 0,
            new BoneTransform(bone.Position, bone.Rotation, Vector3.One)))], [], [], []);
    }

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    /// <summary>The angle between two turns, in degrees.</summary>
    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static MotionTransform Rest(SkeletonDescription skeleton, string bone) =>
        MotionTransform.From(skeleton.Bones[MotionEvaluator.Index(skeleton)[bone]].Reference);

    /// <summary>A clip at rest except <see cref="HitoA"/>, turned about Z by <paramref name="degrees"/> of each sample.</summary>
    private static MotionClip Turning(SkeletonDescription skeleton, float duration, int samples, Func<int, float> degrees)
    {
        var hito = MotionEvaluator.Index(skeleton)[HitoA];
        var poses = new List<BoneTransform[]>();
        for (var i = 0; i < samples; i++)
        {
            var pose = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
            pose[hito] = pose[hito] with { Rotation = Quaternion.Normalize(pose[hito].Rotation * Q(Vector3.UnitZ, degrees(i))) };
            poses.Add([.. pose.Select(value => value.ToBone())]);
        }
        return MotionClip.FromPoses(skeleton, duration, poses);
    }

    private static int FingerAt(SkeletonDescription skeleton, ImmutableArray<int> bones, string name) => bones.IndexOf(MotionEvaluator.Index(skeleton)[name]);

    private static void FingerBones(Action<bool, string> check)
    {
        var arm = Arm();
        var bones = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true));
        check(bones.Length == 10 && bones.All(b => System.Text.RegularExpressions.Regex.IsMatch(arm.Bones[b].Name, "^j_(oya|hito|naka|kusu|ko)_[ab]_r$")),
            "fingers: a right hand pin with Fingers holds its ten finger bones");
        check(PinFingers.Bones(arm, new MotionPin(Hand)).IsEmpty, "fingers: off holds none");
        check(PinFingers.Bones(arm, new MotionPin(PinChains.FootL, Fingers: true)).IsEmpty, "fingers: a foot pin with Fingers holds none");
        check(PinFingers.Bones(Arm(fingers: false), new MotionPin(Hand, Fingers: true)).IsEmpty, "fingers: a hand without finger bones holds none");
        var changed = PinLayers.Changed(arm, new MotionPin(Hand, Fingers: true)).ToHashSet();
        check(bones.All(changed.Contains) && !PinLayers.Changed(arm, new MotionPin(Hand)).Any(bones.Contains),
            "fingers: the bones a pin changes include its held fingers");
    }

    private static void StretchTurns(Action<bool, string> check)
    {
        var arm = Arm();
        var bones = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true));
        var hito = FingerAt(arm, bones, HitoA);
        var rest = Rest(arm, HitoA).Rotation;
        var clip = Turning(arm, 1, 31, i => 2 * Math.Min(i, 10));
        var path = new PlantedPath([new PlantedStretch(0, 10, MotionTransform.Identity)], 31, false, 4);
        var turns = PinFingers.StretchTurns(clip, path, bones);
        check(turns.Length == 1 && turns[0].Length == bones.Length && Degrees(turns[0][hito], rest * Q(Vector3.UnitZ, 10)) < .05f,
            "fingers: a stretch holds each finger at its average turn over the stretch");

        // Round the loop's seam: 25-29 at 10 degrees, 30 (the first sample's moment) and 0-4 at 30; the seam counts once.
        var seam = Turning(arm, 1, 31, i => i is >= 25 and <= 29 ? 10 : 30);
        var looped = new PlantedPath([new PlantedStretch(25, 4, MotionTransform.Identity)], 31, true, 4);
        check(Degrees(PinFingers.StretchTurns(seam, looped, bones)[0][hito], rest * Q(Vector3.UnitZ, 20)) < .1f,
            "fingers: a stretch over the loop's seam averages both parts, the seam once");
    }

    private static void HeldBlend(Action<bool, string> check)
    {
        var path = new PlantedPath([new PlantedStretch(0, 10, MotionTransform.Identity), new PlantedStretch(14, 25, MotionTransform.Identity)], 31, false, 4);
        Quaternion[][] turns = [[Q(Vector3.UnitZ, 0)], [Q(Vector3.UnitZ, 40)]];
        check(PinFingers.Held(path, turns, 0, 5) == turns[0][0], "fingers: inside one stretch the held turn is that stretch's");
        check(PinFingers.Held(path, turns, 0, 12) is { } between && Degrees(between, Q(Vector3.UnitZ, 20)) < .5f,
            "fingers: where two stretches ease over each other the turn blends by their holds");
        check(PinFingers.Held(path, turns, 0, 30) == null, "fingers: no turn where no stretch holds");
        check(path.HoldOf(0, 12) is > .49f and < .51f && path.HoldOf(1, 20) == 1, "fingers: a stretch's own hold");
    }

    private static void KeyTurns(Action<bool, string> check)
    {
        var arm = Arm();
        var bones = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true));
        var hito = FingerAt(arm, bones, HitoA);
        var b = MotionEvaluator.Index(arm)[HitoA];
        // 61 samples over a second: frame 7 is sample 14.
        var clip = Turning(arm, 1, 61, i => i);
        var turns = PinFingers.KeyTurns(clip, [0, 7], bones);
        check(turns.Length == bones.Length && turns[hito].Length == 2 && turns[hito][0] == clip.Get(0, b) && turns[hito][1] == clip.Get(14, b),
            "fingers: each key holds the fingers as the nearest sample has them");
    }

    private static void HoldPose(Action<bool, string> check)
    {
        var arm = Arm();
        var bones = PinFingers.Bones(arm, new MotionPin(Hand, Fingers: true));
        var hito = FingerAt(arm, bones, HitoA);
        var b = MotionEvaluator.Index(arm)[HitoA];
        var local = arm.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
        var model = MotionEvaluator.ModelSpace(arm, local);
        var rest = local[b].Rotation;
        var untouched = local.ToArray();
        PinFingers.Hold(arm, local, model, bones, j => j == hito ? rest * Q(Vector3.UnitZ, 40) : null, .5f);
        var fresh = MotionEvaluator.ModelSpace(arm, local);
        check(Degrees(local[b].Rotation, rest * Q(Vector3.UnitZ, 20)) < .05f && local[b].Position == untouched[b].Position &&
              Enumerable.Range(0, local.Length).Where(i => i != b).All(i => local[i] == untouched[i]),
            "fingers: half weight turns a finger halfway to its held turn, nothing else");
        check(Enumerable.Range(0, model.Length).All(i => Vector3.Distance(model[i].Position, fresh[i].Position) < 1e-6f),
            "fingers: the model space follows the held fingers");
    }

    private static MotionLayer PinLayer(ImmutableArray<MotionPin> pins, ImmutableArray<MotionKey> keys = default, int end = 30, float amount = 1) =>
        new("m1", MotionLayerKind.Pin, "Pin 1", 0, end, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear, [], keys, Pins: pins);

    private static void Edits(Action<bool, string> check)
    {
        check(!MotionEdits.Same(PinLayer([new(Hand)]), PinLayer([new(Hand, Fingers: true)])), "fingers: layers differ by a pin's Fingers");
        // One pose leaves the held fingers out, so the Bones window poses later layers on the bake.
        var key = new MotionKey(0, ImmutableDictionary.CreateRange(StringComparer.Ordinal, [KeyValuePair.Create(Hand, MotionTransform.Identity.ToBone())]));
        check(BonePosing.TakesWholeClip([PinLayer([new(Hand, Fingers: true)], [key])]) && !BonePosing.TakesWholeClip([PinLayer([new(Hand)], [key])]) &&
              !BonePosing.TakesWholeClip([PinLayer([new(PinChains.FootL, Fingers: true)], [key])]),
            "fingers: a keyed hand pin holding its fingers takes the whole clip");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-pin-fingers-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose06_loop.pap", "pose06_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var layer = PinLayer([new(Hand, Planted: true, Fingers: true)]);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single().Pins.SequenceEqual(layer.Pins),
                "fingers: a journal keeps a pin's Fingers");
            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json["Request"]!["Timeline"]!["Motion"]![0]!["Pins"]![0]!.AsObject().Remove("Fingers"), "fingers: a journal stores it as Fingers");
            File.WriteAllText(path, json.ToJsonString());
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single().Pins is [{ Fingers: false, Planted: true }],
                "fingers: an older journal's pins load with the fingers following the motion");
        }
        finally { Directory.Delete(temp, true); }
    }
}
