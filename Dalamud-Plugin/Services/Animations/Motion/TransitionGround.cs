using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A transition being worked out on a <see cref="TransitionBody"/>: every sample's local and model poses, the first and last of which never
/// change, at <see cref="Rate"/> samples a timeline frame.
/// </summary>
internal sealed class TransitionWork
{
    public TransitionWork(TransitionBody body, MotionTransform[][] local, int rate)
    {
        (Body, Local, Rate) = (body, local, rate);
        Model = [.. local.Select(pose => MotionEvaluator.ModelSpace(body.Skeleton, pose))];
    }

    public TransitionBody Body { get; }
    public int Rate { get; }
    public MotionTransform[][] Local { get; }
    public MotionTransform[][] Model { get; }

    /// <summary>The last sample.</summary>
    public int Last => Local.Length - 1;

    /// <summary>The length in timeline frames.</summary>
    public float Frames => (float)Last / Rate;

    public TransitionWork Copy() => new(Body, [.. Local.Select(pose => (MotionTransform[])pose.Clone())], Rate);

    /// <summary>Rises from 0 at both ends to 1 over <paramref name="frames"/> timeline frames, a third of the length at most.</summary>
    public float Inside(int sample, float frames) => TransitionGround.Ease(Math.Min(sample, Last - sample) / Math.Max(1e-3f, Math.Min(frames, Frames / 3) * Rate));

    /// <summary>Moves the whole body at <paramref name="sample"/> by <paramref name="by"/> (model space).</summary>
    public void MoveBody(int sample, Vector3 by)
    {
        var (local, model) = (Local[sample], Model[sample]);
        var parent = Body.Skeleton.Bones[Body.Hara].Parent;
        var turn = parent < 0 ? Quaternion.Identity : Quaternion.Inverse(Quaternion.Normalize(model[parent].Rotation));
        local[Body.Hara] = local[Body.Hara] with { Position = local[Body.Hara].Position + Vector3.Transform(by, turn) };
        MotionEvaluator.ModelSpace(Body.Skeleton, local, model);
    }

    /// <summary>Bends leg <paramref name="leg"/> so its foot is at <paramref name="foot"/> (model space), as near as the leg reaches.</summary>
    public void SetFoot(int sample, int leg, MotionTransform foot)
    {
        var limb = Body.Legs[leg];
        PinSolver.Reach(Body.Skeleton, Local[sample], Model[sample], limb.Chain, foot.Position, limb.Rest);
        PinSolver.HoldTurn(Body.Skeleton, Local[sample], Model[sample], limb.Bone, foot.Rotation);
    }
}

/// <summary>What a transition does wrong, in metres on a leg 0.86 m long: how far the feet slide on the floor, how deep a sole or knee goes under it, how deep the limbs go into the body, how many degrees a limb's joint bends past its range, each beyond what the ends have, and the hardest any joint of a limb changes its speed, in metres a frame a frame.</summary>
internal readonly record struct TransitionFlaws(float Slide, float Under, float Through, float Bent, float Jolt);

/// <summary>
/// The floor and the body's own volume, which every transition and join keeps to: soles and knees stay above the floor, arms go round the trunk
/// and thighs. Every correction fades to nothing at both ends. Pure.
/// </summary>
internal static class TransitionGround
{
    /// <summary>A sole this near the floor bears on it, on a leg 0.86 m long.</summary>
    private const float Contact = .02f;

    /// <summary>Rises from 0 to 1, level at both ends; 0 and 1 outside.</summary>
    public static float Ease(float s) => MotionCutter.Rise(Math.Clamp(s, 0, 1));

    /// <summary>0 at both ends and outside, 1 in the middle, level at all three.</summary>
    public static float Bump(float s) => s <= 0 || s >= 1 ? 0 : 16 * s * s * (1 - s) * (1 - s);

    /// <summary>A joint's change of speed the corrections may add, and one they may come to anyway, in metres a frame a frame on a leg 0.86 m long.</summary>
    private const float AddedJolt = .05f, FineJolt = .1f;

    /// <summary><paramref name="blend"/> kept out of the floor and the body as <see cref="Settle"/> does; as it is when that would jerk a limb.</summary>
    public static TransitionWork Settled(TransitionWork blend, TransitionWork? own = null)
    {
        var settled = blend.Copy();
        Settle(settled, own);
        return Jolt(settled) <= Math.Max(FineJolt, Jolt(blend) + AddedJolt) ? settled : blend;
    }

    /// <summary>
    /// The hardest any joint of a limb changes its speed, in metres a frame a frame on a leg 0.86 m long; at the ends too with the poses a
    /// sample outside them (model space).
    /// </summary>
    private static float Jolt(TransitionWork work, MotionTransform[]? before = null, MotionTransform[]? after = null)
    {
        var jolt = 0f;
        var n = work.Last;
        foreach (var chain in work.Body.Legs.Select(leg => leg.Chain).Concat(work.Body.Arms.Select(arm => arm.Chain)))
            foreach (var joint in new[] { chain.Root, chain.Mid, chain.End })
                for (var k = 0; k <= n; k++)
                    if ((k == 0 ? before : work.Model[k - 1]) is { } was && (k == n ? after : work.Model[k + 1]) is { } next)
                        jolt = Math.Max(jolt, (next[joint].Position - 2 * work.Model[k][joint].Position + was[joint].Position).Length());
        return jolt * work.Rate * work.Rate / work.Body.Scale;
    }

    /// <summary>
    /// Keeps <paramref name="work"/> above the floor and its arms out of its body. <paramref name="own"/> holds the motion the poses were
    /// blended from: what it already does isn't changed.
    /// </summary>
    public static void Settle(TransitionWork work, TransitionWork? own = null)
    {
        AboveFloor(work, own);
        ClearArms(work, own);
    }

    /// <summary>Raises the feet out of the floor, then the body where a knee is still in it.</summary>
    private static void AboveFloor(TransitionWork work, TransitionWork? own)
    {
        var body = work.Body;
        var n = work.Last;
        var feet = new MotionTransform[2][];
        for (var leg = 0; leg < 2; leg++)
        {
            var bone = body.Legs[leg].Bone;
            feet[leg] = [.. work.Model.Select(pose => pose[bone])];
            var ends = Math.Min(0, Math.Min(body.Low(feet[leg][0], leg), body.Low(feet[leg][n], leg)));
            var need = new float[n + 1];
            for (var k = 1; k < n; k++)
                need[k] = Math.Min(ends, own == null ? 0 : body.Low(own.Model[k][bone], leg)) - body.Low(feet[leg][k], leg);
            if (need.Max() < .003f * body.Scale)
                continue;
            // The need itself comes and goes gently, so it is only rounded off a little: spread wider, it would jump at the ends.
            var raise = Widened(need, work.Rate);
            for (var k = 1; k < n; k++)
                if (raise[k] > 1e-5f)
                {
                    feet[leg][k] = feet[leg][k] with { Position = feet[leg][k].Position + new Vector3(0, raise[k], 0) };
                    work.SetFoot(k, leg, feet[leg][k]);
                }
        }
        LiftKnees(work, own, feet);
    }

    /// <summary>Lifts the body where a knee is under the floor, the feet staying at <paramref name="feet"/>.</summary>
    private static void LiftKnees(TransitionWork work, TransitionWork? own, MotionTransform[][] feet)
    {
        var body = work.Body;
        var n = work.Last;
        var need = new float[n + 1];
        for (var leg = 0; leg < 2; leg++)
        {
            var knee = body.Legs[leg].Chain.Mid;
            var ends = Math.Min(.04f * body.Scale, Math.Min(work.Model[0][knee].Position.Y, work.Model[n][knee].Position.Y));
            for (var k = 1; k < n; k++)
                need[k] = Math.Max(need[k], Math.Min(ends, own?.Model[k][knee].Position.Y ?? ends) - work.Model[k][knee].Position.Y);
        }
        if (need.Max() < .003f * body.Scale)
            return;
        var lift = Widened(need, work.Rate);
        for (var k = 1; k < n; k++)
        {
            if (lift[k] <= 1e-5f)
                continue;
            work.MoveBody(k, new Vector3(0, lift[k], 0));
            for (var leg = 0; leg < 2; leg++)
                work.SetFoot(k, leg, feet[leg][k]);
        }
    }

    /// <summary><paramref name="need"/> spread over the samples around it and smoothed, so it comes and goes gently; nothing at the ends.</summary>
    public static float[] Widened(float[] need, int reach)
    {
        var n = need.Length - 1;
        var wide = new Vector3[n + 1];
        for (var k = 1; k < n; k++)
            for (var j = Math.Max(1, k - reach); j <= Math.Min(n - 1, k + reach); j++)
                wide[k].Y = Math.Max(wide[k].Y, need[j]);
        Smooth(wide, reach);
        return [.. wide.Select(v => v.Y)];
    }

    /// <summary>Averages each sample with those <paramref name="reach"/> around it, the nearer the more; the ends stay at nothing.</summary>
    public static void Smooth(Vector3[] values, int reach)
    {
        var n = values.Length - 1;
        var old = (Vector3[])values.Clone();
        for (var k = 1; k < n; k++)
        {
            Vector3 sum = default;
            for (var j = Math.Max(1 - k, -reach); j <= Math.Min(n - 1 - k, reach); j++)
                sum += old[k + j] * (reach + 1 - Math.Abs(j));
            values[k] = sum / ((reach + 1) * (reach + 1));
        }
    }

    /// <summary>Bows each arm out of the trunk and the thighs where it goes deeper into them than the ends have it.</summary>
    public static void ClearArms(TransitionWork work, TransitionWork? own = null)
    {
        var body = work.Body;
        var n = work.Last;
        foreach (var (chain, left) in body.Arms)
        {
            var parts = body.ArmParts[left ? 0 : 1];
            var pairs = parts.SelectMany(arm => body.Trunk.Select(trunk => (Arm: arm, Trunk: trunk,
                A: Math.Max(-.01f, TransitionBody.Depth(work.Model[0], arm, trunk)), B: Math.Max(-.01f, TransitionBody.Depth(work.Model[n], arm, trunk))))).ToArray();
            MotionTransform[][]? unmoved = null;
            var push = new Vector3[n + 1];
            for (var pass = 0; pass < 4; pass++)
            {
                var add = new Vector3[n + 1];
                var any = false;
                for (var k = 1; k < n; k++)
                {
                    var (worst, ease) = (.003f * body.Scale, Ease((float)k / n));
                    foreach (var (arm, trunk, a, b) in pairs)
                    {
                        var allowed = a + (b - a) * ease;
                        var over = TransitionBody.Depth(work.Model[k], arm, trunk) - allowed;
                        if (over <= worst || own != null && (over = Math.Min(over, over + allowed - TransitionBody.Depth(own.Model[k], arm, trunk))) <= worst)
                            continue;
                        // An arm whose line crosses the body's leaves it on its own side.
                        var out_ = work.Model[k][body.Legs[0].Chain.Root].Position - work.Model[k][body.Legs[1].Chain.Root].Position;
                        add[k] = TransitionBody.Away(work.Model[k], arm, trunk, Vector3.Normalize(left ? out_ : -out_)) * over;
                        (worst, any) = (over, true);
                    }
                }
                if (!any)
                    break;
                unmoved ??= [.. work.Local.Select(pose => (MotionTransform[])pose.Clone())];
                var span = Math.Max(2, n / 6);
                var wide = new Vector3[n + 1];
                for (var k = 1; k < n; k++)
                    for (var j = Math.Max(1, k - span); j <= Math.Min(n - 1, k + span); j++)
                    {
                        var near = add[j] * (1 - Math.Abs(j - k) / (span + 1f));
                        if (near.Length() > wide[k].Length())
                            wide[k] = near;
                    }
                Smooth(wide, Math.Max(1, span / 2));
                for (var k = 1; k < n; k++)
                {
                    push[k] += wide[k] * 1.3f;
                    if (push[k].Length() < 1e-4f)
                        continue;
                    unmoved[k].CopyTo(work.Local[k], 0);
                    MotionEvaluator.ModelSpace(body.Skeleton, work.Local[k], work.Model[k]);
                    var by = push[k] * Math.Min(1, .25f * body.Scale / push[k].Length());
                    // The arm swings whole from the shoulder: bent anew, an elbow near straight would change sides from one sample to the next.
                    var model = work.Model[k];
                    var (shoulder, hand) = (model[chain.Root], model[chain.End]);
                    var swing = PinSolver.Between(Vector3.Normalize(hand.Position - shoulder.Position), Vector3.Normalize(hand.Position + by - shoulder.Position));
                    PinSolver.HoldTurn(body.Skeleton, work.Local[k], model, chain.Root, swing * shoulder.Rotation);
                    PinSolver.HoldTurn(body.Skeleton, work.Local[k], model, chain.End, hand.Rotation);
                }
            }
        }
    }

    /// <summary>How much deeper than at the ends the lower legs go into each other: the deepest, and all samples' mean.</summary>
    public static (float Worst, float Mean) LegsCross(TransitionWork work)
    {
        var n = work.Last;
        float worst = 0, sum = 0;
        foreach (var left in work.Body.LegParts[0])
            foreach (var right in work.Body.LegParts[1])
            {
                var ends = Math.Max(0, Math.Max(TransitionBody.Depth(work.Model[0], left, right), TransitionBody.Depth(work.Model[n], left, right)));
                for (var k = 1; k < n; k++)
                {
                    var over = Math.Max(0, TransitionBody.Depth(work.Model[k], left, right) - ends);
                    worst = Math.Max(worst, over);
                    sum += over;
                }
            }
        return (worst, sum / n);
    }

    /// <summary>
    /// What <paramref name="work"/> does wrong, sizes brought to a leg 0.86 m long so every body is judged alike. <paramref name="before"/> and
    /// <paramref name="after"/> are the poses a sample outside it (model space).
    /// </summary>
    public static TransitionFlaws Flaws(TransitionWork work, MotionTransform[] before, MotionTransform[] after)
    {
        var body = work.Body;
        var n = work.Last;
        float slide = 0, under = 0, through = LegsCross(work).Worst;
        for (var leg = 0; leg < 2; leg++)
        {
            var bone = body.Legs[leg].Bone;
            var sole = body.Soles[leg];
            (Vector3 Heel, Vector3 Ball) At(int k)
            {
                var foot = work.Model[k][bone];
                return (foot.Position + Vector3.Transform(sole.Heel, foot.Rotation), foot.Position + Vector3.Transform(sole.Ball, foot.Rotation));
            }
            var ends = Math.Min(0, Math.Min(body.Low(work.Model[0][bone], leg), body.Low(work.Model[n][bone], leg)));
            var last = At(0);
            for (var k = 1; k <= n; k++)
            {
                var now = At(k);
                bool heel = Math.Max(last.Heel.Y, now.Heel.Y) < Contact * body.Scale, ball = Math.Max(last.Ball.Y, now.Ball.Y) < Contact * body.Scale;
                float Moved(Vector3 a, Vector3 b) => new Vector2(b.X - a.X, b.Z - a.Z).Length();
                // A foot rolling over its ball isn't sliding: the end that moves less counts.
                slide += heel && ball ? Math.Min(Moved(last.Heel, now.Heel), Moved(last.Ball, now.Ball)) : heel ? Moved(last.Heel, now.Heel) : ball ? Moved(last.Ball, now.Ball) : 0;
                under = Math.Max(under, ends - Math.Min(now.Heel.Y, now.Ball.Y));
                last = now;
            }
            var knee = body.Legs[leg].Chain.Mid;
            var lowest = Math.Min(.04f * body.Scale, Math.Min(work.Model[0][knee].Position.Y, work.Model[n][knee].Position.Y));
            under = Math.Max(under, work.Model.Max(pose => lowest - pose[knee].Position.Y));
        }
        foreach (var arm in body.ArmParts.SelectMany(parts => parts))
            foreach (var trunk in body.Trunk)
            {
                var ends = Math.Max(0, Math.Max(TransitionBody.Depth(work.Model[0], arm, trunk), TransitionBody.Depth(work.Model[n], arm, trunk)));
                for (var k = 1; k < n; k++)
                    through = Math.Max(through, TransitionBody.Depth(work.Model[k], arm, trunk) - ends);
            }
        var bent = 0f;
        foreach (var chain in body.Legs.Select(leg => leg.Chain).Concat(body.Arms.Select(arm => arm.Chain)))
            foreach (var joint in new[] { chain.Root, chain.Mid, chain.End })
            {
                if (JointLimits.For(body.Skeleton, joint) is not { } limit)
                    continue;
                var rest = body.Skeleton.Bones[joint].Reference.Rotation;
                float Past(int k) => JointLimits.Excess(limit, JointLimits.Angles(rest, work.Local[k][joint].Rotation), default);
                var ends = Math.Max(Past(0), Past(n));
                for (var k = 1; k < n; k++)
                    bent = Math.Max(bent, Past(k) - ends);
            }
        return new TransitionFlaws(slide / body.Scale, under / body.Scale, through / body.Scale, bent, Jolt(work, before, after));
    }
}
