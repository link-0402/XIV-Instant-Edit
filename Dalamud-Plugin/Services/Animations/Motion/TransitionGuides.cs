using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>The stretch of a guide a transition follows: its frames from <paramref name="I"/> to <paramref name="J"/>, and how far each end is from the transition's, in metres on a leg 0.86 m long.</summary>
internal sealed record GuidePick(TransitionGuides.Guide Guide, int I, int J, float FitA, float FitB)
{
    public float Fit => Math.Max(FitA, FitB);
}

/// <summary>
/// The game's own sit-downs, get-ups and lie-downs of one race, which a transition between two postures follows: the stretch whose ends lie
/// nearest both poses, warped onto them. Two run one after the other where one alone doesn't get there (standing to a sitting pose over the
/// plain sit). Made from decoded clips; pure.
/// </summary>
internal sealed class TransitionGuides
{
    /// <summary>One guide, a pose a timeline frame. Marks: where its joints are, seen from the hips' spot on the floor.</summary>
    internal sealed record Guide(string Name, MotionTransform[][] Poses, Vector3[][] Marks, bool Two);

    /// <summary>A guide's ends may be this far from the transition's, in metres on a leg 0.86 m long.</summary>
    public const float FarthestFit = .20f;

    /// <summary>A guide plays at most this many times as fast as the game plays it.</summary>
    public const float FastestSpeed = 1.6f;

    /// <summary>The fewest timeline frames a change of posture takes.</summary>
    private const int FewestFrames = 16;

    /// <summary>Two clips run on from each other when their poses are this near, in metres on a leg 0.86 m long.</summary>
    private const float RunsOn = .08f;

    private static readonly (string Bone, float Weight)[] Joints =
    [
        ("j_kosi", 3), ("j_kao", 1), ("j_te_l", .5f), ("j_te_r", .5f), ("j_asi_b_l", 1.5f), ("j_asi_b_r", 1.5f), ("j_asi_d_l", 1.5f), ("j_asi_d_r", 1.5f), ("j_sebo_c", 1),
    ];

    private readonly int[] joints;
    private readonly ImmutableArray<Guide> guides;

    private TransitionGuides(TransitionBody body, IEnumerable<(string Name, bool Back, MotionClip Clip)> clips)
    {
        Body = body;
        var index = MotionEvaluator.Index(body.Skeleton);
        joints = [.. Joints.Select(joint => index[joint.Bone])];
        var single = new List<(Guide Guide, bool Back, int Source)>();
        var source = 0;
        foreach (var (name, back, clip) in clips)
        {
            if (Poses(body, clip) is not { Length: > 6 } poses)
                continue;
            single.Add((Make(name, poses, false), false, source));
            // A change of sitting pose has no way back in the game: played backwards it is one.
            if (back)
                single.Add((Make(name, [.. poses.Reverse()], false), true, source));
            source++;
        }
        var all = single.Select(one => one.Guide).ToList();
        foreach (var one in single)
            foreach (var two in single)
                if (one.Source != two.Source && Distance(one.Guide.Marks[^1], two.Guide.Marks[0]) < RunsOn)
                    all.Add(Make(one.Guide.Poses.Length >= two.Guide.Poses.Length ? one.Guide.Name : two.Guide.Name, Run(one.Guide.Poses, two.Guide.Poses), true));
        guides = [.. all];
    }

    public TransitionBody Body { get; }

    /// <summary>
    /// The guides for <paramref name="skeleton"/> from <paramref name="clips"/>, each with the name the user reads and whether it also goes
    /// backwards; null for a skeleton without a person's body.
    /// </summary>
    public static TransitionGuides? Of(SkeletonDescription skeleton, IEnumerable<(string Name, bool Back, MotionClip Clip)> clips) =>
        TransitionBody.Of(skeleton) is { } body ? new TransitionGuides(body, clips) : null;

    private Guide Make(string name, MotionTransform[][] poses, bool two) =>
        new(name, poses, [.. poses.Select(pose => Marks(MotionEvaluator.ModelSpace(Body.Skeleton, pose)))], two);

    /// <summary>A clip's poses on the body's bones, a timeline frame apart; null when it lacks one of them.</summary>
    private static MotionTransform[][]? Poses(TransitionBody body, MotionClip clip)
    {
        var index = MotionEvaluator.Index(clip.Skeleton);
        var from = new int[body.Skeleton.Bones.Length];
        for (var b = 0; b < from.Length; b++)
            if (!index.TryGetValue(body.Skeleton.Bones[b].Name, out from[b]))
                return null;
        var frames = TimelineDocument.MotionFrames(clip.Duration) ?? 0;
        return [.. Enumerable.Range(0, frames + 1).Select(frame =>
        {
            var pose = clip.Pose(frame);
            return from.Select(b => pose[b] with { Rotation = Quaternion.Normalize(pose[b].Rotation) }).ToArray();
        })];
    }

    /// <summary>Two clips one after the other: the second starts where the first one's body is, its difference to the first's last pose fading out.</summary>
    private MotionTransform[][] Run(MotionTransform[][] one, MotionTransform[][] two)
    {
        var last = one[^1];
        var gap = last[Body.Hara].Position - two[0][Body.Hara].Position;
        gap.Y = 0;
        var moved = two.Select(pose =>
        {
            var copy = (MotionTransform[])pose.Clone();
            copy[Body.Hara] = copy[Body.Hara] with { Position = copy[Body.Hara].Position + gap };
            return copy;
        }).ToArray();
        var fade = Math.Min(12, moved.Length - 1);
        var first = moved[0];
        for (var k = fade - 1; k >= 0; k--)
            moved[k] = Warped(moved[k], first, last, first, first, TransitionGround.Ease((float)k / fade));
        return [.. one, .. moved.Skip(1)];
    }

    /// <summary>The joints of <paramref name="model"/> (model space) seen from the hips' spot on the floor, the way they face.</summary>
    private Vector3[] Marks(MotionTransform[] model)
    {
        var hips = model[Body.Hips].Position with { Y = 0 };
        var back = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -Body.Facing(model));
        return [.. joints.Select(joint => Vector3.Transform(model[joint].Position - hips, back) / Body.Scale)];
    }

    private static float Distance(Vector3[] a, Vector3[] b)
    {
        float sum = 0, weights = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sum += Joints[i].Weight * (a[i] - b[i]).LengthSquared();
            weights += Joints[i].Weight;
        }
        return MathF.Sqrt(sum / weights);
    }

    /// <summary>
    /// The guides from pose <paramref name="a"/> to <paramref name="b"/> (model space) for a transition <paramref name="frames"/> frames long, the
    /// best stretch of each and the best guide first; the fewest frames one that fits needs (0: none fits); and the frames the game itself
    /// takes for the best one.
    /// </summary>
    public (ImmutableArray<GuidePick> Picks, int Shortest, int Natural) Find(MotionTransform[] a, MotionTransform[] b, float frames)
    {
        Vector3[] marksA = Marks(a), marksB = Marks(b);
        var picks = new List<(float Cost, GuidePick Pick)>();
        var best = float.MaxValue;
        int shortest = 0, natural = 0;
        foreach (var guide in guides)
        {
            float[] fitA = [.. guide.Marks.Select(m => Distance(m, marksA))], fitB = [.. guide.Marks.Select(m => Distance(m, marksB))];
            if (fitA.Min() > FarthestFit || fitB.Min() > FarthestFit)
                continue;
            GuidePick? pick = null;
            var least = float.MaxValue;
            for (var i = 0; i < fitA.Length; i++)
            {
                if (fitA[i] > FarthestFit)
                    continue;
                for (var j = i + 6; j < fitB.Length; j++)
                {
                    if (fitB[j] > FarthestFit)
                        continue;
                    var speed = (j - i) / frames;
                    var needs = Math.Max(FewestFrames, (int)MathF.Ceiling((j - i) / FastestSpeed));
                    if (shortest == 0 || needs < shortest)
                        shortest = needs;
                    var fit = fitA[i] + fitB[j] + (guide.Two ? .02f : 0);
                    if (fit < best)
                        (best, natural) = (fit, j - i);
                    var cost = fit + .10f * Math.Max(0, Math.Abs(MathF.Log2(speed)) - .7f);
                    if (frames >= FewestFrames && speed <= FastestSpeed && cost < least)
                        (least, pick) = (cost, new GuidePick(guide, i, j, fitA[i], fitB[j]));
                }
            }
            if (pick != null)
                picks.Add((least, pick));
        }
        return ([.. picks.OrderBy(p => p.Cost).Select(p => p.Pick)], shortest, natural);
    }

    /// <summary>
    /// <paramref name="ends"/> filled with <paramref name="pick"/>: the guide's stretch turned the way the first pose faces, its differences to
    /// both ends let go of and picked up over the whole of it, each foot's only while the guide's own foot moves. The ends' speeds die away
    /// and the guide starts and stops gently; <paramref name="before"/> and <paramref name="after"/> are the poses a sample outside the ends.
    /// </summary>
    public TransitionWork Follow(GuidePick pick, TransitionWork ends, MotionTransform[] before, MotionTransform[] after)
    {
        var body = ends.Body;
        var n = ends.Last;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, body.Facing(ends.Model[0]) - body.Facing(MotionEvaluator.ModelSpace(body.Skeleton, pick.Guide.Poses[pick.I])));
        var carry = Math.Min(5f * ends.Rate, n / 4f);
        var poses = new MotionTransform[n + 1][];
        var models = new MotionTransform[n + 1][];
        for (var k = 0; k <= n; k++)
        {
            var at = pick.I + (pick.J - pick.I) * (k - NaturalFill.Coast(k, carry) + NaturalFill.Coast(n - k, carry) - NaturalFill.Coast(n, carry)) / (n - carry);
            var low = Math.Clamp((int)at, pick.I, pick.J - 1);
            var pose = poses[k] = [.. pick.Guide.Poses[low].Select((bone, b) => MotionEvaluator.Lerp(bone, pick.Guide.Poses[low + 1][b], at - low))];
            var model = MotionEvaluator.ModelSpace(body.Skeleton, pose);
            var hara = model[body.Hara];
            hara = hara with { Position = Vector3.Transform(hara.Position, turn), Rotation = Quaternion.Normalize(turn * hara.Rotation) };
            var parent = body.Skeleton.Bones[body.Hara].Parent;
            pose[body.Hara] = parent < 0 ? hara : MotionEvaluator.Relative(model[parent], hara);
            models[k] = MotionEvaluator.ModelSpace(body.Skeleton, pose);
        }
        var local = new MotionTransform[n + 1][];
        for (var k = 0; k <= n; k++)
            local[k] = k == 0 ? (MotionTransform[])ends.Local[0].Clone() : k == n ? (MotionTransform[])ends.Local[n].Clone()
                : Warped(poses[k], poses[0], NaturalFill.Coasted(ends.Local[0], before, NaturalFill.Coast(k, carry)),
                    poses[n], NaturalFill.Coasted(ends.Local[n], after, NaturalFill.Coast(n - k, carry)), TransitionGround.Ease((float)k / n));
        var work = new TransitionWork(body, local, ends.Rate);

        MotionTransform[] outBefore = MotionEvaluator.ModelSpace(body.Skeleton, before), outAfter = MotionEvaluator.ModelSpace(body.Skeleton, after);
        var feet = Enumerable.Range(0, 2).Select(leg => FootPath(work, models, leg, outBefore, outAfter, carry)).ToArray();
        var need = new float[n + 1];
        for (var leg = 0; leg < 2; leg++)
        {
            var limb = body.Legs[leg];
            var floor = Math.Min(0, Math.Min(body.Low(work.Model[0][limb.Bone], leg), body.Low(work.Model[n][limb.Bone], leg)));
            var knees = Math.Min(.04f * body.Scale, Math.Min(work.Model[0][limb.Chain.Mid].Position.Y, work.Model[n][limb.Chain.Mid].Position.Y));
            for (var k = 1; k < n; k++)
                need[k] = Math.Max(need[k], Math.Max(floor - body.Low(work.Model[k][limb.Bone], leg), knees - work.Model[k][limb.Chain.Mid].Position.Y));
        }
        var lift = TransitionGround.Widened(need, Math.Max(2, n / 10));
        for (var k = 1; k < n; k++)
        {
            work.MoveBody(k, new Vector3(0, lift[k], 0));
            for (var leg = 0; leg < 2; leg++)
                work.SetFoot(k, leg, feet[leg][k]);
        }
        TransitionGround.Settle(work);
        return work;
    }

    /// <summary><paramref name="pose"/> of a guide with its differences to both ends: the first's (<paramref name="a"/> against the guide's <paramref name="guideA"/>) turning into the last's by <paramref name="t"/>.</summary>
    private static MotionTransform[] Warped(MotionTransform[] pose, MotionTransform[] guideA, MotionTransform[] a, MotionTransform[] guideB, MotionTransform[] b, float t)
    {
        var warped = new MotionTransform[pose.Length];
        for (var x = 0; x < pose.Length; x++)
        {
            var first = Quaternion.Normalize(a[x].Rotation * Quaternion.Conjugate(guideA[x].Rotation));
            var last = MotionEvaluator.Align(Quaternion.Normalize(b[x].Rotation * Quaternion.Conjugate(guideB[x].Rotation)), first);
            warped[x] = new MotionTransform(pose[x].Position + Vector3.Lerp(a[x].Position - guideA[x].Position, b[x].Position - guideB[x].Position, t),
                Quaternion.Normalize(Quaternion.Slerp(first, last, t) * pose[x].Rotation), Vector3.Lerp(a[x].Scale, b[x].Scale, t));
        }
        return warped;
    }

    /// <summary>A foot's way: the guide's own (<paramref name="guide"/>, model space), its difference to the ends changing only as fast as the guide's foot moves.</summary>
    private static MotionTransform[] FootPath(TransitionWork work, MotionTransform[][] guide, int leg, MotionTransform[] before, MotionTransform[] after, float carry)
    {
        var body = work.Body;
        var n = work.Last;
        var bone = body.Legs[leg].Bone;
        MotionTransform a = work.Model[0][bone], b = work.Model[n][bone];
        var done = new float[n + 1];
        for (var k = 1; k <= n; k++)
        {
            var step = Vector3.Distance(guide[k][bone].Position, guide[k - 1][bone].Position) / body.Scale;
            // Under 2 mm a frame the guide stands; a hair of the plain ease still brings a foot that never moves to its end.
            done[k] = done[k - 1] + Math.Max(0, step - .002f / work.Rate) +
                      .00015f * work.Frames * (TransitionGround.Ease((float)k / n) - TransitionGround.Ease((float)(k - 1) / n));
        }
        Vector3 fromA = a.Position - guide[0][bone].Position, fromB = b.Position - guide[n][bone].Position;
        var turnA = Quaternion.Normalize(a.Rotation * Quaternion.Conjugate(guide[0][bone].Rotation));
        var turnB = MotionEvaluator.Align(Quaternion.Normalize(b.Rotation * Quaternion.Conjugate(guide[n][bone].Rotation)), turnA);
        var gap = new Vector2(fromB.X - fromA.X, fromB.Z - fromA.Z).Length();
        float lowA = body.Low(a, leg), lowB = body.Low(b, leg);
        var path = new MotionTransform[n + 1];
        for (var k = 0; k <= n; k++)
        {
            var r = done[k] / done[n];
            r = r * r * (3 - 2 * r);
            var place = guide[k][bone].Position + Vector3.Lerp(fromA + (a.Position - before[bone].Position) * NaturalFill.Coast(k, carry),
                fromB - (after[bone].Position - b.Position) * NaturalFill.Coast(n - k, carry), r);
            // The correction lifts the foot when the guide's own step doesn't.
            place.Y += Math.Min(.05f * body.Scale, gap * .2f) * TransitionGround.Bump(r);
            var foot = new MotionTransform(place, Quaternion.Normalize(Quaternion.Slerp(turnA, turnB, r) * guide[k][bone].Rotation), Vector3.One);
            var floor = Math.Min(0, lowA + (lowB - lowA) * r);
            path[k] = body.Low(foot, leg) is var low && k > 0 && k < n && low < floor ? foot with { Position = place + new Vector3(0, floor - low, 0) } : foot;
        }
        return path;
    }
}
