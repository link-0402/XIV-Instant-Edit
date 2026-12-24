using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>A limb's rest (its hinge, side and frame bone) and the natural direction its elbow or knee points.</summary>
internal static class LimbSwingFixture
{
    public static void Run(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var arm = PinLayers.Chain(body, new MotionPin("j_te_l"));
        var leg = PinLayers.Chain(body, new MotionPin(PinChains.FootL));
        var armRest = PinSolver.Rest(body, arm);
        var legRest = PinSolver.Rest(body, leg);
        check(armRest.Kind == LimbKind.Arm && !armRest.Right && body.Bones[armRest.Frame].Name == "j_sebo_c" && MathF.Abs(armRest.Normal.Length() - 1) < 1e-5f,
            "an arm's rest: its hinge, its side, the chest as its frame");
        check(legRest.Kind == LimbKind.Leg && body.Bones[legRest.Frame].Name == "j_kosi" && PinSolver.Rest(body, PinLayers.Chain(body, new MotionPin(PinChains.FootR))).Right,
            "a leg's rest: the hips as its frame, the right one marked right");
        // A skeleton without the chest: the frame is the upper arm's parent.
        var noChest = body with { Bones = body.Bones.SetItem(15, body.Bones[15] with { Name = "x_chest" }) };
        check(noChest.Bones[PinSolver.Rest(noChest, PinLayers.Chain(noChest, new MotionPin("j_te_l"))).Frame].Name == "j_sako_l", "without the chest bone the frame is the bone above the limb");
        check(PinSolver.Rest(body, PinLayers.Chain(body, new MotionPin("n_sippo_d"))) == LimbRest.None, "a chain that is no limb has no rest");

        var I = Quaternion.Identity;
        // Home: an arm aimed out and forward has its elbow down, turned 50 deg outward; a leg aimed down has its knee forward.
        var home = Vector3.Normalize(new Vector3(1, 0, 1));
        var elbow = LimbSwing.Natural(home, I, LimbKind.Arm, false);
        var expected = Vector3.Transform(-Vector3.UnitY, Quaternion.CreateFromAxisAngle(home, 50 * MathF.PI / 180));
        check(Vector3.Distance(elbow, expected) < 1e-5f, "an arm at its home direction: elbow down, 50 degrees outward");
        check(Vector3.Distance(LimbSwing.Natural(-Vector3.UnitY, I, LimbKind.Leg, false), Vector3.UnitZ) < 1e-5f, "a leg straight down: knee forward");
        foreach (var n in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.Normalize(new(.3f, -.8f, .5f)), Vector3.Normalize(new(-.4f, .2f, .9f)) })
        {
            foreach (var kind in new[] { LimbKind.Arm, LimbKind.Leg })
            {
                var left = LimbSwing.Natural(n, I, kind, false);
                var right = LimbSwing.Natural(n with { X = -n.X }, I, kind, true);
                check(MathF.Abs(left.Length() - 1) < 1e-5f && MathF.Abs(Vector3.Dot(left, n)) < 1e-5f, $"the natural direction is a unit vector square to the aim ({kind})");
                check(Vector3.Distance(left, right with { X = -right.X }) < 1e-5f, $"a right limb's natural direction mirrors the left's ({kind})");
            }
        }
        // The frame carries it: turned a quarter about Y, the answer turns with it.
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        check(Vector3.Distance(LimbSwing.Natural(Vector3.Transform(home, quarter), quarter, LimbKind.Arm, false), Vector3.Transform(elbow, quarter)) < 1e-5f,
            "the natural direction turns with the frame");
        // Opposite home (the one bad direction) still gives a finite unit vector.
        var bad = LimbSwing.Natural(-home, I, LimbKind.Arm, false);
        check(float.IsFinite(bad.X) && MathF.Abs(bad.Length() - 1) < 1e-4f, "an aim opposite home still gives a direction");

        Solving(check);
        Dragging(check);
        Pinning(check);
        Cut(check);
        Straight(check);
    }

    /// <summary>
    /// An arm aimed past its reach comes out straight with the same twist at every distance: its elbow's hinge still lies along
    /// the natural bend, whether the solve leaves a hair of bend or none, so a hand pinned out of reach never rolls the arm back and forth.
    /// </summary>
    private static void Straight(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var arm = PinLayers.Chain(body, new MotionPin("j_te_l"));
        var armRest = PinSolver.Rest(body, arm);
        // About straight, so the soft zone is a hair wide, and its hinge rolled off the rest's.
        foreach (var turn in new[] { 0f, 60, 120 })
        {
            var pose = Hinged(body, Bent(body, Rest(body), arm, 2), arm, turn);
            var model = Model(body, pose);
            var shoulder = model[arm.Root].Position;
            var reach = Vector3.Distance(model[arm.Mid].Position, shoulder) + Vector3.Distance(model[arm.End].Position, model[arm.Mid].Position);
            // Out to the side and forward, well away from the hand's own spot so the motion's own swing has faded out.
            var line = Vector3.Normalize(new Vector3(.6f, -.2f, .8f));
            var solved = Enumerable.Range(0, 200).Select(i => Solve(body, pose, arm, armRest, shoulder + line * reach * (1.0005f + i * .0025f)).Local).ToArray();
            var worst = solved.Skip(1).Max(s => arm.Bones.Max(b => Turned(solved[0][b].Rotation, s[b].Rotation)));
            // Rounding at full reach leaves a fraction of a degree; the roll this guards against was some 35.
            check(worst < 1, $"an arm with its hinge turned {turn} aimed past its reach keeps one twist at every distance (apart up to {worst:0.000} deg)");
        }
    }

    /// <summary>
    /// The rule on one pose: a limb aimed at its own spot stays, the answer depends on the aim alone, mirrors, turns with the body,
    /// keeps the elbow out and the knee forward without jumping, bends a backward joint forward, and far from the own spot only the aim counts.
    /// </summary>
    private static void Solving(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var arm = PinLayers.Chain(body, new MotionPin("j_te_l"));
        var leg = PinLayers.Chain(body, new MotionPin(PinChains.FootL));
        var armRest = PinSolver.Rest(body, arm);
        var legRest = PinSolver.Rest(body, leg);
        var rest = Rest(body);
        var restModel = Model(body, rest);
        var posed = Posed(body, arm, leg);
        var posedModel = Model(body, posed);
        check(MathF.Abs(SignedBend(posedModel, arm, armRest.Normal) - 70) < .01f && MathF.Abs(SignedBend(posedModel, leg, legRest.Normal) - 45) < .01f &&
              MathF.Abs(SignedBend(Model(body, Bent(body, rest, leg, -5)), leg, legRest.Normal) + 5) < .01f &&
              posedModel[arm.Mid].Position.Z > .05f && posedModel[arm.Mid].Position.Y < restModel[arm.Mid].Position.Y - .05f && posedModel[leg.Mid].Position.Z > .1f,
            "the fixture's poses: the elbow forward, down and bent 70, the knee lifted forward and bent 45, a backward bend read as minus");

        // The arm the checks start from bends its hand forward, so its elbow sits well clear of the cut at -140 (and 220) degrees off
        // natural, where a hair's turn sends it home the other way round.
        float Offset(MotionTransform[] model)
        {
            var root = model[arm.Root].Position;
            var line = Vector3.Normalize(model[arm.End].Position - root);
            var upper = model[arm.Mid].Position - root;
            var own = upper - Vector3.Dot(upper, line) * line;
            var natural = LimbSwing.Natural(line, armRest.FrameTurn(model), LimbKind.Arm, false);
            return MathF.Atan2(Vector3.Dot(Vector3.Cross(natural, own), line), Vector3.Dot(natural, own)) * 180 / MathF.PI;
        }
        var (restOffset, posedOffset) = (Offset(restModel), Offset(posedModel));
        check(new[] { restOffset, posedOffset }.All(o => o > -140 + 30 && o < 220 - 30),
            $"the fixture's arm sits clear of the cut (off natural by {restOffset:0.0} at rest, {posedOffset:0.0} posed)");

        var shoulder = restModel[arm.Root].Position;
        var otherShoulder = restModel[index["j_ude_a_r"]].Position;
        var hip = restModel[leg.Root].Position;
        // Aims out to the side, across the body (in front of the other shoulder, over the other foot), and in front (the belly, a knee raise).
        var limbs = new (PinChain Chain, LimbRest LimbRest, string Name, PinChain Twin, Vector3[] Aims)[]
        {
            (arm, armRest, "arm", PinLayers.Chain(body, new MotionPin("j_te_r")),
                [shoulder + new Vector3(.4f, .05f, .1f), otherShoulder + new Vector3(0, 0, .15f), new Vector3(.05f, 1.15f, .15f)]),
            (leg, legRest, "leg", PinLayers.Chain(body, new MotionPin(PinChains.FootR)),
                [hip + new Vector3(.45f, -.45f, 0), restModel[index[PinChains.FootR]].Position + new Vector3(0, .15f, .1f), hip + new Vector3(0, -.3f, .35f)]),
        };

        foreach (var (limb, limbRest, name, twin, aims) in limbs)
        {
            // 1. Own spot: whatever the pose, a limb aimed where its end is stays, also bent about straight or with its hinge turned off the rest's.
            var poses = new List<(string Shape, MotionTransform[] Pose)> { ("at rest", rest), ("posed", posed) };
            foreach (var degrees in new[] { .7f, 2, 3.7f })
                poses.Add(($"bent {degrees}", Bent(body, rest, limb, degrees)));
            foreach (var turn in new[] { 60f, 120 })
                foreach (var degrees in new[] { 2f, 10, 40 })
                    poses.Add(($"bent {degrees} with its hinge turned {turn}", Hinged(body, Bent(body, rest, limb, degrees), limb, turn)));
            foreach (var (shape, pose) in poses)
            {
                var (solved, _) = Solve(body, pose, limb, limbRest, Model(body, pose)[limb.End].Position);
                var worst = limb.Bones.Max(b => Turned(pose[b].Rotation, solved[b].Rotation));
                check(worst < .001, $"the {name} {shape} aimed at its own spot stays (turned up to {worst:0.000000} deg)");
            }

            // 2. Path free: a drag in 1 mm steps, each solved from the pose it began on, ends as one solve does, and back at the start as it began.
            var start = posedModel[limb.End].Position;
            var last = posedModel;
            foreach (var aim in Walk(start, aims[0], aims[1], aims[2]))
                last = Solve(body, posed, limb, limbRest, aim).Model;
            var once = Solve(body, posed, limb, limbRest, aims[2]).Model;
            check(Vector3.Distance(last[limb.Mid].Position, once[limb.Mid].Position) < 1e-5f, $"the {name} dragged out, across and in front ends as one solve to there");
            foreach (var aim in Walk(aims[2], start))
                last = Solve(body, posed, limb, limbRest, aim).Model;
            check(Vector3.Distance(last[limb.Mid].Position, posedModel[limb.Mid].Position) < 1e-5f, $"the {name} dragged round and back to its own spot ends as it began");

            // 3. Mirror: the right limb of the mirrored pose, aimed at the mirrored aim, solves as the mirror of the left.
            var twinRest = PinSolver.Rest(body, twin);
            foreach (var (shape, pose) in new[] { ("at rest", rest), ("posed", posed) })
            {
                var mirrored = Mirrored(body, pose);
                var worst = 0f;
                foreach (var aim in aims)
                {
                    var left = Solve(body, pose, limb, limbRest, aim).Model[limb.Mid].Position;
                    var right = Solve(body, mirrored, twin, twinRest, Mirror(aim)).Model[twin.Mid].Position;
                    worst = Math.Max(worst, Vector3.Distance(Mirror(left), right));
                }
                check(worst < 1e-5f, $"the right {name} {shape} solves as the mirror of the left (off by up to {worst * 1000:0.0000} mm)");
            }
        }

        // 4. Opposite shoulder: the hand in front of the other shoulder keeps the elbow out on its own side of the chest and forward.
        var across = otherShoulder + new Vector3(0, 0, .13f);
        foreach (var (shape, pose) in new[] { ("rest", rest), ("posed", posed) })
        {
            var model = Solve(body, pose, arm, armRest, across).Model;
            var elbow = model[arm.Mid].Position;
            check(elbow.X > model[index["j_sebo_c"]].Position.X && elbow.Z > shoulder.Z && elbow.Z > otherShoulder.Z,
                $"a hand from {shape} aimed in front of the other shoulder keeps the elbow on its own side and forward (x {elbow.X:0.000}, z {elbow.Z:0.000})");
        }

        // 5. Sideways raise: the foot moved out to the left toward hip height, 1 cm at a time, swings the knee round without a jump.
        foreach (var (shape, pose) in new[] { ("rest", rest), ("posed", posed) })
        {
            var foot = Model(body, pose)[leg.End].Position;
            var line = Vector3.Normalize(hip + new Vector3(.7f, 0, 0) - foot);
            Vector3? lastKnee = null, lastOff = null;
            var (worstStep, leastDot) = (0f, 1f);
            for (var step = 0; step <= 60; step++)
            {
                var model = Solve(body, pose, leg, legRest, foot + line * (step * .01f)).Model;
                var off = Off(model, leg);
                if (lastKnee is { } knee)
                    worstStep = Math.Max(worstStep, Vector3.Distance(model[leg.Mid].Position, knee));
                if (lastOff is { } was)
                    leastDot = Math.Min(leastDot, Vector3.Dot(off, was));
                (lastKnee, lastOff) = (model[leg.Mid].Position, off);
            }
            check(worstStep < .06f && leastDot > 0,
                $"a foot from {shape} raised sideways to hip height swings the knee round smoothly (largest step {worstStep * 100:0.00} cm, least dot {leastDot:0.000})");
        }

        // 6. Overhead drag: the hand from rest to 40 cm above the shoulder in 1 mm steps.
        var lastElbow = restModel[arm.Mid].Position;
        var worstElbow = 0f;
        foreach (var aim in Walk(restModel[arm.End].Position, shoulder + new Vector3(0, .4f, 0)))
        {
            var elbow = Solve(body, rest, arm, armRest, aim).Model[arm.Mid].Position;
            worstElbow = Math.Max(worstElbow, Vector3.Distance(elbow, lastElbow));
            lastElbow = elbow;
        }
        check(worstElbow < .006f, $"a hand dragged from rest to above the shoulder moves the elbow smoothly (largest step {worstElbow * 1000:0.00} mm a mm)");

        // 7. Bend: the plain solve turned about the line from the hip to the aim, by the bend times the weight.
        var lifted = restModel[leg.End].Position + new Vector3(0, .15f, .1f);
        var plain = Solve(body, rest, leg, legRest, lifted).Model;
        var axis = Vector3.Normalize(lifted - plain[leg.Root].Position);
        foreach (var (weight, bend, turn) in new[] { (1f, 90f, 90f), (.5f, 90, 45), (1, -90, -90) })
        {
            var knee = Solve(body, rest, leg, legRest, lifted, weight, bend).Model[leg.Mid].Position;
            var want = plain[leg.Root].Position + Vector3.Transform(plain[leg.Mid].Position - plain[leg.Root].Position, Q(axis, turn));
            check(Vector3.Distance(knee, want) < 1e-4f, $"a bend of {bend} at weight {weight} turns the knee {turn} degrees about the line to the aim");
        }

        foreach (var (limb, limbRest, name, _, _) in limbs)
        {
            var joint = name == "arm" ? "elbow" : "knee";
            // 8. A joint bent backwards is bent forward by as much, the end staying where it was; pulled 3 cm in, it bends forward too.
            var backward = Bent(body, rest, limb, -5);
            var backwardModel = Model(body, backward);
            var end = backwardModel[limb.End].Position;
            var own = Solve(body, backward, limb, limbRest, end).Model;
            check(MathF.Abs(SignedBend(own, limb, limbRest.Normal) - 5) < .01f && Vector3.Dot(Hinge(own, limb), limbRest.Normal) > 0 &&
                  Vector3.Distance(own[limb.End].Position, end) < 1e-4f,
                $"the {joint} bent 5 degrees backwards, aimed at its own spot, bends 5 forward (bent {SignedBend(own, limb, limbRest.Normal):0.000})");
            var nearer = end + Vector3.Normalize(backwardModel[limb.Root].Position - end) * .03f;
            var pulled = Solve(body, backward, limb, limbRest, nearer).Model;
            check(Vector3.Dot(Hinge(pulled, limb), limbRest.Normal) > 0 && Vector3.Distance(pulled[limb.End].Position, nearer) < 1e-4f,
                $"the {joint} bent backwards, pulled 3 cm in, bends forward and reaches");

            // 9. Either side of straight, pulled a little in, the two poses put the joint in about one place.
            var (minus, plus) = (Bent(body, rest, limb, -.25f), Bent(body, rest, limb, .25f));
            var apart = 0f;
            foreach (var by in new[] { .001f, .005f, .01f })
            {
                Vector3 Mid(MotionTransform[] pose)
                {
                    var model = Model(body, pose);
                    var spot = model[limb.End].Position;
                    return Solve(body, pose, limb, limbRest, spot + Vector3.Normalize(model[limb.Root].Position - spot) * by).Model[limb.Mid].Position;
                }
                apart = Math.Max(apart, Vector3.Distance(Mid(minus), Mid(plus)));
            }
            check(apart < .002f, $"the {name} a quarter degree either side of straight, pulled in, puts the {joint} in one place (apart up to {apart * 1000:0.00} mm)");

            // 10. The hinge turned round about the upper bone, 1 degree at a time: nothing moves up to 120, then the joint comes round without a jump.
            var bent40 = Bent(body, rest, limb, 40);
            Vector3? lastMid = null;
            var (worstStep, worstStill) = (0f, 0f);
            for (var turn = 0; turn <= 180; turn++)
            {
                var pose = Hinged(body, bent40, limb, turn);
                var model = Model(body, pose);
                var mid = Solve(body, pose, limb, limbRest, model[limb.End].Position).Model[limb.Mid].Position;
                if (lastMid is { } was)
                    worstStep = Math.Max(worstStep, Vector3.Distance(mid, was));
                if (turn <= 120)
                    worstStill = Math.Max(worstStill, Vector3.Distance(mid, model[limb.Mid].Position));
                lastMid = mid;
            }
            check(worstStep < .025f && worstStill < 1e-5f,
                $"the {name}'s hinge turned round to 180 moves nothing up to 120 and the {joint} never jumps (largest step {worstStep * 100:0.00} cm, moved {worstStill * 1000:0.000} mm by 120)");

            // 11. Far from its own spot only the aim counts: the pose with the joint turned 30 degrees about the root-end line solves the same.
            var root = posedModel[limb.Root].Position;
            var line = Vector3.Normalize(posedModel[limb.End].Position - root);
            var swung = posed.ToArray();
            var parent = Quaternion.Normalize(posedModel[body.Bones[limb.Root].Parent].Rotation);
            swung[limb.Root] = swung[limb.Root] with
            {
                Rotation = Quaternion.Normalize(Quaternion.Inverse(parent) * Q(line, 30) * Quaternion.Normalize(posedModel[limb.Root].Rotation)),
            };
            var reach = Vector3.Distance(posedModel[limb.Mid].Position, root) + Vector3.Distance(posedModel[limb.End].Position, posedModel[limb.Mid].Position);
            var differ = 0f;
            var used = 0;
            // Aims within reach: a limb pulled straight puts its mid joint on the line, where only float noise tells two poses apart.
            foreach (var share in new[] { .5f, .75f })
                for (var x = -1; x <= 1; x++)
                    for (var y = -1; y <= 1; y++)
                        for (var z = -1; z <= 1; z++)
                        {
                            if (x == 0 && y == 0 && z == 0)
                                continue;
                            var aim = posedModel[limb.End].Position + Vector3.Normalize(new Vector3(x, y, z)) * share * reach;
                            if (Vector3.Distance(aim, root) > .9f * reach)
                                continue;
                            used++;
                            differ = Math.Max(differ, Vector3.Distance(Solve(body, posed, limb, limbRest, aim).Model[limb.Mid].Position,
                                Solve(body, swung, limb, limbRest, aim).Model[limb.Mid].Position));
                        }
            check(Vector3.Distance(Model(body, swung)[limb.End].Position, posedModel[limb.End].Position) < 1e-5f && used >= 10 && differ < 1e-4f,
                $"the {name} aimed half its length or more from its own spot doesn't keep the pose's own swing ({used} aims, differ by up to {differ * 1000:0.000} mm)");
        }

        // 12. A skeleton without the chest, the arm bending from its clavicle: its own spot holds and an aim out of reach stays finite.
        var noChest = body with { Bones = body.Bones.SetItem(index["j_sebo_c"], body.Bones[index["j_sebo_c"]] with { Name = "x_chest" }) };
        var clavicleArm = PinLayers.Chain(noChest, new MotionPin("j_te_l", Top: "j_sako_l"));
        var clavicleRest = PinSolver.Rest(noChest, clavicleArm);
        foreach (var (shape, pose) in new[] { ("at rest", rest), ("posed", posed) })
        {
            var (solved, _) = Solve(noChest, pose, clavicleArm, clavicleRest, Model(noChest, pose)[clavicleArm.End].Position);
            var worst = clavicleArm.Bones.Max(b => Turned(pose[b].Rotation, solved[b].Rotation));
            var (farLocal, farModel) = Solve(noChest, pose, clavicleArm, clavicleRest, shoulder + new Vector3(1, .3f, .5f));
            check(worst < .001 && Finite(farLocal) && Finite(farModel),
                $"without the chest an arm {shape} bending from its clavicle stays at its own spot (turned up to {worst:0.000000} deg) and stays finite past its reach");
        }

        // The whole body turned a quarter about X at n_hara, the aims with it: the answer turns the same way.
        var hara = index["n_hara"];
        var tip = Q(Vector3.UnitX, 90);
        var pivot = restModel[hara].Position;
        Vector3 Tipped(Vector3 point) => pivot + Vector3.Transform(point - pivot, tip);
        var tipped = posed.ToArray();
        tipped[hara] = tipped[hara] with { Rotation = Quaternion.Normalize(tip * tipped[hara].Rotation) };
        foreach (var (limb, limbRest, name, _, aims) in limbs)
        {
            var worst = 0f;
            foreach (var aim in aims)
            {
                var upright = Solve(body, posed, limb, limbRest, aim).Model[limb.Mid].Position;
                var turned = Solve(body, tipped, limb, limbRest, Tipped(aim)).Model[limb.Mid].Position;
                worst = Math.Max(worst, Vector3.Distance(Tipped(upright), turned));
            }
            check(worst < 1e-4f, $"the {name} on a body turned a quarter solves as the upright one turned (off by up to {worst * 1000:0.000} mm)");
        }

        // A thigh scaled 1.3: its own spot holds and the foot lands on an aim within reach.
        var scaled = rest.ToArray();
        scaled[leg.Root] = scaled[leg.Root] with { Scale = new Vector3(1.3f) };
        var scaledModel = Model(body, scaled);
        var (scaledSolved, _) = Solve(body, scaled, leg, legRest, scaledModel[leg.End].Position);
        var scaledInside = scaledModel[leg.Root].Position + Vector3.Normalize(new Vector3(.2f, -1, .3f)) * .6f;
        var scaledReached = Solve(body, scaled, leg, legRest, scaledInside).Model;
        check(leg.Bones.Max(b => Turned(scaled[b].Rotation, scaledSolved[b].Rotation)) < .001 && Vector3.Distance(scaledReached[leg.End].Position, scaledInside) < 1e-4f,
            "a scaled thigh stays at its own spot and the foot lands on an aim within reach");

        // The bad directions: an arm aimed opposite its home in the chest's frame, a leg aimed straight up, an aim on the root.
        foreach (var (shape, pose) in new[] { ("at rest", rest), ("posed", posed) })
        {
            var model = Model(body, pose);
            var chest = Quaternion.Normalize(model[index["j_sebo_c"]].Rotation);
            var solves = new[]
            {
                Solve(body, pose, arm, armRest, model[arm.Root].Position + Vector3.Transform(-Vector3.Normalize(new Vector3(1, 0, 1)), chest) * .4f),
                Solve(body, pose, leg, legRest, model[leg.Root].Position + new Vector3(0, .5f, 0)),
                Solve(body, pose, arm, armRest, model[arm.Root].Position),
                Solve(body, pose, leg, legRest, model[leg.Root].Position),
            };
            check(solves.All(s => Finite(s.Local) && Finite(s.Model)), $"from {shape} an arm aimed opposite home, a leg aimed straight up and aims on the root stay finite");
        }
    }

    /// <summary>
    /// The rule at drag level: a drag from its start keys what its last aim gives, whichever way the end went, and a hip drag holds
    /// the feet and bends the knees forward, the same in one step as in ten.
    /// </summary>
    private static void Dragging(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var arm = PinLayers.Chain(body, new MotionPin("j_te_l"));
        var leg = PinLayers.Chain(body, new MotionPin(PinChains.FootL));
        var posed = Posed(body, arm, leg);
        var posedModel = Model(body, posed);
        var restModel = Model(body, Rest(body));
        TimelineDocument Doc() => new TimelineDocument(100, 100, null, [], 1) with
        {
            Motion = [new MotionLayer("m1", MotionLayerKind.Pose, "Layer 1", 0, 30, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear, [], [])],
        };
        MotionLayer Keyed(TimelineDocument doc) => MotionEdits.Find(doc, "m1")!;
        // The largest turn between two documents' keys, a bone one of them doesn't key standing as before has it.
        double Apart(TimelineDocument a, TimelineDocument b, MotionTransform[] before)
        {
            var (x, y) = (Keyed(a).Keys.Single().Bones, Keyed(b).Keys.Single().Bones);
            return x.Keys.Union(y.Keys).Max(name => Turned(x.TryGetValue(name, out var p) ? p.Rotation : before[index[name]].Rotation,
                y.TryGetValue(name, out var q) ? q.Rotation : before[index[name]].Rotation));
        }

        // 1. From posed, 5 mm a frame, the same last aim straight and by way of the side: the hand in front of the other shoulder, the foot in front.
        var shoulder = restModel[arm.Root].Position;
        var hip = restModel[leg.Root].Position;
        foreach (var (bone, limb, name, side, aim) in new[]
        {
            ("j_te_l", arm, "hand", shoulder + new Vector3(.4f, .05f, .1f), restModel[index["j_ude_a_r"]].Position + new Vector3(0, 0, .15f)),
            (PinChains.FootL, leg, "foot", hip + new Vector3(.45f, -.45f, 0), hip + new Vector3(0, -.3f, .35f)),
        })
        {
            var found = PoseEdits.Limb(body, bone);
            TimelineDocument Drag(params Vector3[] points)
            {
                var doc = Doc();
                foreach (var point in Walk(.005f, points))
                {
                    var layer = Keyed(doc);
                    doc = PoseEdits.Reach(doc, layer, 0, body, posed, MotionEvaluator.ApplyAt(body, posed, [layer], 0), bone, point, 1, start: posed, limb: found);
                }
                return doc;
            }
            var start = posedModel[limb.End].Position;
            var apart = Apart(Drag(start, aim), Drag(start, side, aim), posed);
            check(apart < .01, $"a {name} dragged straight to an aim and by way of the side keys the same turns (apart up to {apart:0.0000} deg)");
        }

        // A leg nearly straight, its knee a little forward or backward: the foot's first millimetre toward the hip takes the knee along, not out.
        foreach (var degrees in new[] { 3f, -3f })
        {
            var straight = Bent(body, Rest(body), leg, degrees);
            var was = Model(body, straight);
            var toward = Vector3.Normalize(was[leg.Root].Position - was[leg.End].Position);
            float Knee(float by)
            {
                var doc = Doc();
                doc = PoseEdits.Reach(doc, Keyed(doc), 0, body, straight, straight, PinChains.FootL, was[leg.End].Position + toward * by, 1, start: straight,
                    limb: PoseEdits.Limb(body, PinChains.FootL));
                return Vector3.Distance(Model(body, MotionEvaluator.ApplyAt(body, straight, [Keyed(doc)], 0))[leg.Mid].Position, was[leg.Mid].Position);
            }
            var (still, first) = (Knee(0), Knee(.001f));
            check(still < 1e-4f && first < .012f,
                $"a foot dragged from a leg bent {degrees} degrees takes the knee along (unmoved {still * 1000:0.0} mm, after the first millimetre {first * 1000:0.0} mm)");
        }

        // 4. Hips dragged 10 cm down, holding both feet (alone, and with both hands, whose chains share the back and are solved twice).
        var bent = Rest(body);
        bent[index["j_ude_b_l"]] = bent[index["j_ude_b_l"]] with { Rotation = Q(Vector3.UnitY, -80) };
        bent[index["j_ude_b_r"]] = bent[index["j_ude_b_r"]] with { Rotation = Q(Vector3.UnitY, 80) };
        var bentModel = Model(body, bent);
        var hips = index[PinChains.Hips];
        var down = bentModel[hips].Position + new Vector3(0, -.1f, 0);
        var legs = new[] { leg, PinLayers.Chain(body, new MotionPin(PinChains.FootR)) };
        foreach (var (held, what) in new[] { (new[] { PinChains.FootL, PinChains.FootR }, "both feet"), (HipSolver.Defaults.ToArray(), "both feet and both hands") })
        {
            var anchors = HipSolver.Anchors(body, held);
            var (local, model) = (bent.ToArray(), bentModel.ToArray());
            HipSolver.Solve(body, local, model, hips, down, anchors.AsSpan(), bentModel);
            var forward = legs.Min(l => Off(model, l).Z);
            var feet = legs.Max(l => Vector3.Distance(model[l.End].Position, bentModel[l.End].Position));
            check(forward > 0 && feet < 1e-4f,
                $"hips dragged 10 cm down holding {what} bend both knees forward of the hip-foot lines and keep the feet (knee directions forward by at least {forward:0.0000}, feet off by up to {feet * 1000:0.0000} mm)");
            TimelineDocument DragHips(int steps)
            {
                var doc = Doc();
                for (var step = 1; step <= steps; step++)
                {
                    var layer = Keyed(doc);
                    doc = PoseEdits.DragHips(doc, layer, 0, body, bent, MotionEvaluator.ApplyAt(body, bent, [layer], 0), bent,
                        Vector3.Lerp(bentModel[hips].Position, down, step / (float)steps), anchors.AsSpan(), 1);
                }
                return doc;
            }
            var apart = Apart(DragHips(1), DragHips(10), bent);
            check(apart < .01, $"hips dragged 10 cm down holding {what} key the same turns in one step as in ten (apart up to {apart:0.0000} deg)");
        }
    }

    /// <summary>
    /// The rule per sample: over a clip that swings the arm, turns the chest and bends the knee, a hand pinned in front of the other
    /// shoulder and a foot pinned out at hip height move the elbow and knee without a jump and keep the elbow on its own side, and the
    /// hand pin fading in doesn't pop the elbow.
    /// </summary>
    private static void Pinning(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var arm = PinLayers.Chain(body, new MotionPin("j_te_l"));
        var leg = PinLayers.Chain(body, new MotionPin(PinChains.FootL));
        var (chest, hips) = (index["j_sebo_c"], index[PinChains.Hips]);
        // 40 samples: the upper arm swings 60 degrees forward and 60 back, the chest turns 20 either way, the knee bends from straight to 50 and back.
        var poses = Enumerable.Range(0, 40).Select(i =>
        {
            var phase = 2 * MathF.PI * i / 39;
            var pose = Rest(body);
            pose[arm.Root] = pose[arm.Root] with { Rotation = Quaternion.Normalize(Q(Vector3.UnitY, -60 * MathF.Sin(phase)) * pose[arm.Root].Rotation) };
            pose[chest] = pose[chest] with { Rotation = Quaternion.Normalize(Q(Vector3.UnitY, 20 * MathF.Sin(phase)) * pose[chest].Rotation) };
            return Bent(body, pose, leg, 25 * (1 - MathF.Cos(phase))).Select(t => t.ToBone()).ToArray();
        }).ToArray();
        MotionClip Clip() => MotionClip.FromPoses(body, 39f / 30, poses);
        MotionClip Applied(params MotionLayer[] layers)
        {
            var clip = Clip();
            MotionEvaluator.Apply(clip, layers);
            return clip;
        }
        MotionTransform[] At(MotionClip clip, int sample) => Model(body, [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))]);
        MotionLayer Pin(string key, string bone, string relativeTo, MotionTransform value, float amount = 1) =>
            new(key, MotionLayerKind.Pin, "Pin 1", 0, 39, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear, [],
                [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, value.ToBone()))], Pins: [new MotionPin(bone, RelativeTo: relativeTo)]);

        // The hand 13 cm in front of the other shoulder against the chest, the foot out to the left at hip height against the hips, as at rest.
        var restModel = Model(body, Rest(body));
        var hand = MotionEvaluator.Relative(restModel[chest], restModel[arm.End] with { Position = restModel[index["j_ude_a_r"]].Position + new Vector3(0, 0, .13f) });
        var foot = MotionEvaluator.Relative(restModel[hips], restModel[leg.End] with { Position = restModel[leg.Root].Position + new Vector3(.7f, 0, 0) });
        var handPin = Pin("m1", "j_te_l", "j_sebo_c", hand);

        // 2. Both pins at full pull: between neighbouring samples the elbow and the knee move at most 6 cm more than the clip's own do.
        var plain = Clip();
        var pinned = Applied(handPin, Pin("m2", PinChains.FootL, PinChains.Hips, foot));
        var (elbowJump, kneeJump, ownSide, sideSample, handOff, footOff) = (float.MinValue, float.MinValue, float.MaxValue, 0, 0f, 0f);
        for (var i = 0; i < plain.Samples; i++)
        {
            var (was, now) = (At(plain, i), At(pinned, i));
            handOff = Math.Max(handOff, Vector3.Distance(now[arm.End].Position, MotionEvaluator.Compose(now[chest], hand).Position));
            footOff = Math.Max(footOff, Vector3.Distance(now[leg.End].Position, MotionEvaluator.Compose(now[hips], foot).Position));
            // The body's side: along the chest's own x, which the clip turns.
            var side = MotionEvaluator.Relative(now[chest], now[arm.Mid]).Position.X;
            if (side < ownSide)
                (ownSide, sideSample) = (side, i);
            if (i == 0)
                continue;
            var (wasBefore, nowBefore) = (At(plain, i - 1), At(pinned, i - 1));
            float Jump(int bone) => Vector3.Distance(now[bone].Position, nowBefore[bone].Position) - Vector3.Distance(was[bone].Position, wasBefore[bone].Position);
            (elbowJump, kneeJump) = (Math.Max(elbowJump, Jump(arm.Mid)), Math.Max(kneeJump, Jump(leg.Mid)));
        }
        check(handOff < .01f && footOff < .01f && elbowJump < .06f && kneeJump < .06f,
            $"a hand and a foot pinned over a moving clip move the elbow and the knee without a jump (steps over the clip's by up to {elbowJump * 100:0.00} cm and {kneeJump * 100:0.00} cm; hand and foot off their pins by up to {handOff * 1000:0.000} mm and {footOff * 1000:0.000} mm)");
        check(ownSide > 0,
            $"a hand pinned in front of the other shoulder over a moving clip keeps the elbow on its own side of the chest (along the chest's own x at least {ownSide * 100:0.00} cm, sample {sideSample})");

        // 3. The hand pin fading in, at pulls 0.02, 0.05 and 0.1 after none: the elbow moves at most 1 cm for each 3 mm the hand moves.
        var pulls = new[] { 0, .02f, .05f, .1f };
        var clips = pulls.Select(pull => pull == 0 ? plain : Applied(handPin with { Amount = pull })).ToArray();
        var (rate, worstSample, worstPull) = (0f, 0, 0f);
        for (var i = 0; i < plain.Samples; i++)
            for (var k = 1; k < pulls.Length; k++)
            {
                var (a, b) = (At(clips[k - 1], i), At(clips[k], i));
                var moved = Vector3.Distance(a[arm.Mid].Position, b[arm.Mid].Position) / Vector3.Distance(a[arm.End].Position, b[arm.End].Position);
                if (moved > rate)
                    (rate, worstSample, worstPull) = (moved, i, pulls[k]);
            }
        check(rate <= 10 / 3f, $"a hand pin fading in moves the elbow at most 1 cm for each 3 mm of hand (up to {rate:0.000} mm a mm, sample {worstSample}, pull {worstPull})");
    }

    /// <summary>
    /// The arm's cut at 140 degrees inward of natural, on both arms: an elbow 141 inward is counted 219 outward and comes home over the
    /// outside, one 139 inward comes home the short way, inward, and neither goes through the chest.
    /// </summary>
    private static void Cut(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        var index = MotionEvaluator.Index(body);
        var arm = PinLayers.Chain(body, new MotionPin("j_te_l"));
        var twin = PinLayers.Chain(body, new MotionPin("j_te_r"));
        var leg = PinLayers.Chain(body, new MotionPin(PinChains.FootL));
        var (armRest, twinRest) = (PinSolver.Rest(body, arm), PinSolver.Rest(body, twin));
        var posed = Posed(body, arm, leg);
        var posedModel = Model(body, posed);
        var chest = index["j_sebo_c"];
        var root = posedModel[arm.Root].Position;
        var line = Vector3.Normalize(posedModel[arm.End].Position - root);
        var parent = Quaternion.Normalize(posedModel[body.Bones[arm.Root].Parent].Rotation);
        var reach = Vector3.Distance(posedModel[arm.Mid].Position, root) + Vector3.Distance(posedModel[arm.End].Position, posedModel[arm.Mid].Position);
        foreach (var target in new[] { -139f, -141f })
        {
            // The posed left arm turned about its shoulder-hand line until the elbow sits target degrees outward of natural; the right arm mirrors it.
            var left = posed.ToArray();
            left[arm.Root] = left[arm.Root] with
            {
                Rotation = Quaternion.Normalize(Quaternion.Inverse(parent) * Q(line, target - Outward(posedModel, arm, armRest)) * Quaternion.Normalize(posedModel[arm.Root].Rotation)),
            };
            var hand = Model(body, left)[arm.End].Position;
            // Dragged out to the side 1 mm at a time, far enough that the pose's own swing fades out.
            var aims = Walk(hand, root + new Vector3(.4f, .05f, .1f)).ToArray();
            foreach (var (limb, rest, pose, side, right) in new[] { (arm, armRest, left, "left", false), (twin, twinRest, Mirrored(body, left), "right", true) })
            {
                var began = Outward(Model(body, pose), limb, rest);
                var (least, most, half, halfway, ownSide) = (float.MaxValue, float.MinValue, 0f, float.MaxValue, float.MaxValue);
                foreach (var aim in aims)
                {
                    var solved = Solve(body, pose, limb, rest, right ? Mirror(aim) : aim).Model;
                    // Counted as the rule counts it, in (-140, 220].
                    var offset = Outward(solved, limb, rest);
                    if (offset <= -140)
                        offset += 360;
                    (least, most) = (Math.Min(least, offset), Math.Max(most, offset));
                    var off = MathF.Abs(Vector3.Distance(aim, hand) - .25f * reach);
                    if (off < halfway)
                        (halfway, half) = (off, offset);
                    ownSide = Math.Min(ownSide, (right ? -1 : 1) * (solved[limb.Mid].Position.X - solved[chest].Position.X));
                }
                var wraps = target < -140;
                check(MathF.Abs(began - target) < .01f && ownSide > 0 && (wraps ? least > -1 && half > 45 : most < 1 && half < -45),
                    $"the {side} elbow {-target} degrees inward of natural comes home {(wraps ? "over the outside" : "the short way, inward")}, on its own side of the chest " +
                    $"(began at {began:0.000}, then from {least:0.0} to {most:0.0}, {half:0.0} halfway; x past the chest's by at least {ownSide * 100:0.00} cm)");
            }
        }
    }

    /// <summary>The mid joint's angle off the natural direction for the limb's own root-end line, about that line, outward positive, in (-180, 180].</summary>
    private static float Outward(MotionTransform[] model, PinChain limb, LimbRest rest)
    {
        var root = model[limb.Root].Position;
        var line = Vector3.Normalize(model[limb.End].Position - root);
        var upper = model[limb.Mid].Position - root;
        var own = upper - Vector3.Dot(upper, line) * line;
        var natural = LimbSwing.Natural(line, rest.FrameTurn(model), rest.Kind, rest.Right);
        var degrees = MathF.Atan2(Vector3.Dot(Vector3.Cross(natural, own), line), Vector3.Dot(natural, own)) * 180 / MathF.PI;
        return rest.Right ? -degrees : degrees;
    }

    /// <summary>A solve of <paramref name="limb"/> on a copy of <paramref name="pose"/>.</summary>
    private static (MotionTransform[] Local, MotionTransform[] Model) Solve(SkeletonDescription body, MotionTransform[] pose, PinChain limb, LimbRest rest, Vector3 aim,
        float weight = 1, float bend = 0)
    {
        var local = pose.ToArray();
        var model = Model(body, local);
        PinSolver.Reach(body, local, model, limb, aim, rest, weight, bend);
        return (local, model);
    }

    private static MotionTransform[] Rest(SkeletonDescription body) => [.. body.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static MotionTransform[] Model(SkeletonDescription body, MotionTransform[] local) => MotionEvaluator.ModelSpace(body, local);

    /// <summary>The rest pose with the upper arm turned 40 degrees forward and 30 down, the elbow bent 70, the thigh lifted 25 and the knee bent 45.</summary>
    private static MotionTransform[] Posed(SkeletonDescription body, PinChain arm, PinChain leg)
    {
        var pose = Rest(body);
        pose[arm.Root] = pose[arm.Root] with { Rotation = Quaternion.Normalize(Q(Vector3.UnitY, -40) * Q(Vector3.UnitZ, -30) * pose[arm.Root].Rotation) };
        pose[leg.Root] = pose[leg.Root] with { Rotation = Quaternion.Normalize(Q(Vector3.UnitX, -25) * pose[leg.Root].Rotation) };
        return Bent(body, Bent(body, pose, arm, 70), leg, 45);
    }

    /// <summary><paramref name="pose"/> with the limb's mid joint turned about its rest hinge until the limb bends <paramref name="degrees"/> (minus: backwards).</summary>
    private static MotionTransform[] Bent(SkeletonDescription body, MotionTransform[] pose, PinChain limb, float degrees)
    {
        var normal = PinSolver.Rest(body, limb).Normal;
        var model = Model(body, pose);
        var hinge = Vector3.Transform(Vector3.Transform(normal, Quaternion.Normalize(model[limb.Root].Rotation)), Quaternion.Inverse(Quaternion.Normalize(model[limb.Mid].Rotation)));
        var bent = pose.ToArray();
        bent[limb.Mid] = bent[limb.Mid] with { Rotation = Quaternion.Normalize(bent[limb.Mid].Rotation * Q(hinge, degrees - SignedBend(model, limb, normal))) };
        return bent;
    }

    /// <summary><paramref name="pose"/> with the limb's mid bone turned <paramref name="degrees"/> about the upper bone's length: its hinge turns off the rest's.</summary>
    private static MotionTransform[] Hinged(SkeletonDescription body, MotionTransform[] pose, PinChain limb, float degrees)
    {
        var turned = pose.ToArray();
        var along = Vector3.Normalize(body.Bones[limb.Mid].Reference.Position);
        turned[limb.Mid] = turned[limb.Mid] with { Rotation = Quaternion.Normalize(Q(along, degrees) * turned[limb.Mid].Rotation) };
        return turned;
    }

    /// <summary><paramref name="pose"/> mirrored across the body's middle: positions and turns mirrored in X, left and right bones swapped.</summary>
    private static MotionTransform[] Mirrored(SkeletonDescription body, MotionTransform[] pose)
    {
        var index = MotionEvaluator.Index(body);
        var mirrored = new MotionTransform[pose.Length];
        for (var b = 0; b < pose.Length; b++)
        {
            var name = body.Bones[b].Name;
            var twin = name.EndsWith("_l", StringComparison.Ordinal) ? name[..^2] + "_r" : name.EndsWith("_r", StringComparison.Ordinal) ? name[..^2] + "_l" : name;
            var t = pose[b];
            mirrored[index[twin]] = t with { Position = Mirror(t.Position), Rotation = new Quaternion(t.Rotation.X, -t.Rotation.Y, -t.Rotation.Z, t.Rotation.W) };
        }
        return mirrored;
    }

    private static Vector3 Mirror(Vector3 v) => v with { X = -v.X };

    /// <summary>The limb's hinge in its upper bone's own space, unit; zero for a straight limb.</summary>
    private static Vector3 Hinge(MotionTransform[] model, PinChain limb)
    {
        var cross = Vector3.Cross(model[limb.Mid].Position - model[limb.Root].Position, model[limb.End].Position - model[limb.Mid].Position);
        return cross.Length() < 1e-9f ? Vector3.Zero : Vector3.Normalize(Vector3.Transform(cross, Quaternion.Inverse(Quaternion.Normalize(model[limb.Root].Rotation))));
    }

    /// <summary>How far the limb bends, in degrees from straight: minus where its hinge is against <paramref name="restNormal"/>.</summary>
    private static float SignedBend(MotionTransform[] model, PinChain limb, Vector3 restNormal)
    {
        var upper = model[limb.Mid].Position - model[limb.Root].Position;
        var lower = model[limb.End].Position - model[limb.Mid].Position;
        var degrees = MathF.Atan2(Vector3.Cross(upper, lower).Length(), Vector3.Dot(upper, lower)) * 180 / MathF.PI;
        return Vector3.Dot(Hinge(model, limb), restNormal) < 0 ? -degrees : degrees;
    }

    /// <summary>The unit direction from the root-end line out to the mid joint.</summary>
    private static Vector3 Off(MotionTransform[] model, PinChain limb)
    {
        var a = model[limb.Root].Position;
        var line = Vector3.Normalize(model[limb.End].Position - a);
        var mid = model[limb.Mid].Position - a;
        return Vector3.Normalize(mid - Vector3.Dot(mid, line) * line);
    }

    /// <summary>Aims 1 mm apart or less along the straight lines through <paramref name="points"/>, the first left out.</summary>
    private static IEnumerable<Vector3> Walk(params Vector3[] points) => Walk(.001f, points);

    /// <summary>Aims <paramref name="step"/> apart or less along the straight lines through <paramref name="points"/>, the first left out.</summary>
    private static IEnumerable<Vector3> Walk(float step, params Vector3[] points)
    {
        for (var i = 0; i + 1 < points.Length; i++)
        {
            var steps = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(points[i], points[i + 1]) / step));
            for (var s = 1; s <= steps; s++)
                yield return Vector3.Lerp(points[i], points[i + 1], s / (float)steps);
        }
    }

    /// <summary>The angle between two turns in degrees, in double so a thousandth of a degree shows.</summary>
    internal static double Turned(Quaternion a, Quaternion b)
    {
        // The vector part and the scalar of a's inverse times b.
        double aw = a.W, ax = -a.X, ay = -a.Y, az = -a.Z, bw = b.W, bx = b.X, by = b.Y, bz = b.Z;
        var w = aw * bw - ax * bx - ay * by - az * bz;
        var x = aw * bx + ax * bw + ay * bz - az * by;
        var y = aw * by - ax * bz + ay * bw + az * bx;
        var z = aw * bz + ax * by - ay * bx + az * bw;
        return 2 * Math.Atan2(Math.Sqrt(x * x + y * y + z * z), Math.Abs(w)) * 180 / Math.PI;
    }

    private static bool Finite(MotionTransform[] pose) => pose.All(t =>
        float.IsFinite(t.Position.X) && float.IsFinite(t.Position.Y) && float.IsFinite(t.Position.Z) &&
        float.IsFinite(t.Rotation.X) && float.IsFinite(t.Rotation.Y) && float.IsFinite(t.Rotation.Z) && float.IsFinite(t.Rotation.W));

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);
}
