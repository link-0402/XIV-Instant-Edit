using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;

/// <summary>
/// The penetration solver on one pose: the shaft curls through the opening and on along the canal, never flipping or snapping as
/// the opening slides along it; how deep the shaft is in; and the partner's side bones moving apart while it is.
/// </summary>
internal static class PenetrationSolverFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Through(check, reject);
        Slide(check);
        Joint(check);
        Canal(check);
        OnlyShaft(check);
        Weight(check);
        Degenerate(check);
        Depths(check);
        Spread(check);
        Collapse(check);
    }

    /// <summary>
    /// Past the opening the shaft shrinks: each bone whose joint is 2 cm or more past it, all the way to the floor from 4 cm, the bones
    /// before that full size; never as it slides out, nor where the shaft comes out of the canal; its joints stay where they are.
    /// </summary>
    private static void Collapse(Action<bool, string> check)
    {
        static float Size(MotionTransform[] model, int bone) => model[bone].Scale.X;
        // The opening 4 cm down the shaft's line, the canal along it: joints at 5, 7.5, 10 and 12.5 cm are 1, 3.5, 6 and 8.5 cm past it.
        var straight = Vector3.UnitZ;
        var (local, model) = Given(Opening(Top + new Vector3(0, 0, .04f), straight));
        var sizes = Shaft.Select(b => Size(model, b)).ToArray();
        var partly = 1 - (1 - PenetrationSolver.CollapsedScale) * AnimationPoseRules.SmoothStep(.75f);
        check(sizes[0] == 1 && sizes[1] == 1 && sizes[2] == 1 && MathF.Abs(sizes[3] - partly) < 1e-5f &&
              MathF.Abs(sizes[4] - PenetrationSolver.CollapsedScale) < 1e-5f && MathF.Abs(sizes[5] - PenetrationSolver.CollapsedScale) < 1e-5f &&
              Shaft.All(b => model[b].Scale.X == model[b].Scale.Y && model[b].Scale.Y == model[b].Scale.Z),
            $"penetration collapse: bones 2 cm or more past the opening shrink, all of it from 4 cm, the rest full size ({string.Join(", ", sizes.Select(s => $"{s:F3}"))})");
        var rest = Rest(Giver());
        var unshrunk = local.Select((t, b) => Shaft.Contains(b) ? t with { Scale = Vector3.One } : t).ToArray();
        var same = Points(local, model).Zip(Points(unshrunk, MotionEvaluator.ModelSpace(Giver(), unshrunk))).Max(p => Vector3.Distance(p.First, p.Second));
        check(same < 1e-6f && Shaft.All(b => local[b].Position == rest[b].Position),
            $"penetration collapse: the shaft's joints and tip stay where they are, so her depth reads the same ({same:E1} m)");

        var (half, halfModel) = Given(Opening(Top + new Vector3(0, 0, .04f), straight), .5f);
        check(MathF.Abs(Size(halfModel, Shaft[^1]) - (1 - (1 - PenetrationSolver.CollapsedScale) * .5f)) < 1e-5f,
            $"penetration collapse: half the weight shrinks a bone half way ({Size(halfModel, Shaft[^1]):F4})");

        var (past, pastModel) = Given(Opening(Spot(.25f), straight));
        var (outward, outwardModel) = Given(Opening(Top + new Vector3(0, 0, .04f), -straight));
        check(Shaft.All(b => Size(pastModel, b) == 1 && Size(outwardModel, b) == 1),
            "penetration collapse: an opening past the tip, or a shaft crossing it on the way out, shrinks nothing");

        // The opening sliding from 15 cm down the line to its top in 0.1 mm steps, 1 cm off it: no bone's size jumps.
        float[]? last = null;
        var worst = 0f;
        var worstAt = 0f;
        for (var i = 1500; i >= 0; i--)
        {
            var (_, slid) = Given(Opening(Spot(i / 10000f, .01f), straight));
            var now = Shaft.Select(b => Size(slid, b)).ToArray();
            if (last != null)
                for (var k = 0; k < now.Length; k++)
                    if (MathF.Abs(now[k] - last[k]) > worst)
                        (worst, worstAt) = (MathF.Abs(now[k] - last[k]), i / 10f);
            last = now;
        }
        check(worst <= .01f, $"penetration collapse: the shaft's size never jumps as the opening slides along it (at most {worst:F4} a 0.1 mm step, at {worstAt:F1} mm)");
    }

    // A body with a shaft of six bones 2.5 cm apart along +Z under the hips.
    private const int Root = 0, Hara = 1, Kosi = 2, ShaftA = 5;
    private static readonly int[] Shaft = [5, 6, 7, 8, 9, 10];

    private static SkeletonDescription Giver() => new("giver", "giver-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
        new("j_kosi", Hara, 0, T(Vector3.Zero)),
        new("j_asi_a_l", Kosi, 0, T(new Vector3(.1f, -.1f, 0))),
        new("j_asi_a_r", Kosi, 0, T(new Vector3(-.1f, -.1f, 0))),
        new("iv_ochinko_a", Kosi, 0, T(new Vector3(0, -.05f, .05f))),
        new("iv_ochinko_b", ShaftA, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_c", ShaftA + 1, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_d", ShaftA + 2, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_e", ShaftA + 3, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_f", ShaftA + 4, 0, T(new Vector3(0, 0, .025f))),
    ], [], [], []);

    // A partner with both openings under the hips: the front one's canal goes (0, 0.92, -0.38) with a side bone 1 cm to either
    // side of it, the back one's (0, 0.6, 0.8) with both side bones on its own spot.
    private const int Omanko = 5, InshinL = 6, InshinR = 7, Koumon = 8, KoumonL = 9, KoumonR = 10;
    private static readonly Vector3 FrontCanal = Vector3.Normalize(new Vector3(0, .92f, -.38f));
    private static readonly Vector3 BackCanal = Vector3.Normalize(new Vector3(0, .6f, .8f));

    private static SkeletonDescription Receiver()
    {
        var front = PinSolver.Between(-Vector3.UnitX, FrontCanal);
        var back = PinSolver.Between(-Vector3.UnitX, BackCanal);
        var side = Vector3.Transform(new Vector3(.01f, 0, 0), Quaternion.Inverse(front));
        return new("receiver", "receiver-fingerprint",
        [
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
            new("j_kosi", Hara, 0, T(Vector3.Zero)),
            new("j_asi_a_l", Kosi, 0, T(new Vector3(.1f, -.1f, 0))),
            new("j_asi_a_r", Kosi, 0, T(new Vector3(-.1f, -.1f, 0))),
            new("iv_omanko", Kosi, 0, T(new Vector3(0, -.1f, .05f), front)),
            new("iv_inshin_l", Omanko, 0, T(side)),
            new("iv_inshin_r", Omanko, 0, T(-side)),
            new("iv_koumon", Kosi, 0, T(new Vector3(0, -.1f, -.05f), back)),
            new("iv_koumon_l", Koumon, 0, T(Vector3.Zero)),
            new("iv_koumon_r", Koumon, 0, T(Vector3.Zero)),
        ], [], [], []);
    }

    private static readonly Vector3 Top = MotionEvaluator.ModelSpace(Giver(), Rest(Giver()))[ShaftA].Position;

    /// <summary>The spot <paramref name="down"/> along the rest shaft's line from its top, 3 cm (or <paramref name="off"/>) above it.</summary>
    private static Vector3 Spot(float down, float off = .03f) => Top + new Vector3(0, off, down);

    private static MotionTransform Opening(Vector3 at, Vector3 canal) => new(at, PinSolver.Between(-Vector3.UnitX, canal), Vector3.One);

    private static (MotionTransform[] Local, MotionTransform[] Model) Given(MotionTransform opening, float weight = 1, int[]? shaft = null, MotionTransform[]? start = null)
    {
        var skeleton = Giver();
        var local = start?.ToArray() ?? Rest(skeleton);
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        PenetrationSolver.Give(skeleton, local, model, shaft ?? Shaft, opening, weight);
        return (local, model);
    }

    private static (MotionTransform[] Local, MotionTransform[] Model) Aimed(Vector3 spot, MotionTransform[]? start = null)
    {
        var skeleton = Giver();
        var local = start?.ToArray() ?? Rest(skeleton);
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        PenetrationSolver.Aim(skeleton, local, model, Shaft, spot);
        return (local, model);
    }

    /// <summary>The rest pose with every shaft bone turned <paramref name="degrees"/> about -X, so the shaft bends toward +Y.</summary>
    private static MotionTransform[] Bent(float degrees)
    {
        var local = Rest(Giver());
        foreach (var b in Shaft)
            local[b] = local[b] with { Rotation = Q(Vector3.UnitX, -degrees) };
        return local;
    }

    private static Vector3[] Points(MotionTransform[] local, MotionTransform[] model, int[]? shaft = null)
    {
        shaft ??= Shaft;
        var points = new Vector3[shaft.Length + 1];
        PenetrationSolver.Points(Giver(), local, model, shaft, points);
        return points;
    }

    /// <summary>How far <paramref name="spot"/> is from the polyline, and how far along it the nearest point lies.</summary>
    private static (float Miss, float Arc) Nearest(Vector3[] points, Vector3 spot)
    {
        var miss = float.MaxValue;
        var arc = 0f;
        var walked = 0f;
        for (var k = 0; k + 1 < points.Length; k++)
        {
            var line = points[k + 1] - points[k];
            var t = Math.Clamp(Vector3.Dot(spot - points[k], line) / line.LengthSquared(), 0, 1);
            var distance = Vector3.Distance(points[k] + line * t, spot);
            if (distance < miss)
            {
                miss = distance;
                arc = walked + t * line.Length();
            }
            walked += line.Length();
        }
        return (miss, arc);
    }

    /// <summary>How far <paramref name="spot"/> is from the last bone's line continued past the tip.</summary>
    private static float LineMiss(Vector3[] points, Vector3 spot)
    {
        var from = points[^2];
        var line = points[^1] - from;
        var t = Math.Max(0, Vector3.Dot(spot - from, line) / line.LengthSquared());
        return Vector3.Distance(from + line * t, spot);
    }

    private static Vector3 Direction(Vector3[] points, int k) => Vector3.Normalize(points[k + 1] - points[k]);

    private static float Angle(Vector3 a, Vector3 b) =>
        MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1, 1)) * 180 / MathF.PI;

    private static void Through(Action<bool, string> check, Action<Action, string> reject)
    {
        var canal = Vector3.UnitZ;
        var misses = new[] { .05f, .09f, .14f }.Select(down =>
        {
            var (local, model) = Given(Opening(Spot(down), canal));
            return Nearest(Points(local, model), Spot(down)).Miss;
        }).ToArray();
        check(misses.All(miss => miss < 1e-3f),
            $"penetration: the shaft passes through an opening 5, 9 and 14 cm down ({string.Join(", ", misses.Select(m => $"{m * 1000:F3}"))} mm off)");
        var (farLocal, farModel) = Given(Opening(Spot(.25f), canal));
        var far = LineMiss(Points(farLocal, farModel), Spot(.25f));
        check(far < 1e-3f, $"penetration: an opening past the tip lies on the last bone's line continued ({far * 1000:F3} mm off)");

        var rest = Rest(Giver());
        var restModel = MotionEvaluator.ModelSpace(Giver(), rest);
        var points = Points(rest, restModel);
        check(points.Length == 7 && Vector3.Distance(points[^1], Top + new Vector3(0, 0, .15f)) < 1e-6f &&
              MathF.Abs(PenetrationSolver.Length(points) - .15f) < 1e-6f,
            "penetration: the shaft's points are its joints and its tip, the last bone's length on");
        reject(() => PenetrationSolver.Points(Giver(), rest, restModel, Shaft, new Vector3[Shaft.Length]), "penetration: the points need one more than the shaft");
    }

    /// <summary>
    /// The opening slides from 25 cm out down to 5 mm behind the top joint's plane, 1 cm and 3 cm off the shaft's line (toward +Y):
    /// through the curl alone, and with the canal along the shaft's line and 30° off it toward that side and away from it. In 0.1 mm
    /// steps no bone moves more than 1° (a snap doesn't shrink with the step); in 1 mm steps no more than 3° at 1 cm off, 5° at 3 cm
    /// off (an opening 3 cm beside the root with a canal leading away is a pose that misses: the jump check guards it).
    /// </summary>
    private static void Slide(Action<bool, string> check)
    {
        foreach (var off in new[] { .01f, .03f })
            foreach (var tilt in new float?[] { null, 0, 30, -30 })
            {
                var canal = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -(tilt ?? 0)));
                var name = $"{off * 100:F0} cm off, {(tilt == null ? "the curl alone" : $"the canal {tilt}° off the shaft's line")}";
                var (jump, jumpAt, _, _) = Sliding(off, tilt, canal, 10);
                check(jump <= 1, $"penetration: {name}, the shaft never snaps as the opening slides along it (at most {jump:F3}° a 0.1 mm step, at {jumpAt:F1} mm)");
                var (rate, rateAt, back, backward) = Sliding(off, tilt, canal, 1);
                var fastest = off < .02f ? 3 : 5;
                check(rate <= fastest, $"penetration: {name}, the shaft turns at most {fastest}° a mm as the opening slides along it ({rate:F2}°, at {rateAt:F0} mm)");
                check(back == null && backward == null,
                    $"penetration: {name}, the shaft never turns its last bone back{(back == null ? "" : $" (from the opening at {back} mm)")}{(backward == null ? "" : $" (toward the body at {backward} mm)")}");
            }

        // A shaft the clip already bends 5° at every joint, the opening 3 cm off on its inside: the point it aims doesn't snap either.
        var bent = Bent(5);
        foreach (var tilt in new float?[] { null, 0, 30 })
        {
            var canal = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -(tilt ?? 0)));
            var (jump, jumpAt, _, _) = Sliding(.03f, tilt, canal, 10, bent);
            check(jump <= 1, $"penetration: a shaft bent 5° a joint, 3 cm off, {(tilt == null ? "the curl alone" : $"the canal {tilt}° off the shaft's line")}, never snaps as the opening slides along it (at most {jump:F3}° a 0.1 mm step, at {jumpAt:F1} mm)");
        }

        // Near the top only the bones before the opening curl: none turns past the line to it.
        var near = Spot(.025f);
        var (nearLocal, nearModel) = Aimed(near);
        var nearPoints = Points(nearLocal, nearModel);
        var limit = Angle(near - Top, Vector3.UnitZ) + 1;
        var most = Enumerable.Range(0, Shaft.Length).Max(k => Angle(Direction(nearPoints, k), Vector3.UnitZ));
        check(most <= limit, $"penetration: an opening near the top curls no bone past the line to it ({most:F2}° at most, the line {limit - 1:F2}°)");

        // Full insertion: the opening 5 mm ahead of the top joint, the aim mostly eased out, and the shaft still runs along the canal.
        var deepCanal = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -40));
        var (deepLocal, deepModel) = Given(Opening(Spot(.005f, .01f), deepCanal));
        var deepTip = Angle(Direction(Points(deepLocal, deepModel), Shaft.Length - 1), deepCanal);
        check(deepTip < 1, $"penetration: at full insertion the shaft still runs along the canal ({deepTip:F2}° off at the tip)");

        // Past the tip every bone takes the same share: each turns the same step more than the one above it.
        var (farLocal, farModel) = Aimed(Spot(.25f));
        var farPoints = Points(farLocal, farModel);
        var steps = Enumerable.Range(0, Shaft.Length).Select(k => Angle(Direction(farPoints, k), k == 0 ? Vector3.UnitZ : Direction(farPoints, k - 1))).ToArray();
        check(steps.Max() - steps.Min() <= .1f && steps.Min() > .1f,
            $"penetration: an opening past the tip curls the shaft evenly ({string.Join(", ", steps.Select(s => $"{s:F2}"))}°)");
    }

    /// <summary>
    /// One slide, <paramref name="perMm"/> steps a millimetre, <paramref name="off"/> beside the shaft's line: the most any shaft bone's
    /// direction moves in a step and where, and where the last bone first turns back from the opening (counted while the opening is
    /// 2 cm or more ahead of the top; at full insertion the canal may lead away from its side) or toward the body (anywhere).
    /// </summary>
    private static (float Worst, float At, float? Back, float? Backward) Sliding(float off, float? tilt, Vector3 canal, int perMm, MotionTransform[]? start = null)
    {
        Vector3[]? last = null;
        var worst = 0f;
        var at = 0f;
        float? back = null, backward = null;
        for (var i = 250 * perMm; i >= -5 * perMm; i--)
        {
            var mm = (float)i / perMm;
            var spot = Spot(mm / 1000, off);
            var (local, model) = tilt == null ? Aimed(spot, start) : Given(Opening(spot, canal), start: start);
            var points = Points(local, model);
            if (last != null)
                for (var k = 0; k < Shaft.Length; k++)
                {
                    var step = Angle(Direction(points, k), Direction(last, k));
                    if (step > worst)
                        (worst, at) = (step, mm);
                }
            var tip = Direction(points, Shaft.Length - 1);
            if (back == null && mm >= 20 && Vector3.Dot(tip, spot - Top) <= 0)
                back = mm;
            if (backward == null && Vector3.Dot(tip, Vector3.UnitZ) <= 0)
                backward = mm;
            last = points;
        }
        return (worst, at, back, backward);
    }

    /// <summary>
    /// A shaft bent 10° at every joint, the opening on it sliding past its third joint in 0.5 mm steps, the canal so far round that
    /// the shaft goes only partly in along it: the canal's pull eases across the joint rather than jumping with the bone it is on.
    /// </summary>
    private static void Joint(Action<bool, string> check)
    {
        var skeleton = Giver();
        var bent = Rest(skeleton);
        foreach (var b in Shaft)
            bent[b] = bent[b] with { Rotation = Q(Vector3.UnitX, -10) };
        var bentModel = MotionEvaluator.ModelSpace(skeleton, bent);
        var line = Points(bent, bentModel);
        var canal = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -130));
        Vector3[]? last = null;
        var worst = 0f;
        for (var step = 0; step <= 80; step++)
        {
            // From 3 to 7 cm along the shaft, its third joint at 5 cm.
            var arc = .03f + step * .0005f;
            var k = (int)(arc / .025f);
            var spot = Vector3.Lerp(line[k], line[k + 1], arc / .025f - k);
            var local = (MotionTransform[])bent.Clone();
            var model = MotionEvaluator.ModelSpace(skeleton, local);
            PenetrationSolver.Give(skeleton, local, model, Shaft, Opening(spot, canal), 1);
            var points = Points(local, model);
            if (last != null)
                for (var j = 0; j < Shaft.Length; j++)
                    worst = Math.Max(worst, Angle(Direction(points, j), Direction(last, j)));
            last = points;
        }
        var tip = Angle(Direction(last!, Shaft.Length - 1), Direction(line, Shaft.Length - 1));
        check(worst <= 3 && tip > 1, $"penetration: the canal's pull eases across a joint as the opening passes it (at most {worst:F2}° a step, the tip {tip:F1}° round)");
    }

    private static void Canal(Action<bool, string> check)
    {
        var spot = Spot(.05f, .01f);
        foreach (var off in new[] { 40, 80 })
        {
            var canal = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -off));
            var (local, model) = Given(Opening(spot, canal));
            var points = Points(local, model);
            var (miss, arc) = Nearest(points, spot);
            var tip = Angle(Direction(points, Shaft.Length - 1), canal);
            var walked = 0f;
            var inside = true;
            for (var k = 1; k < points.Length; k++)
            {
                walked += Vector3.Distance(points[k], points[k - 1]);
                if (walked > arc)
                    inside &= Vector3.Dot(points[k] - spot, canal) > 0;
            }
            check(tip < 1 && miss < 1e-3f && inside,
                $"penetration: past the opening the shaft runs along a canal {off}° off ({tip:F2}° off at the tip, {miss * 1000:F3} mm off the opening)");
        }

        // The gate's ends, on a straight shaft through an opening 6 cm down on its line (nothing to aim): 89° off where it crosses
        // still bends it fully along the canal, 119° off hardly at all.
        var onLine = Top + new Vector3(0, 0, .06f);
        var steep = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -89));
        var (steepLocal, steepModel) = Given(Opening(onLine, steep));
        var steepTip = Angle(Direction(Points(steepLocal, steepModel), Shaft.Length - 1), steep);
        check(steepTip < 1, $"penetration: a canal 89° off where the shaft crosses still takes the full bend ({steepTip:F2}° off at the tip)");
        var against = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -119));
        var (againstLocal, againstModel) = Given(Opening(onLine, against));
        var (lineLocal, lineModel) = Aimed(onLine);
        var linePoints = Points(lineLocal, lineModel);
        var againstPoints = Points(againstLocal, againstModel);
        var turned = Enumerable.Range(0, Shaft.Length).Max(k => Angle(Direction(againstPoints, k), Direction(linePoints, k)));
        check(turned < 1, $"penetration: a canal 119° off where the shaft crosses hardly bends it ({turned:F2}° at most)");

        // 120° off the shaft's line on the side away from the opening, so also at least 120° off the curled shaft where it crosses.
        var across = Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, 120));
        var (acrossLocal, acrossModel) = Given(Opening(spot, across));
        var (aimLocal, aimModel) = Aimed(spot);
        var aimPoints = Points(aimLocal, aimModel);
        var crossing = Nearest(aimPoints, spot).Arc;
        var bone = Math.Min((int)(crossing / .025f), Shaft.Length - 1);
        var crossingOff = Angle(Direction(aimPoints, bone), across);
        check(Shaft.All(b => acrossLocal[b] == aimLocal[b] && acrossModel[b] == aimModel[b]) && Degrees(aimLocal[ShaftA].Rotation, Quaternion.Identity) > 1,
            $"penetration: a canal 120° off the shaft leaves it where the curl put it ({crossingOff:F1}° off where it crosses)");
    }

    private static void OnlyShaft(Action<bool, string> check)
    {
        var skeleton = Giver();
        var rest = Rest(skeleton);
        var restModel = MotionEvaluator.ModelSpace(skeleton, rest);
        var (local, model) = Given(Opening(Spot(.09f), Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -40))));
        var after = MotionEvaluator.ModelSpace(skeleton, local);
        check(Enumerable.Range(0, rest.Length).Where(b => !Shaft.Contains(b)).All(b => local[b] == rest[b] && model[b] == restModel[b]) &&
              Enumerable.Range(0, rest.Length).All(b => model[b] == after[b]) &&
              Shaft.All(b => local[b].Position == rest[b].Position) && Degrees(local[ShaftA].Rotation, rest[ShaftA].Rotation) > 1,
            "penetration: only the shaft turns, and model space keeps in step");
    }

    private static void Weight(Action<bool, string> check)
    {
        var rest = Rest(Giver());
        var opening = Opening(Spot(.09f), Vector3.Transform(Vector3.UnitZ, Q(Vector3.UnitX, -40)));
        var (full, _) = Given(opening);
        var (half, halfModel) = Given(opening, .5f);
        var worst = Shaft.Max(b => Degrees(half[b].Rotation, MotionEvaluator.Slerp(rest[b].Rotation, full[b].Rotation, .5f)));
        var halfAfter = MotionEvaluator.ModelSpace(Giver(), half);
        check(worst < .01f && Enumerable.Range(0, rest.Length).All(b => halfModel[b] == halfAfter[b]) && Degrees(half[ShaftA].Rotation, rest[ShaftA].Rotation) > .5f,
            $"penetration: half the weight turns each shaft bone half way ({worst:F4}° off)");
        var (none, noneModel) = Given(opening, 0);
        var restModel = MotionEvaluator.ModelSpace(Giver(), rest);
        check(Enumerable.Range(0, rest.Length).All(b => none[b] == rest[b] && noneModel[b] == restModel[b]), "penetration: no weight leaves the pose as it was");
    }

    private static void Degenerate(Action<bool, string> check)
    {
        var canal = Vector3.UnitZ;
        var one = Given(Opening(Spot(.04f), canal), shaft: [ShaftA]);
        var onTop = Given(Opening(Top, canal));
        var behind = Given(Opening(Top + new Vector3(0, .01f, -.05f), canal));
        check(Finite(one.Local) && Finite(one.Model) && Finite(onTop.Local) && Finite(onTop.Model) && Finite(behind.Local) && Finite(behind.Model),
            "penetration: a one-bone shaft, an opening on the top joint or behind it stay finite");
        var rest = Rest(Giver());
        var restModel = MotionEvaluator.ModelSpace(Giver(), rest);
        var nan = Given(Opening(new Vector3(float.NaN, 0, 0), canal));
        var nanTurn = Given(new MotionTransform(Spot(.09f), new Quaternion(float.NaN, 0, 0, 1), Vector3.One));
        check(new[] { nan, nanTurn }.All(pose => Enumerable.Range(0, rest.Length).All(b => pose.Local[b] == rest[b] && pose.Model[b] == restModel[b])),
            "penetration: an opening with a NaN leaves the pose as it was");

        // A first shaft bone of no length: the next one says which way the shaft points, so it still aims.
        var giver = Giver();
        var stub = giver with { Bones = giver.Bones.SetItem(ShaftA + 1, giver.Bones[ShaftA + 1] with { Reference = T(Vector3.Zero) }) };
        var stubLocal = Rest(stub);
        var stubModel = MotionEvaluator.ModelSpace(stub, stubLocal);
        PenetrationSolver.Aim(stub, stubLocal, stubModel, Shaft, Spot(.09f));
        var stubPoints = new Vector3[Shaft.Length + 1];
        PenetrationSolver.Points(stub, stubLocal, stubModel, Shaft, stubPoints);
        var stubMiss = Nearest(stubPoints, Spot(.09f)).Miss;
        check(stubMiss < 1e-3f, $"penetration: a first shaft bone of no length still aims through the opening ({stubMiss * 1000:F3} mm off)");
    }

    private static void Depths(Action<bool, string> check)
    {
        var inward = Vector3.UnitZ;
        Vector3[] Line(float tip, Vector3 offset) => [.. Enumerable.Range(0, 7).Select(k => offset + inward * (tip - .15f + .025f * k))];
        check(PenetrationSolver.Depth(Line(-.01f, Vector3.Zero), Vector3.Zero, inward) == 0, "penetration depth: a tip short of the opening is 0");
        var deep = PenetrationSolver.Depth(Line(.03f, Vector3.Zero), Vector3.Zero, inward);
        check(MathF.Abs(deep - .03f) <= 1e-4f, $"penetration depth: a shaft 3 cm in along the canal is 3 cm deep ({deep * 100:F4} cm)");
        check(PenetrationSolver.Depth(Line(.03f, new Vector3(.04f, 0, 0)), Vector3.Zero, inward) == 0, "penetration depth: 4 cm off to the side is 0");
        // A shaft whose top is already in: its top is the crossing, so one leading out through the opening counts, one off the axis doesn't.
        var outward = Line(.03f, Vector3.Zero).Reverse().ToArray();
        var outwardOff = Line(.03f, new Vector3(.04f, 0, 0)).Reverse().ToArray();
        var outDepth = PenetrationSolver.Depth(outward, Vector3.Zero, inward);
        check(MathF.Abs(outDepth - .03f) <= 1e-4f && PenetrationSolver.Depth(outwardOff, Vector3.Zero, inward) == 0,
            $"penetration depth: a shaft crossing from inside to outside counts from its top on the axis, not off it ({outDepth * 100:F4} cm)");
        var edge = PenetrationSolver.Depth(Line(.03f, new Vector3(.03f, 0, 0)), Vector3.Zero, inward);
        check(edge > 0 && edge < .03f, $"penetration depth: crossing past the opening's radius eases it out ({edge * 100:F4} cm)");

        // Full insertion: the top passing the opening's plane changes the depth smoothly.
        Vector3[] shaft = [.. Enumerable.Range(0, 7).Select(k => new Vector3(0, 0, .025f * k))];
        var before = PenetrationSolver.Depth(shaft, new Vector3(0, 0, .0001f), inward);
        var past = PenetrationSolver.Depth(shaft, new Vector3(0, 0, -.0001f), inward);
        check(MathF.Abs(before - past) < 1e-3f && before > .14f,
            $"penetration depth: the top passing the opening's plane changes it smoothly ({before * 100:F3} cm, then {past * 100:F3} cm)");
        Vector3[] aside = [.. shaft.Select(p => p + new Vector3(.04f, 0, .001f))];
        check(PenetrationSolver.Depth(aside, Vector3.Zero, inward) == 0, "penetration depth: a top 1 mm in but 4 cm off the canal's axis is 0");

        // In 10 cm from the opening, back out, then in through it: the second entry counts.
        Vector3[] twice = [new(.1f, 0, -.01f), new(.1f, 0, .01f), new(.05f, 0, -.01f), new(0, 0, -.01f), new(0, 0, .03f)];
        var second = PenetrationSolver.Depth(twice, Vector3.Zero, inward);
        check(MathF.Abs(second - .03f) <= 1e-4f, $"penetration depth: an entry beside the opening is passed over for the one through it ({second * 100:F4} cm)");
        // A first entry 1 cm deep at the opening's edge, then one 3 cm deep through it: the first easing out doesn't make the depth jump.
        Vector3[] Edged(float aside) => [new(aside, 0, -.01f), new(aside, 0, .01f), new(aside / 2, 0, -.01f), new(0, 0, -.01f), new(0, 0, .03f)];
        var within = PenetrationSolver.Depth(Edged(.0349f), Vector3.Zero, inward);
        var beyond = PenetrationSolver.Depth(Edged(.0351f), Vector3.Zero, inward);
        check(MathF.Abs(within - beyond) < 1e-3f,
            $"penetration depth: a first entry easing out past the opening's edge doesn't make the depth jump ({within * 100:F4} cm, then {beyond * 100:F4} cm)");
        // In 1 cm through the opening, back out, then 5 cm in 10 cm off it: the far stretch belongs to an entry that doesn't count.
        Vector3[] apart = [new(0, 0, -.01f), new(0, 0, .01f), new(.05f, 0, -.01f), new(.1f, 0, -.01f), new(.1f, 0, .05f)];
        var near = PenetrationSolver.Depth(apart, Vector3.Zero, inward);
        check(MathF.Abs(near - .01f) <= 1e-4f, $"penetration depth: an entry counts only up to where the shaft comes back out ({near * 100:F4} cm)");
    }

    private static void Spread(Action<bool, string> check)
    {
        var skeleton = Receiver();
        var index = MotionEvaluator.Index(skeleton);
        // A straight shaft along the canal, its tip `depth` past the opening.
        Vector3[] Entering(MotionTransform[] model, int opening, float depth)
        {
            var at = model[opening].Position;
            var inward = PenetrationSolver.Inward(model[opening]);
            return [.. Enumerable.Range(0, 7).Select(k => at + inward * (depth - .15f + .025f * k))];
        }
        // With `back`, the opening bone goes the way it gives for the opening.
        (MotionTransform[] Local, MotionTransform[] Model, MotionTransform[] Before) Received(int opening, int l, int r, float depth, Quaternion? hips = null,
            Func<MotionTransform, Vector3>? back = null)
        {
            var local = Rest(skeleton);
            if (hips is { } turn)
                local[Kosi] = local[Kosi] with { Rotation = turn };
            var model = MotionEvaluator.ModelSpace(skeleton, local);
            var before = (MotionTransform[])model.Clone();
            PenetrationSolver.Receive(skeleton, local, model, opening, l, r, PenetrationSolver.Left(skeleton, index, model), Entering(model, opening, depth), .015f, 1,
                back: back?.Invoke(model[opening]));
            return (local, model, before);
        }
        var rest = Rest(skeleton);

        var shut = Received(Omanko, InshinL, InshinR, 0);
        check(Enumerable.Range(0, rest.Length).All(b => shut.Local[b] == rest[b] && shut.Model[b] == shut.Before[b]), "penetration spread: no depth leaves the side bones");

        var opened = Received(Omanko, InshinL, InshinR, .01f, back: PenetrationSolver.Backward);
        var moveL = opened.Model[InshinL].Position - opened.Before[InshinL].Position;
        var moveR = opened.Model[InshinR].Position - opened.Before[InshinR].Position;
        check(MathF.Abs(moveL.Length() - .0075f) < 1e-5f && MathF.Abs(moveR.Length() - .0075f) < 1e-5f && Vector3.Dot(Vector3.Normalize(moveL), Vector3.Normalize(moveR)) < -.9999f &&
              MathF.Abs(Vector3.Dot(Vector3.Normalize(moveL), FrontCanal)) < 1e-4f && MathF.Abs(Vector3.Dot(Vector3.Normalize(moveR), FrontCanal)) < 1e-4f &&
              Vector3.Dot(moveL, Vector3.UnitX) > 0,
            $"penetration spread: 1 cm in opens each side half of 1.5 cm, apart and across the canal ({moveL.Length() * 100:F4} cm, {moveR.Length() * 100:F4} cm)");
        // The front opening goes back along the skin (its -Y), so the skin between the sides makes a hole; the sides here hang under it
        // and still only part.
        var pull = opened.Model[Omanko].Position - opened.Before[Omanko].Position;
        var toBack = PenetrationSolver.Backward(opened.Before[Omanko]);
        check(PenetrationSolver.PullShare == .75f && Vector3.Distance(pull, toBack * .005625f) < 1e-5f && MathF.Abs(Vector3.Dot(toBack, FrontCanal)) < 1e-5f &&
              Vector3.Distance(toBack, Vector3.Transform(-Vector3.UnitY, opened.Before[Omanko].Rotation)) < 1e-6f,
            $"penetration spread: 1 cm in takes the front opening back along its -Y, across the canal, 0.75 of each side's move ({pull.Length() * 100:F4} cm)");
        // No way back, or one of no length: in along the canal.
        var noBack = Received(Omanko, InshinL, InshinR, .01f);
        var noLength = Received(Omanko, InshinL, InshinR, .01f, back: _ => Vector3.Zero);
        check(Vector3.Distance(noBack.Model[Omanko].Position - noBack.Before[Omanko].Position, FrontCanal * .005625f) < 1e-5f &&
              Vector3.Distance(noLength.Model[Omanko].Position - noLength.Before[Omanko].Position, FrontCanal * .005625f) < 1e-5f &&
              Vector3.Distance(noBack.Model[InshinL].Position, opened.Model[InshinL].Position) < 1e-6f,
            "penetration spread: without a way back the opening goes in along the canal, the sides as they do with one");
        check(Enumerable.Range(0, rest.Length).Where(b => b is not (Omanko or InshinL or InshinR)).All(b => opened.Local[b] == rest[b]) &&
              Enumerable.Range(0, rest.Length).All(b => Vector3.Distance(opened.Model[b].Position, MotionEvaluator.ModelSpace(skeleton, opened.Local)[b].Position) < 1e-7f),
            "penetration spread: only the opening and its two side bones move");

        var full = Received(Omanko, InshinL, InshinR, .03f, back: PenetrationSolver.Backward);
        var fullL = Vector3.Distance(full.Model[InshinL].Position, full.Before[InshinL].Position);
        var fullR = Vector3.Distance(full.Model[InshinR].Position, full.Before[InshinR].Position);
        var fullPull = Vector3.Distance(full.Model[Omanko].Position, full.Before[Omanko].Position);
        check(MathF.Abs(fullL - .015f) < 1e-5f && MathF.Abs(fullR - .015f) < 1e-5f && MathF.Abs(fullPull - .01125f) < 1e-5f,
            $"penetration spread: 3 cm in opens each side the whole 1.5 cm and takes the opening 1.125 cm back ({fullL * 100:F4} cm, {fullPull * 100:F4} cm)");

        foreach (var turned in new[] { false, true })
        {
            var hips = turned ? Q(Vector3.UnitY, 90) : Quaternion.Identity;
            var left = Vector3.Transform(Vector3.UnitX, hips);
            var model = MotionEvaluator.ModelSpace(skeleton, turned ? [.. rest.Select((t, b) => b == Kosi ? t with { Rotation = hips } : t)] : rest);
            var onAxis = Received(Koumon, KoumonL, KoumonR, .03f, hips);
            var l = onAxis.Model[KoumonL].Position - onAxis.Before[KoumonL].Position;
            var r = onAxis.Model[KoumonR].Position - onAxis.Before[KoumonR].Position;
            check(Vector3.Distance(PenetrationSolver.Left(skeleton, index, model), left) < 1e-5f && Vector3.Distance(l, left * .015f) < 1e-5f &&
                  Vector3.Distance(r, -left * .015f) < 1e-5f &&
                  Vector3.Distance(onAxis.Model[Koumon].Position - onAxis.Before[Koumon].Position, PenetrationSolver.Inward(onAxis.Before[Koumon]) * .01125f) < 1e-5f,
                $"penetration spread: side bones on the canal's axis go to the body's left and right as the opening goes in{(turned ? ", the hips turned 90°" : "")}");
        }

        // A skeleton with its left thigh on -X: the body's left is -X.
        SkeletonDescription mirrored = new("mirrored", "mirrored-fingerprint",
        [
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
            new("j_kosi", Hara, 0, T(Vector3.Zero)),
            new("j_asi_a_l", Kosi, 0, T(new Vector3(-.1f, -.1f, 0))),
            new("j_asi_a_r", Kosi, 0, T(new Vector3(.1f, -.1f, 0))),
        ], [], [], []);
        var mirroredLeft = PenetrationSolver.Left(mirrored, MotionEvaluator.Index(mirrored), MotionEvaluator.ModelSpace(mirrored, Rest(mirrored)));
        check(Vector3.Distance(mirroredLeft, -Vector3.UnitX) < 1e-6f, "penetration spread: a left thigh on -X puts the body's left on -X");
    }

    private static MotionTransform[] Rest(SkeletonDescription skeleton) => [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static bool Finite(MotionTransform[] pose) => pose.All(t =>
        float.IsFinite(t.Position.X) && float.IsFinite(t.Position.Y) && float.IsFinite(t.Position.Z) &&
        float.IsFinite(t.Rotation.X) && float.IsFinite(t.Rotation.Y) && float.IsFinite(t.Rotation.Z) && float.IsFinite(t.Rotation.W));

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);
}
