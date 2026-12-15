using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>Turn with IK: the joints' ranges, the wrist helper, the limb, head and spine solves, and the keys they become.</summary>
internal static class TurnIkFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Limits(check);
        Wrist(check);
        Limbs(check);
        Sweeps(check);
        Carry(check);
        Keys(check);
    }

    /// <summary>A Turn with IK becomes an offset's or a pose's keys: the solved bones and the wrist helper, scaled by the layer's weight.</summary>
    private static void Keys(Action<bool, string> check)
    {
        var body = Body();
        var rest = Rest();
        var arm = PinChains.Chain(body, new MotionPin("j_te_l"));
        // The clip: elbow bent 90°, the forearm rolled to its end. The target needs the elbow to swing, as in Limbs.
        var before = Elbow(rest, 77.4f);
        before[ForearmL] = before[ForearmL] with { Rotation = Quaternion.Normalize(before[ForearmL].Rotation * Q(Vector3.UnitX, 70)) };
        var beforeModel = MotionEvaluator.ModelSpace(body, before);
        var (swung, swungModel) = (before.ToArray(), beforeModel.ToArray());
        PinSolver.Reach(body, swung, swungModel, arm, beforeModel[HandL].Position, PinSolver.Rest(body, arm), 1, 30);
        var target = Quaternion.Normalize(swungModel[ForearmL].Rotation * JointLimits.FromAngles(rest[HandL].Rotation, new(90, 0, 0)));
        var turn = Quaternion.Normalize(target * Quaternion.Inverse(beforeModel[HandL].Rotation));
        TimelineDocument Turned(TimelineDocument doc, string[] bones, Quaternion by, TurnIkState? state = null)
        {
            var layer = MotionEdits.Find(doc, "m1")!;
            var through = MotionEvaluator.ApplyAt(body, before, [layer], 0);
            return PoseEdits.TurnIk(doc, layer, 0, body, before, through, before, bones, by, MotionEvaluator.Weight(layer, 0), 0, state ?? new TurnIkState());
        }

        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            // Three quarters: a key carries at most 179° times the weight, and the hand turns 95°.
            foreach (var amount in new[] { 1f, .75f })
            {
                var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "three quarter" : "full")} weight";
                var keyed = Turned(Doc(BoneLayer(kind, amount)), ["j_te_l"], turn);
                var landed = MotionEvaluator.ModelSpace(body, Landed(body, before, keyed));
                check(Degrees(landed[HandL].Rotation, target) < .1f && Vector3.Distance(landed[HandL].Position, beforeModel[HandL].Position) < .001f,
                    $"{name}: the keyed turn lands the hand turned as asked, in place ({Degrees(landed[HandL].Rotation, target):0.0}° off)");
                var keys = MotionEdits.Find(keyed, "m1")!.Keys.Single().Bones.Keys.ToHashSet();
                check(keys.Contains("j_te_l") && keys.Contains("j_ude_a_l") && keys.Contains("n_hte_l") && keys.IsSubsetOf(["j_ude_a_l", "j_ude_b_l", "j_te_l", "n_hte_l"]),
                    $"{name}: keys the arm's turned bones and the helper, nothing else ({string.Join(", ", keys.Order(StringComparer.Ordinal))})");
                var local = Landed(body, before, keyed);
                var hand = PoseEdits.HelperTurn(body, HandL, before[HandL].Rotation, local[HandL].Rotation, before[HelperL].Rotation);
                check(Degrees(local[HelperL].Rotation, hand) < .1f && Bend(local, HelperL) < .1f, $"{name}: the helper holds half the hand's roll, none of its bend");
            }

        // The same total turn in 50 steps, each solved from the start, ends where one step does.
        var once = Landed(body, before, Turned(Doc(BoneLayer(MotionLayerKind.Offset, 1)), ["j_te_l"], turn));
        var steps = Doc(BoneLayer(MotionLayerKind.Offset, 1));
        var state = new TurnIkState();
        for (var i = 1; i <= 50; i++)
            steps = Turned(steps, ["j_te_l"], MotionEvaluator.Pow(turn, i / 50f), state);
        check(MaxDegrees(Landed(body, before, steps), once) < .05f, "a long turn ends where one step to the same place does");
        // There and back: the bones a frame turned key back when the next frame no longer needs them.
        var back = Doc(BoneLayer(MotionLayerKind.Offset, 1));
        var backState = new TurnIkState();
        back = Turned(back, ["j_te_l"], turn, backState);
        back = Turned(back, ["j_te_l"], Quaternion.Identity, backState);
        check(MaxDegrees(Landed(body, before, back), before) < .05f, "a turn brought back to where it began leaves the arm as the clip has it");
        // A start pose that differs from the frame's on a bone the turn never moves (the head here) leaves that bone unkeyed.
        var stale = before.ToArray();
        stale[Head] = stale[Head] with { Rotation = Quaternion.Normalize(stale[Head].Rotation * Q(Vector3.UnitY, 30)) };
        var staleDoc = Doc(BoneLayer(MotionLayerKind.Offset, 1));
        var staleLayer = MotionEdits.Find(staleDoc, "m1")!;
        var staleKeys = MotionEdits.Find(PoseEdits.TurnIk(staleDoc, staleLayer, 0, body, before, MotionEvaluator.ApplyAt(body, before, [staleLayer], 0), stale,
            ["j_te_l"], turn, 1, 0, new TurnIkState()), "m1")!.Keys.Single().Bones;
        check(!staleKeys.ContainsKey("j_kao"), "a turn keys back only bones it keyed, not every bone its start differs on");

        var faint = Doc(BoneLayer(MotionLayerKind.Pose, .01f));
        check(ReferenceEquals(Turned(faint, ["j_te_l"], turn), faint), "a layer that barely applies keys nothing");
        var twisted = rest.ToArray();
        twisted[HandL] = twisted[HandL] with { Rotation = JointLimits.FromAngles(rest[HandL].Rotation, new(105, 0, 0)) };
        var still = Doc(BoneLayer(MotionLayerKind.Pose, 1));
        var stillLayer = MotionEdits.Find(still, "m1")!;
        check(ReferenceEquals(PoseEdits.TurnIk(still, stillLayer, 0, body, twisted, twisted, twisted, ["j_te_l"], Quaternion.Identity, 1, 0, new TurnIkState()), still),
            "starting a turn keys nothing until the gizmo moves");

        var together = Q(Vector3.UnitY, 120);
        var both = Turned(Doc(BoneLayer(MotionLayerKind.Offset, 1)), ["j_te_l", "j_kao"], together);
        var bothKeys = MotionEdits.Find(both, "m1")!.Keys.Single().Bones;
        var bothModel = MotionEvaluator.ModelSpace(body, Landed(body, before, both));
        check(new[] { HandL, Head }.All(b => Degrees(bothModel[b].Rotation, Quaternion.Normalize(together * beforeModel[b].Rotation)) < .1f) &&
              !bothKeys.ContainsKey("j_kubi") && !bothKeys.ContainsKey("j_ude_b_l") && bothKeys.ContainsKey("j_kao") && bothKeys.ContainsKey("n_hte_l"),
            "several bones key their turns as asked, past their ranges, the hand's helper with them");
    }

    /// <summary>The head's turn carries down the neck and back, each joint clamped; other bones clamp alone; several bones each clamp.</summary>
    private static void Carry(Action<bool, string> check)
    {
        var body = Body();
        var rest = Rest();
        var restModel = MotionEvaluator.ModelSpace(body, rest);
        // The back stands straight up, so every back bone's X is vertical: a head twist is a yaw for all of them.
        Quaternion HeadTwist(MotionTransform[] start, float degrees) => Quaternion.Normalize(MotionEvaluator.ModelSpace(body, start)[Head].Rotation * Q(Vector3.UnitX, degrees));

        var (changed, local, model) = Solve(body, rest, Head, HeadTwist(rest, 20));
        check(changed.SequenceEqual([Head]), "a head turn inside its range turns only the head");
        var target = HeadTwist(rest, 70);
        (changed, local, model) = Solve(body, rest, Head, target);
        check(changed.SequenceEqual([Neck, Head]) && Degrees(model[Head].Rotation, target) < .05f && Math.Abs(Twist(local, Neck) - 40) < .05f,
            "past the head's range the neck turns too");

        // The back's base already twisted 100° of its 125: head 30 + neck 60 + j_sebo_c 25 + j_sebo_b 20 + j_sebo_a 25 = 160 of a 170° turn.
        var spun = rest.ToArray();
        spun[SpineA] = spun[SpineA] with { Rotation = Quaternion.Normalize(spun[SpineA].Rotation * Q(Vector3.UnitX, 100)) };
        target = HeadTwist(spun, 170);
        (changed, local, model) = Solve(body, spun, Head, target);
        check(changed.SequenceEqual([SpineA, SpineB, Chest, Neck, Head]) && local[Kosi] == spun[Kosi] && InRange(body, local, spun, [SpineA, SpineB, Chest, Neck, Head]) &&
              Math.Abs(Degrees(model[Head].Rotation, target) - 10) < .5f,
            $"the turn carries down the back, stops short when the back runs out and never reaches the hips ({Degrees(model[Head].Rotation, target):0.0}° short)");

        // A bone turned on its own (not a hand, foot, head or back bone) turns as asked, past its range too, and moves nothing else.
        var curl = Quaternion.Normalize(restModel[IndexBL].Rotation * Q(-Vector3.UnitZ, 170));
        (changed, local, model) = Solve(body, rest, IndexBL, curl);
        check(changed.SequenceEqual([IndexBL]) && local[HandL] == rest[HandL] && local[IndexAL] == rest[IndexAL] && !InRange(body, local, rest, [IndexBL]) &&
              Degrees(model[IndexBL].Rotation, curl) < .05f, "a finger turns as asked past its range, nothing carried over");
        var hips = Quaternion.Normalize(Q(Vector3.UnitY, 120) * restModel[Kosi].Rotation);
        (changed, _, model) = Solve(body, rest, Kosi, hips);
        check(changed.SequenceEqual([Kosi]) && Degrees(model[Kosi].Rotation, hips) < .01f, "the hips turn freely");
        var upper = Quaternion.Normalize(restModel[UpperArmL].Rotation * Q(Vector3.UnitY, 120));
        (changed, local, model) = Solve(body, rest, UpperArmL, upper);
        check(changed.SequenceEqual([UpperArmL]) && Degrees(model[UpperArmL].Rotation, upper) < .01f && local[ClavicleL] == rest[ClavicleL],
            "an upper arm turns as asked past its range, alone");
        // A thigh the pose already has past its range turns further out, not sideways.
        var spread = rest.ToArray();
        spread[ThighL] = spread[ThighL] with { Rotation = JointLimits.FromAngles(rest[ThighL].Rotation, new(-4, -84, -81)) };
        var wider = Quaternion.Normalize(MotionEvaluator.ModelSpace(body, spread)[ThighL].Rotation * Q(Vector3.UnitY, -30));
        (changed, _, model) = Solve(body, spread, ThighL, wider);
        check(changed.SequenceEqual([ThighL]) && Degrees(model[ThighL].Rotation, wider) < .01f, "a thigh past its range turns further out as asked");
    }

    /// <summary>A hand or a foot turned with IK: the wrist, then the forearm's roll, then the elbow or knee swinging, the end staying put.</summary>
    private static void Limbs(Action<bool, string> check)
    {
        var body = Body();
        var rest = Rest();
        var arm = PinChains.Chain(body, new MotionPin("j_te_l"));
        var armRest = PinSolver.Rest(body, arm);

        // Reach aimed where the hand is, with no bend, leaves the arm as it is: at rest, straight, and bent past MaxBend.
        foreach (var (shape, elbow) in new[] { ("the rest arm", 0f), ("a straight arm", -12.6f), ("an arm bent 155°", 142.4f) })
        {
            var start = Elbow(rest, elbow);
            var startModel = MotionEvaluator.ModelSpace(body, start);
            var (after, afterModel) = (start.ToArray(), startModel.ToArray());
            PinSolver.Reach(body, after, afterModel, arm, startModel[HandL].Position, armRest, 1, 0);
            check(MaxDegrees(after, start) < .01f && MaxDistance(afterModel, startModel) < 1e-5f, $"{shape}: reaching where the hand is leaves the arm as it is");
        }

        var restModel = MotionEvaluator.ModelSpace(body, rest);
        var inside = HandTarget(body, rest, new(30, 0, 20));
        var first = new TurnIkState();
        var (changed, local, model) = Solve(body, rest, HandL, inside, first);
        check(changed.SequenceEqual([HandL]) && Degrees(model[HandL].Rotation, inside) < .01f, "a turn inside the wrist's range turns only the hand");
        check(first.Bend == 0 && first.Last is { } solved && Degrees(solved, inside) < .01f, $"a first frame inside the wrist's range picks no swing and keeps its target (swing {first.Bend})");

        var rolled = HandTarget(body, rest, new(120, 0, 0));
        (changed, local, model) = Solve(body, rest, HandL, rolled);
        check(changed.SequenceEqual([ForearmL, HandL]) && Math.Abs(Twist(local, ForearmL) - 25) < .1f && Degrees(model[HandL].Rotation, rolled) < .01f,
            "the forearm rolls by what the wrist can't");

        // Past both, reachable by construction: from an elbow bent 90° with the forearm rolled as far as it goes (70°), the arm swung 30°
        // about the line to the hand, the hand then twisted 90°. The forearm can't roll further, so only the swing gets there.
        var bent = Elbow(rest, 77.4f);
        var bentModel = MotionEvaluator.ModelSpace(body, bent);
        var wound = bent.ToArray();
        wound[ForearmL] = wound[ForearmL] with { Rotation = Quaternion.Normalize(wound[ForearmL].Rotation * Q(Vector3.UnitX, 70)) };
        var woundModel = MotionEvaluator.ModelSpace(body, wound);
        var (swung, swungModel) = (wound.ToArray(), woundModel.ToArray());
        PinSolver.Reach(body, swung, swungModel, arm, woundModel[HandL].Position, armRest, 1, 30);
        var both = Quaternion.Normalize(swungModel[ForearmL].Rotation * JointLimits.FromAngles(rest[HandL].Rotation, new(90, 0, 0)));
        var handLimit = JointLimits.For(body, HandL)!.Value;
        check(JointLimits.Excess(handLimit, JointLimits.Angles(rest[HandL].Rotation, Quaternion.Inverse(woundModel[ForearmL].Rotation) * both), Vector3.Zero) > 0 &&
              Math.Abs(Twist(wound, ForearmL) - 70) < .01f, "the swung target is past the wrist from the arm as it starts, the forearm rolled all the way");
        var state = new TurnIkState();
        (changed, local, model) = Solve(body, wound, HandL, both, state);
        check(changed.Contains(UpperArmL) && Degrees(model[HandL].Rotation, both) < .01f && Vector3.Distance(model[HandL].Position, woundModel[HandL].Position) < 1e-4f,
            $"past both the elbow swings; the hand ends turned as asked and stays put (turned {string.Join(",", changed)}, {Degrees(model[HandL].Rotation, both):0.000}° off, " +
            $"{Vector3.Distance(model[HandL].Position, woundModel[HandL].Position) * 1000:0.000} mm, swing {state.Bend})");
        check(InRange(body, local, wound, [UpperArmL, ForearmL, HandL]) && Math.Abs(state.Bend!.Value) <= 30.5f, "no arm joint leaves its range, and the swing is no bigger than it needs");

        var far = HandTarget(body, bent, new(300, 0, 170));
        (changed, local, model) = Solve(body, bent, HandL, far);
        check(InRange(body, local, bent, [UpperArmL, ForearmL, HandL]) && Vector3.Distance(model[HandL].Position, bentModel[HandL].Position) < 1e-4f && Finite(local),
            "an unreachable turn stops at the nearest the arm can give, the hand in place");

        // Never push back: the clip has the wrist twisted 105°, past its 95.
        var twisted = rest.ToArray();
        twisted[HandL] = twisted[HandL] with { Rotation = JointLimits.FromAngles(rest[HandL].Rotation, new(105, 0, 0)) };
        var twistedModel = MotionEvaluator.ModelSpace(body, twisted);
        (changed, local, _) = Solve(body, twisted, HandL, twistedModel[HandL].Rotation);
        check(changed.Length == 0 && MaxDegrees(local, twisted) < .01f, "a clip already past the wrist's range doesn't pop when the turn begins");
        (_, local, _) = Solve(body, twisted, HandL, HandTarget(body, twisted, new(110, 0, 0)));
        check(Twist(local, HandL) < 105.01f, "a wrist past its range turns no further out");
        (changed, local, _) = Solve(body, twisted, HandL, HandTarget(body, twisted, new(100, 0, 0)));
        check(Math.Abs(Twist(local, HandL) - 100) < .01f && changed.SequenceEqual([HandL]), "a wrist past its range turns back in");

        // A sweep round the forearm and back, each frame solved from the start with one state.
        var axis = Vector3.Transform(Vector3.Normalize(body.Bones[HandL].Reference.Position), bentModel[ForearmL].Rotation);
        var sweep = new TurnIkState();
        var (maxStep, last, swept) = (0f, 0f, 0f);
        for (var i = 0; i <= 90; i++)
        {
            var angle = 4f * (i <= 45 ? i : 90 - i);
            (_, local, model) = Solve(body, bent, HandL, Q(axis, angle) * bentModel[HandL].Rotation, sweep);
            var bend = sweep.Bend ?? 0;
            maxStep = Math.Max(maxStep, Math.Abs(bend - last));
            swept = Math.Max(swept, Math.Abs(bend));
            last = bend;
        }
        check(maxStep < 10 && swept > 1, $"the elbow never jumps sides between frames of a sweep (largest step {maxStep:0.0}°, widest swing {swept:0.0}°)");

        // A foot, reachable by construction: the leg swung 25°, then the ankle twisted 40°.
        var leg = PinChains.Chain(body, new MotionPin("j_asi_d_l"));
        var (legSwung, legModel) = (rest.ToArray(), restModel.ToArray());
        PinSolver.Reach(body, legSwung, legModel, leg, restModel[FootL].Position, PinSolver.Rest(body, leg), 1, 25);
        var foot = Quaternion.Normalize(legModel[CalfL].Rotation * JointLimits.FromAngles(rest[FootL].Rotation, new(40, 0, 0)));
        check(JointLimits.Excess(JointLimits.For(body, FootL)!.Value, JointLimits.Angles(rest[FootL].Rotation, Quaternion.Inverse(restModel[CalfL].Rotation) * foot), Vector3.Zero) > 0,
            "the swung foot target is past the ankle from the leg as it starts");
        (changed, local, model) = Solve(body, rest, FootL, foot);
        check(changed.Contains(ThighL) && local[CalfL] == rest[CalfL] && Vector3.Distance(model[FootL].Position, restModel[FootL].Position) < 1e-4f &&
              Degrees(model[FootL].Rotation, foot) < .01f, "a foot past its range swings the knee and keeps its spot");

        var bare = Bare();
        var bareRest = Rest(bare);
        var (_, bareLocal, _) = Solve(bare, bareRest, HandL, HandTarget(bare, bareRest, new(120, 0, 0)));
        check(JointLimits.Excess(JointLimits.For(bare, HandL)!.Value, JointLimits.Angles(bareRest[HandL].Rotation, bareLocal[HandL].Rotation), Vector3.Zero) < 1e-3f && Finite(bareLocal),
            "a skeleton without the upper arm or the helper still turns the hand, clamped");

        // Timing on a skeleton the size of a game body's (hair, face and physics bones hanging from the head), a target no swing reaches.
        var big = body with { Bones = body.Bones.AddRange(Enumerable.Range(0, 220).Select(i => new SkeletonBone($"n_pad_{i}", (short)(i == 0 ? Head : body.Bones.Length + i - 1), 0,
            T(new Vector3(.01f, 0, 0))))) };
        var bigBent = Elbow(Rest(big), 77.4f);
        var flex = HandTarget(big, bigBent, new(0, 0, 150));
        // The fastest of five batches, so other work on the machine doesn't count against the solve.
        var perSolveMs = double.MaxValue;
        for (var batch = 0; batch < 5; batch++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 40; i++)
                Solve(big, bigBent, HandL, flex);
            perSolveMs = Math.Min(perSolveMs, clock.Elapsed.TotalMilliseconds / 40);
        }
        // GitHub's shared runners measure 2-3 times slower than a desktop (5.5-8.1 ms there, 2.5 ms here), so CI gets a wider budget.
        var budgetMs = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? 15 : 5;
        check(perSolveMs < budgetMs, $"a limb solve on {big.Bones.Length} bones takes {perSolveMs:0.00} ms");
    }

    /// <summary>
    /// The swing follows the last frame: the hand turned to 170° and back about the forearm's axis, forward, up and outward, both ways,
    /// from the elbow bent 90°, each frame solved from the start with one state per sweep.
    /// </summary>
    private static void Sweeps(Action<bool, string> check)
    {
        var body = Body();
        var bent = Elbow(Rest(), 77.4f);
        var bentModel = MotionEvaluator.ModelSpace(body, bent);
        var (start, elbow) = (bentModel[HandL].Rotation, bentModel[ForearmL].Position);
        var forearm = Vector3.Transform(Vector3.Normalize(body.Bones[HandL].Reference.Position), bentModel[ForearmL].Rotation);
        // Character space: +X is the character's left (outward for the left arm), +Y up, +Z forward.
        var axes = new[] { ("the forearm's axis", forearm), ("forward", Vector3.UnitZ), ("up", Vector3.UnitY), ("outward", Vector3.UnitX) };

        // One sweep at pace degrees a frame: each frame's angle, target, model space and the swing the state kept.
        List<(float Angle, Quaternion Target, MotionTransform[] Model, float? Bend)> Sweep(Vector3 axis, float pace)
        {
            var state = new TurnIkState();
            var frames = new List<(float Angle, Quaternion Target, MotionTransform[] Model, float? Bend)>();
            var top = (int)MathF.Round(170 / pace);
            for (var i = 0; i <= 2 * top; i++)
            {
                var angle = pace * (i <= top ? i : 2 * top - i);
                var target = Quaternion.Normalize(Q(axis, angle) * start);
                var (_, _, model) = Solve(body, bent, HandL, target, state);
                frames.Add((angle, target, model, state.Bend));
            }
            return frames;
        }

        // How far the swing moved past what the frame allows (4° per degree turned since the last, at least 2°).
        float Overshoot(List<(float Angle, Quaternion Target, MotionTransform[] Model, float? Bend)> frames, int i)
        {
            var (before, beforeBend) = i == 0 ? (start, 0f) : (frames[i - 1].Target, frames[i - 1].Bend ?? 0);
            var window = Math.Max(TurnSolver.MinWindow, TurnSolver.SwingPerDegree * Degrees(before, frames[i].Target));
            return Math.Abs((frames[i].Bend ?? 0) - beforeBend) - window;
        }

        var (step, stepAt, end, endAt, swing, unswung) = (0f, "", 0f, "", 0f, true);
        var (shortfall, shortAt, over, overAt, swungBy70) = (float.NegativeInfinity, "", float.NegativeInfinity, "", 0);
        foreach (var (name, along) in axes)
            foreach (var way in new[] { 1, -1 })
            {
                var axis = way * along;
                var label = $"{name}{(way < 0 ? ", the other way" : "")}";
                var frames = Sweep(axis, .5f);
                // The answer of a state new each frame whose window takes in every swing (the last target half a turn away).
                var best = new Dictionary<float, float>();
                for (var i = 0; i < frames.Count; i++)
                {
                    var (angle, target, model, bend) = frames[i];
                    var moved = Vector3.Distance(model[ForearmL].Position, i == 0 ? elbow : frames[i - 1].Model[ForearmL].Position);
                    if (moved > step)
                        (step, stepAt) = (moved, $"{label} at {angle:0.0}°");
                    swing = Math.Max(swing, Math.Abs(bend ?? 0));
                    if (Overshoot(frames, i) is var o && o > over)
                        (over, overAt) = (o, $"{label} at {angle:0.0}°");
                    if (angle > 70)
                        continue;
                    if (!best.TryGetValue(angle, out var reached))
                    {
                        var anyState = new TurnIkState { Last = Quaternion.Normalize(Q(axis, 180) * target) };
                        var (_, _, any) = Solve(body, bent, HandL, target, anyState);
                        best[angle] = reached = Degrees(any[HandL].Rotation, target);
                        swungBy70 += anyState.Bend != 0 ? 1 : 0;
                    }
                    swungBy70 += bend is not (null or 0) ? 1 : 0;
                    if (Degrees(model[HandL].Rotation, target) - reached is var s && s > shortfall)
                        (shortfall, shortAt) = (s, $"{label} at {angle:0.0}°");
                }
                var off = Vector3.Distance(frames[^1].Model[ForearmL].Position, elbow);
                if (off >= end)
                    (end, endAt) = (off, label);
                unswung &= frames[^1].Bend == 0;
                // A fast sweep, 5° a frame, for the window's growth with the turn.
                var fast = Sweep(axis, 5);
                for (var i = 0; i < fast.Count; i++)
                    if (Overshoot(fast, i) is var o && o > over)
                        (over, overAt) = (o, $"{label}, 5° a frame, at {fast[i].Angle:0.0}°");
            }
        check(step <= .01f && swing > 1,
            $"slow Turn with IK sweeps never move the elbow more than 1 cm in half a degree (largest {step * 1000:0.0} mm, {stepAt}; widest swing {swing:0.0}°)");
        check(end < 1e-4f && unswung, $"a sweep turned back ends with the elbow where it began, unswung (furthest {end * 1000:0.000} mm, {endAt})");
        check(shortfall <= .5f, $"up to 70° the hand gets as near the target as any swing allows, within 0.5° (largest {shortfall:0.00}° further, {shortAt}; {swungBy70} swung frames)");
        check(over <= 1e-3f,$"the swing moves at most 4° per degree turned since the last frame, at least 2° ({over:0.0000}° past the window, {overAt})");
    }

    /// <summary>One Turn with IK solve of <paramref name="bone"/> to <paramref name="target"/> (model rotation) from <paramref name="start"/>.</summary>
    private static (int[] Changed, MotionTransform[] Local, MotionTransform[] Model) Solve(SkeletonDescription skeleton, MotionTransform[] start, int bone,
        Quaternion target, TurnIkState? state = null)
    {
        var startModel = MotionEvaluator.ModelSpace(skeleton, start);
        var (local, model) = (start.ToArray(), startModel.ToArray());
        var changed = TurnSolver.Solve(skeleton, local, model, bone, target, start, state ?? new TurnIkState());
        return (changed, local, model);
    }

    /// <summary>The left hand's model rotation with <paramref name="angles"/> (twist, swing Y, swing Z) from its rest turn under the forearm as <paramref name="start"/> has it.</summary>
    private static Quaternion HandTarget(SkeletonDescription skeleton, MotionTransform[] start, Vector3 angles) =>
        Quaternion.Normalize(MotionEvaluator.ModelSpace(skeleton, start)[ForearmL].Rotation * JointLimits.FromAngles(skeleton.Bones[HandL].Reference.Rotation, angles));

    /// <summary><paramref name="pose"/> with the left elbow bent <paramref name="degrees"/> more than at rest.</summary>
    private static MotionTransform[] Elbow(MotionTransform[] pose, float degrees)
    {
        var bent = pose.ToArray();
        bent[ForearmL] = bent[ForearmL] with { Rotation = Quaternion.Normalize(bent[ForearmL].Rotation * Q(-Vector3.UnitZ, degrees)) };
        return bent;
    }

    /// <summary>Whether each of <paramref name="bones"/> lies inside its range in <paramref name="local"/>, the range taking in where <paramref name="start"/> has it.</summary>
    private static bool InRange(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] start, int[] bones) => bones.All(b =>
        JointLimits.For(skeleton, b) is not { } limit || JointLimits.Excess(limit, JointLimits.Angles(skeleton.Bones[b].Reference.Rotation, local[b].Rotation),
            JointLimits.Angles(skeleton.Bones[b].Reference.Rotation, start[b].Rotation)) < 1e-3f);

    private static float MaxDegrees(MotionTransform[] a, MotionTransform[] b) => a.Zip(b).Max(pair => Degrees(pair.First.Rotation, pair.Second.Rotation));

    private static float MaxDistance(MotionTransform[] a, MotionTransform[] b) => a.Zip(b).Max(pair => Vector3.Distance(pair.First.Position, pair.Second.Position));

    private static bool Finite(MotionTransform[] pose) => pose.All(t =>
        float.IsFinite(t.Position.X) && float.IsFinite(t.Position.Y) && float.IsFinite(t.Position.Z) &&
        float.IsFinite(t.Rotation.X) && float.IsFinite(t.Rotation.Y) && float.IsFinite(t.Rotation.Z) && float.IsFinite(t.Rotation.W));

    /// <summary>A plain Turn of a hand keys the wrist helper with half the hand's roll about the forearm, none of its bend.</summary>
    private static void Wrist(Action<bool, string> check)
    {
        var body = Body();
        var before = Rest();
        var model = MotionEvaluator.ModelSpace(body, before);
        // The forearm's axis and one across it, in character space.
        var roll = Vector3.Transform(Vector3.Normalize(body.Bones[HandL].Reference.Position), model[ForearmL].Rotation);
        var across = Vector3.Transform(Vector3.UnitZ, model[ForearmL].Rotation);
        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            foreach (var amount in new[] { 1f, .5f })
            {
                var layer = BoneLayer(kind, amount);
                var weight = MotionEvaluator.Weight(layer, 0);
                var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "half" : "full")} weight";
                var rolled = Landed(body, before, PlainTurn(Doc(layer), body, before, "j_te_l", Q(across, 40) * Q(roll, 60), weight));
                check(Math.Abs(Twist(rolled, HelperL) - 30) < .05f && Math.Abs(Twist(rolled, HandL) - 60) < .05f, $"{name}: the wrist helper rolls half the hand's 60°");
                check(Bend(rolled, HelperL) < .01f && Bend(rolled, HandL) > 39, $"{name}: a 40° wrist bend leaves the helper unbent");
                var stepped = Doc(layer);
                for (var step = 0; step < 30; step++)
                    stepped = PlainTurn(stepped, body, before, "j_te_l", Q(roll, 2), weight);
                check(Math.Abs(Twist(Landed(body, before, stepped), HelperL) - 30) < .05f, $"{name}: 30 turns of 2° roll the helper 30°");
                // Bend 90°, roll 90°, bend back: at full weight the hand ends turned about an axis across the forearm, with no roll (at half
                // the layer keys the turns doubled, which roll it 90° in all), and the helper holds half of whatever roll the hand has.
                var swirled = Doc(layer);
                foreach (var by in new[] { Q(across, 90), Q(roll, 90), Q(across, -90) })
                    swirled = PlainTurn(swirled, body, before, "j_te_l", by, weight);
                var swirledLocal = Landed(body, before, swirled);
                check(Math.Abs(Twist(swirledLocal, HelperL) - Twist(swirledLocal, HandL) / 2) < .05f,
                    $"{name}: the helper follows the hand's roll since the turn began, not each frame's ({Twist(swirledLocal, HelperL):0.0}° for {Twist(swirledLocal, HandL):0.0}°)");
            }
        var still = Doc(BoneLayer(MotionLayerKind.Offset, 1));
        var turnedDoc = PoseEdits.Turn(still, "m1", 0, [new PoseTarget("j_te_l", MotionTransform.Identity, false)], Q(roll, 60), Space(body, before, before, true));
        check(ReferenceEquals(PoseEdits.WristFollow(turnedDoc, "m1", 0, body, before, before, before, ["j_te_l", "n_hte_l"], 1), turnedDoc), "a selected helper turns as selected, not twice");
        check(ReferenceEquals(PoseEdits.WristFollow(turnedDoc, "m1", 0, Bare(), before, before, before, ["j_te_l"], 1), turnedDoc), "a skeleton without the helper keys nothing more");
        check(ReferenceEquals(PoseEdits.WristFollow(turnedDoc, "m1", 0, body, before, before, before, ["j_ude_b_l"], 1), turnedDoc), "turning the forearm alone doesn't key the helper");
        check(ReferenceEquals(PoseEdits.WristFollow(turnedDoc, "m1", 0, body, before, before, before, ["j_te_l"], .01f), turnedDoc), "a layer that barely applies keys no helper");
        check(!ReferenceEquals(PoseEdits.WristFollow(turnedDoc, "m1", 0, body, before, before, before, ["j_te_l"], 1), turnedDoc), "the hand alone keys its helper");
        Start(check);
    }

    /// <summary>A gizmo or ball turn's start: a drag adds its frames up from where it began; a wheel notch, another frame, layer or skeleton starts over.</summary>
    private static void Start(Action<bool, string> check)
    {
        var a = Rest();
        var b = Rest();
        b[HandL] = b[HandL] with { Rotation = Quaternion.Normalize(b[HandL].Rotation * Q(Vector3.UnitX, 20)) };
        var (ten, five) = (Q(Vector3.UnitY, 10), Q(Vector3.UnitY, 5));
        var start = new TurnStart();
        start.Step("m1", 10, a, ten);
        var notch = start.Step("m1", 10, b, five);
        check(ReferenceEquals(notch, start.From) && MaxDegrees(notch, b) < .001f && Degrees(start.Turn, five) < .01f, "a wheel notch outside a drag turns from the pose it's on, by itself only");
        start.Begin();
        var first = start.Step("m1", 10, a, ten);
        var held = start.Step("m1", 10, b, five);
        check(ReferenceEquals(first, held) && MaxDegrees(held, a) < .001f && Degrees(start.Turn, Q(Vector3.UnitY, 15)) < .01f, "a drag's frames add up from where it began");
        var ik = start.Ik;
        start.Step("m1", 40, b, five);
        check(MaxDegrees(start.From!, b) < .001f && Degrees(start.Turn, five) < .01f && !ReferenceEquals(start.Ik, ik), "a drag at another frame starts over");
        start.Step("m2", 40, a, five);
        check(MaxDegrees(start.From!, a) < .001f && Degrees(start.Turn, five) < .01f, "a drag on another layer starts over");
        start.Step("m2", 40, a[..^1], five);
        check(start.From!.Length == a.Length - 1, "a drag on another skeleton starts over");
        start.End();
        check(start.From == null && Degrees(start.Turn, Quaternion.Identity) < .01f, "letting go forgets the turn");
    }

    /// <summary>A plain gizmo Turn of <paramref name="bone"/> by <paramref name="turn"/> (character space), then the wrist helper, as the overlay keys it.</summary>
    private static TimelineDocument PlainTurn(TimelineDocument doc, SkeletonDescription body, MotionTransform[] before, string bone, Quaternion turn, float weight)
    {
        var layer = MotionEdits.Find(doc, "m1")!;
        var through = MotionEvaluator.ApplyAt(body, before, [layer], 0);
        var at = MotionEvaluator.Index(body)[bone];
        var offset = layer.Kind == MotionLayerKind.Offset;
        var target = new PoseTarget(bone, PoseEdits.Value(layer, bone, 0, through[at])!.Value, false);
        doc = PoseEdits.Turn(doc, "m1", 0, [target], PoseEdits.Follow(turn, Vector3.Zero, weight)!.Value.Turn, Space(body, before, through, offset));
        // The layer starts empty, so the turn began on the clip's own pose.
        return PoseEdits.WristFollow(doc, "m1", 0, body, before, through, before, [bone], weight);
    }

    /// <summary>The space a bone's value turns in, as the Bones window's frames give it.</summary>
    private static Func<string, Quaternion> Space(SkeletonDescription body, MotionTransform[] before, MotionTransform[] through, bool offset)
    {
        var index = MotionEvaluator.Index(body);
        var model = MotionEvaluator.ModelSpace(body, through);
        return name =>
        {
            var at = index[name];
            var parent = body.Bones[at].Parent;
            var above = parent >= 0 ? model[parent].Rotation : Quaternion.Identity;
            return Quaternion.Normalize(offset ? above * before[at].Rotation : above);
        };
    }

    private static TimelineDocument Doc(MotionLayer layer) => new TimelineDocument(100, 100, null, [], 1) with { Motion = [layer] };

    private static MotionTransform[] Landed(SkeletonDescription body, MotionTransform[] before, TimelineDocument doc) =>
        MotionEvaluator.ApplyAt(body, before, [MotionEdits.Find(doc, "m1")!], 0);

    private static MotionLayer BoneLayer(MotionLayerKind kind, float amount) =>
        new("m1", kind, "Layer 1", 0, 30, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear, [], default);

    /// <summary>A bone's twist about its own X from its rest turn, in degrees.</summary>
    private static float Twist(MotionTransform[] local, int bone) => JointLimits.Angles(Body().Bones[bone].Reference.Rotation, local[bone].Rotation).X;

    /// <summary>How far a bone swings from its rest turn, in degrees.</summary>
    private static float Bend(MotionTransform[] local, int bone)
    {
        var angles = JointLimits.Angles(Body().Bones[bone].Reference.Rotation, local[bone].Rotation);
        return new Vector2(angles.Y, angles.Z).Length();
    }

    private static void Limits(Action<bool, string> check)
    {
        var body = Body();
        var rest = Q(Vector3.Normalize(new Vector3(1, 2, -1)), 35);
        check(Vector3.Distance(Vector3.Transform(Vector3.UnitX, LegFrame), -Vector3.UnitY) < 1e-5f && Vector3.Distance(Vector3.Transform(Vector3.UnitY, LegFrame), -Vector3.UnitZ) < 1e-5f,
            "the fixture's legs point their X down and their Y back");
        check(JointLimits.For(body, HandL) == new JointLimit(new(-95, 95), new(-90, 90), new(-85, 80)) && JointLimits.For(body, HandR) == JointLimits.For(body, HandL),
            "both hands share the hand's limits");
        check(Math.Abs(JointLimits.For(body, ForearmL)!.Value.SwingZ.Hi - 12.6f) < .05f && JointLimits.For(body, ForearmL)!.Value.SwingZ.Lo == -155,
            "the elbow straightens only to straight and bends to 155");
        check(JointLimits.For(Bare(), ForearmL)!.Value.SwingZ.Hi == 0, "without the upper arm the elbow straightens to its rest");
        check(JointLimits.For(body, KneeL) == new JointLimit(new(-5, 5), new(-5, 5), new(-5, 90)), "the knee bone is a hinge");
        check(JointLimits.For(body, IndexBL) == JointLimits.For(body, IndexBR) && JointLimits.For(body, IndexBL)!.Value.SwingZ == new JointRange(-145, 40),
            "a finger's middle joint bends 145");
        check(new[] { Root, Hara, Kosi, HelperL, HelperR }.All(b => JointLimits.For(body, b) == null), "root, body, hips and the wrist helpers turn freely");
        check(Near(JointLimits.Angles(rest, rest * Q(Vector3.UnitX, 40)), new(40, 0, 0)) && Near(JointLimits.Angles(rest, rest * Q(-Vector3.UnitZ, 30)), new(0, 0, -30)),
            "angles read twist about X and swing about Y and Z");
        check(Degrees(JointLimits.FromAngles(rest, new(25, -10, 35)), rest) > 0 && Near(JointLimits.Angles(rest, JointLimits.FromAngles(rest, new(25, -10, 35))), new(25, -10, 35)),
            "FromAngles undoes Angles");
        check(Near(JointLimits.Angles(rest, rest * new Quaternion(0, 0, 0, -1) * Q(Vector3.UnitX, 10)), new(10, 0, 0)), "a negative-w quaternion reads the short way round");
        var hand = JointLimits.For(body, HandL)!.Value;
        check(Near(JointLimits.Clamp(hand, new(120, 0, 0), Vector3.Zero), new(95, 0, 0)), "a twist past the range stops at its end");
        check(Near(JointLimits.Clamp(hand, new(110, 0, 0), new(105, 0, 0)), new(105, 0, 0)) && Near(JointLimits.Clamp(hand, new(100, 0, 0), new(105, 0, 0)), new(100, 0, 0)),
            "a joint the clip has past its range stays there and can only turn back in");
        check(JointLimits.Excess(hand, new(100, 0, -90), Vector3.Zero) == 10 && JointLimits.Excess(hand, new(10, 5, 5), Vector3.Zero) == 0, "excess sums the degrees outside");
    }

    // A body shaped like the game's: every bone's X points along its length. The back stands straight up, the arms reach out
    // sideways (the elbow bent 12.6° at rest about its -Z), the legs hang down (the knee's +Z bends the shin back, the foot points forward).
    internal const int Root = 0, Hara = 1, Kosi = 2, SpineA = 3, SpineB = 4, Chest = 5, Neck = 6, Head = 7,
        ClavicleL = 8, UpperArmL = 9, ForearmL = 10, HandL = 11, HelperL = 12, IndexAL = 13, IndexBL = 14,
        ClavicleR = 15, UpperArmR = 16, ForearmR = 17, HandR = 18, HelperR = 19, IndexAR = 20, IndexBR = 21,
        ThighL = 22, KneeL = 23, CalfL = 24, FootL = 25, ToesL = 26, ThighR = 27, KneeR = 28, CalfR = 29, FootR = 30, ToesR = 31;

    // X down, Y back, Z to the character's left.
    private static readonly Quaternion LegFrame = Quaternion.CreateFromRotationMatrix(new Matrix4x4(0, -1, 0, 0, 0, 0, -1, 0, 1, 0, 0, 0, 0, 0, 0, 1));
    private static readonly Quaternion Up = Q(Vector3.UnitZ, 90);

    internal static SkeletonDescription Body()
    {
        var bones = new List<SkeletonBone>
        {
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
            new("j_kosi", Hara, 0, T(Vector3.Zero)),
            new("j_sebo_a", Hara, 0, T(new Vector3(0, .1f, 0), Up)),
            new("j_sebo_b", SpineA, 0, T(new Vector3(.15f, 0, 0))),
            new("j_sebo_c", SpineB, 0, T(new Vector3(.15f, 0, 0))),
            new("j_kubi", Chest, 0, T(new Vector3(.15f, 0, 0))),
            new("j_kao", Neck, 0, T(new Vector3(.1f, 0, 0))),
        };
        // The chest's X is up and its Y points right: the left clavicle starts up and to the left.
        Arm(bones, "l", new Vector3(.1f, -.05f, 0), Quaternion.Inverse(Up));
        Arm(bones, "r", new Vector3(.1f, .05f, 0), Quaternion.Inverse(Up) * Q(Vector3.UnitY, 180));
        Leg(bones, "l", new Vector3(.1f, -.1f, 0));
        Leg(bones, "r", new Vector3(-.1f, -.1f, 0));
        return new("body", "turn-ik-body", [.. bones], [], [], []);
    }

    private static void Arm(List<SkeletonBone> bones, string side, Vector3 at, Quaternion turn)
    {
        var clavicle = (short)bones.Count;
        bones.Add(new($"j_sako_{side}", Chest, 0, T(at, turn)));
        bones.Add(new($"j_ude_a_{side}", clavicle, 0, T(new Vector3(.1f, 0, 0))));
        bones.Add(new($"j_ude_b_{side}", (short)(clavicle + 1), 0, T(new Vector3(.249f, 0, 0), Q(-Vector3.UnitZ, 12.6f))));
        bones.Add(new($"j_te_{side}", (short)(clavicle + 2), 0, T(new Vector3(.211f, 0, 0))));
        bones.Add(new($"n_hte_{side}", (short)(clavicle + 2), 0, T(new Vector3(.211f, 0, 0))));
        bones.Add(new($"j_hito_a_{side}", (short)(clavicle + 3), 0, T(new Vector3(.08f, 0, 0))));
        bones.Add(new($"j_hito_b_{side}", (short)(clavicle + 5), 0, T(new Vector3(.03f, 0, 0))));
    }

    private static void Leg(List<SkeletonBone> bones, string side, Vector3 at)
    {
        var thigh = (short)bones.Count;
        bones.Add(new($"j_asi_a_{side}", Kosi, 0, T(at, LegFrame)));
        bones.Add(new($"j_asi_b_{side}", thigh, 0, T(new Vector3(.356f, 0, 0))));
        bones.Add(new($"j_asi_c_{side}", (short)(thigh + 1), 0, T(new Vector3(.062f, 0, 0))));
        bones.Add(new($"j_asi_d_{side}", (short)(thigh + 2), 0, T(new Vector3(.394f, 0, 0), Q(Vector3.UnitZ, -59.6f))));
        bones.Add(new($"j_asi_e_{side}", (short)(thigh + 3), 0, T(new Vector3(.12f, 0, 0))));
    }

    /// <summary>The body without the wrist helpers and with the upper arms under another name: no limb to bend for a hand.</summary>
    internal static SkeletonDescription Bare()
    {
        var body = Body();
        var bones = body.Bones;
        foreach (var (bone, name) in new[] { (HelperL, "n_hx_l"), (HelperR, "n_hx_r"), (UpperArmL, "j_ude_x_l"), (UpperArmR, "j_ude_x_r") })
            bones = bones.SetItem(bone, bones[bone] with { Name = name });
        return body with { Bones = bones };
    }

    internal static MotionTransform[] Rest(SkeletonDescription? skeleton = null) => [.. (skeleton ?? Body()).Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static bool Near(Vector3 a, Vector3 b) => Math.Abs(a.X - b.X) < .01f && Math.Abs(a.Y - b.Y) < .01f && Math.Abs(a.Z - b.Z) < .01f;

    internal static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * MathF.PI / 180);

    internal static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);
}
