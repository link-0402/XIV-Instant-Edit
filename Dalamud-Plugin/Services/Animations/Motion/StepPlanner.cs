using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>Which foot a natural transition moves first. Saved in journals as a number, so new values only ever go at the end.</summary>
internal enum FirstStep : byte { Auto, Left, Right }

/// <summary>
/// Turns a transition between two standing poses into steps: when each foot swings and where to, the hips going over the standing foot, the
/// legs bent to reach. One foot stays on the floor while the other swings; a long way takes three steps. Both orders and wider swings are
/// solved for real and the one whose legs cross least wins. Pure.
/// </summary>
internal static class StepPlanner
{
    /// <summary>The fewest timeline frames one, two and three steps need.</summary>
    private const int OneStep = 10, TwoSteps = 12, ThreeSteps = 26;

    /// <summary>A swing lasts no longer than this many timeline frames.</summary>
    private const float LongestSwing = 20;

    /// <summary>A foot that goes farther, in metres on a leg 0.86 m long, or turns farther, in radians, than this takes two steps.</summary>
    private const float LongStep = .6f, LongTurn = 1.75f;

    /// <summary>One swing of a foot, over a share of the transition.</summary>
    private sealed record Swing(float Start, float End, MotionTransform From, MotionTransform To, float Lift, Vector3 Bow);

    private sealed class Foot
    {
        public required int Leg;
        public required MotionTransform A, B;
        public required Vector3 SpeedA, SpeedB;
        public required bool DownA, DownB;
        public required float Distance, Turn;
        public Swing[] Swings = [];
        public MotionTransform[] Path = [];
        public float[] Up = [];

        /// <summary>Whether the foot has to be lifted to get there: a shift under 2 cm glides.</summary>
        public required bool Moves;
    }

    /// <summary>How the steps go: which foot first, how many, whether the other order could be chosen, and the fewest frames they need.</summary>
    public readonly record struct Steps(bool LeftFirst, int Count, bool Choice, int Shortest);

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Z);

    /// <summary>
    /// The transition <paramref name="start"/> (both ends right, no steps yet) as steps, <paramref name="before"/> and <paramref name="after"/>
    /// being the poses a sample outside it (model space); null with too few frames.
    /// </summary>
    public static (TransitionWork? Work, Steps Steps) Solve(TransitionWork start, MotionTransform[] before, MotionTransform[] after, FirstStep first,
        CancellationToken token)
    {
        var body = start.Body;
        var n = start.Last;
        Foot[] feet = [Read(start, before, after, 0), Read(start, before, after, 1)];
        var turn = HipsTurn(start);
        var moving = feet.Count(foot => foot.Moves);
        var far = moving == 2 && feet.Any(foot => foot.Distance > LongStep * body.Scale || Math.Abs(turn[n]) > LongTurn);
        // A foot in the air lands before the other leaves the floor, and one that ends in the air leaves it last: no choice then.
        int? forced = moving == 2 && feet[0].DownA != feet[1].DownA ? feet[0].DownA ? 1 : 0
            : moving == 2 && feet[0].DownB != feet[1].DownB ? feet[0].DownB ? 0 : 1 : null;
        if (forced != null)
            far = false;
        var shortest = moving == 0 ? 0 : moving == 1 ? OneStep : TwoSteps;
        // Three steps only with the time for them: two long ones otherwise.
        far &= start.Frames >= ThreeSteps;
        var count = far ? 3 : moving;
        var liked = moving == 2 ? forced ?? Better(start, feet) : feet[0].Moves ? 0 : 1;
        if (start.Frames < shortest)
            return (null, new Steps(liked == 0, count, false, shortest));

        var choice = moving == 2 && forced == null;
        int[] orders = choice && first != FirstStep.Auto ? [first == FirstStep.Left ? 0 : 1] : choice ? [liked, 1 - liked] : [liked];
        (TransitionWork Work, int First)? best = null;
        var least = float.MaxValue;
        foreach (var bow in moving == 0 ? [0f] : new[] { 0, .05f, .1f, .15f })
            foreach (var order in orders)
            {
                token.ThrowIfCancellationRequested();
                var work = start.Copy();
                Schedule(feet, order, far, work, turn, bow * body.Scale);
                foreach (var foot in feet)
                    Travel(foot, work, turn);
                MovePelvis(work, feet);
                for (var k = 1; k < n; k++)
                    foreach (var foot in feet)
                        work.SetFoot(k, foot.Leg, foot.Path[k]);
                var (worst, mean) = TransitionGround.LegsCross(work);
                var cost = (worst + mean) / body.Scale + bow * .1f + (order == orders[0] ? 0 : .002f);
                if (cost < least)
                    (least, best) = (cost, (work, order));
                if (least < .004f)
                    goto done;
            }
        done:
        return (best!.Value.Work, new Steps(best.Value.First == 0, count, choice, shortest));
    }

    private static Foot Read(TransitionWork work, MotionTransform[] before, MotionTransform[] after, int leg)
    {
        var body = work.Body;
        var bone = body.Legs[leg].Bone;
        MotionTransform a = work.Model[0][bone], b = work.Model[^1][bone];
        var distance = Vector2.Distance(Flat(body.Middle(a, leg)), Flat(body.Middle(b, leg)));
        var turn = MotionCutter.Log(b.Rotation * Quaternion.Conjugate(a.Rotation)).Length();
        return new Foot
        {
            Leg = leg, A = a, B = b, SpeedA = a.Position - before[bone].Position, SpeedB = after[bone].Position - b.Position,
            DownA = body.Low(a, leg) < .035f * body.Scale, DownB = body.Low(b, leg) < .035f * body.Scale,
            Distance = distance, Turn = turn, Moves = distance >= .02f * body.Scale || turn >= .12f,
        };
    }

    /// <summary>How far the hips have turned about the way up at each sample, in radians, whole turns kept.</summary>
    private static float[] HipsTurn(TransitionWork work)
    {
        var turn = new float[work.Last + 1];
        for (var k = 1; k < turn.Length; k++)
            turn[k] = turn[k - 1] + MathF.IEEERemainder(work.Body.Facing(work.Model[k]) - work.Body.Facing(work.Model[k - 1]), 2 * MathF.PI);
        return turn;
    }

    /// <summary>The foot better moved first: the order that keeps the feet apart and the stance between the steps narrow, then the foot carrying less.</summary>
    private static int Better(TransitionWork work, Foot[] feet)
    {
        var apart = .12f * work.Body.Scale;
        float Cost(Foot one, Foot two)
        {
            var stance = Vector2.Distance(Flat(one.B.Position), Flat(two.A.Position));
            var cross = 0f;
            for (var i = 1; i < 8; i++)
            {
                cross = Math.Max(cross, apart - Vector2.Distance(Vector2.Lerp(Flat(one.A.Position), Flat(one.B.Position), i / 8f), Flat(two.A.Position)));
                cross = Math.Max(cross, apart - Vector2.Distance(Vector2.Lerp(Flat(two.A.Position), Flat(two.B.Position), i / 8f), Flat(one.B.Position)));
            }
            var hip = Flat(work.Model[0][work.Body.Hips].Position);
            return stance + 4 * cross + .5f * (Vector2.Distance(hip, Flat(two.A.Position)) - Vector2.Distance(hip, Flat(one.A.Position)));
        }
        return Cost(feet[0], feet[1]) <= Cost(feet[1], feet[0]) ? 0 : 1;
    }

    /// <summary>When and where each foot swings, foot <paramref name="first"/> first.</summary>
    private static void Schedule(Foot[] feet, int first, bool far, TransitionWork work, float[] turn, float bow)
    {
        var frames = work.Frames;
        const float edge = .04f;
        float Share(float wanted, float least, float most) => Math.Min(Math.Clamp(wanted / frames, least, most), Math.Max(LongestSwing / frames, .2f));
        var (one, two) = (feet[first], feet[1 - first]);
        foreach (var foot in feet)
            foot.Swings = [SwingOf(foot, 0, 1, foot.A, foot.B, 0, default)];
        if (!one.Moves || !two.Moves)
        {
            var mover = one.Moves ? one : two;
            if (!mover.Moves)
                return;
            var share = Share(14, .55f, .9f);
            mover.Swings = [Moved(mover, mover == one ? two : one, (1 - share) / 2, (1 + share) / 2, mover.A, mover.B, true)];
            return;
        }
        if (far)
        {
            // Half the way with the first foot, all of it with the second, then the first beside it.
            var third = Share(12, .3f, .36f);
            var half = Halfway(one, work, turn);
            var (early, late) = (Math.Max(edge, .22f - third / 2), Math.Min(1 - edge, .78f + third / 2));
            one.Swings = [Moved(one, two, early, early + third, one.A, half, true), Moved(one, two, late - third, late, half, one.B, false)];
            two.Swings = [Moved(two, one, .5f - third / 2, .5f + third / 2, two.A, two.B, true)];
            return;
        }
        var each = Share(12, .45f, .72f);
        var start = Math.Max(edge, .3f - each / 2);
        one.Swings = [Moved(one, two, start, start + each, one.A, one.B, true)];
        two.Swings = [Moved(two, one, 1 - start - each, 1 - start, two.A, two.B, false)];

        Swing Moved(Foot foot, Foot stand, float from, float to, MotionTransform a, MotionTransform b, bool standsAtStart)
        {
            if (a == foot.A && !foot.DownA)
                from = 0;
            if (b == foot.B && !foot.DownB)
                to = 1;
            var way = Vector2.Distance(Flat(a.Position), Flat(b.Position)) / work.Body.Scale;
            var lift = Math.Min(.12f, .018f + .11f * way + .015f * Math.Min(foot.Turn, 2)) * work.Body.Scale;
            // A foot has no time to go high in a short swing.
            lift *= Math.Min(1, (to - from) * frames / 9);
            var beside = far && foot == two ? Halfway(one, work, turn).Position : standsAtStart ? stand.A.Position : stand.B.Position;
            return SwingOf(foot, from, to, a, b, lift, Around(a.Position, b.Position, beside, work.Body.Scale, bow));
        }
    }

    private static Swing SwingOf(Foot foot, float from, float to, MotionTransform a, MotionTransform b, float lift, Vector3 bow) => new(from, to, a, b, lift, bow);

    /// <summary>Where the foot stands after the first half of a long way: on the floor, between both ends.</summary>
    private static MotionTransform Halfway(Foot foot, TransitionWork work, float[] turn)
    {
        var rotation = Turned(foot.A.Rotation, foot.B.Rotation, turn[^1], .5f);
        var half = new MotionTransform(Vector3.Lerp(foot.A.Position, foot.B.Position, .5f), rotation, Vector3.One);
        var low = Math.Max(0, (work.Body.Low(foot.A, foot.Leg) + work.Body.Low(foot.B, foot.Leg)) / 2);
        return half with { Position = half.Position + new Vector3(0, low - work.Body.Low(half, foot.Leg), 0) };
    }

    /// <summary>The way from one foot's turn to another while the hips turn by <paramref name="hips"/> radians: the feet go round the same way as the hips.</summary>
    private static Quaternion Turned(Quaternion a, Quaternion b, float hips, float t)
    {
        var back = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -hips) * b;
        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, hips * t) * Quaternion.Slerp(a, MotionEvaluator.Align(back, a), t));
    }

    /// <summary>How far a swing bows sideways at its middle: out of the standing foot's way, and <paramref name="wider"/> besides.</summary>
    private static Vector3 Around(Vector3 from, Vector3 to, Vector3 stand, float scale, float wider)
    {
        Vector2 a = Flat(from), b = Flat(to), s = Flat(stand), way = b - a;
        if (way.Length() <= .02f * scale)
            return default;
        var t = Math.Clamp(Vector2.Dot(s - a, way) / way.LengthSquared(), 0, 1);
        var side = a + way * t - s;
        var gap = side.Length();
        if (gap < .005f)
            side = new Vector2(-way.Y, way.X);
        // Fades in and out along the way, so a foot that only starts or lands near the other goes straight.
        var near = Math.Max(0, .14f * scale - gap) * Math.Clamp(Math.Min(t, 1 - t) / .15f, 0, 1);
        side = Vector2.Normalize(side) * (near + wider);
        return new Vector3(side.X, 0, side.Y);
    }

    /// <summary>The foot's place at every sample.</summary>
    private static void Travel(Foot foot, TransitionWork work, float[] turn)
    {
        var body = work.Body;
        var n = work.Last;
        foot.Path = new MotionTransform[n + 1];
        foot.Up = new float[n + 1];
        var free = !foot.DownA && !foot.DownB;
        var sole = body.Soles[foot.Leg];
        var carry = Math.Min(5f * work.Rate, n / 3f);
        var floor = Math.Min(0, Math.Min(body.Low(foot.A, foot.Leg), body.Low(foot.B, foot.Leg)));
        for (var k = 0; k <= n; k++)
        {
            var u = (float)k / n;
            var swing = foot.Swings.LastOrDefault(s => s.Start <= u) ?? foot.Swings[0];
            var t = Math.Clamp((u - swing.Start) / (swing.End - swing.Start), 0, 1);
            foot.Up[k] = swing.Lift > 0 ? TransitionGround.Bump(t) : 0;
            // On the ground a foot peels off and lands before it stops: it travels in the middle of its swing only.
            var r = TransitionGround.Ease(free ? t : (t - .1f) / .8f);
            var from = swing.From.Position + (swing == foot.Swings[0] ? foot.SpeedA * NaturalFill.Coast(k, carry) : default);
            var to = swing.To.Position - (swing == foot.Swings[^1] ? foot.SpeedB * NaturalFill.Coast(n - k, carry) : default);
            var place = Vector3.Lerp(from, to, r) + swing.Bow * foot.Up[k];
            var share = foot.Swings.Length > 1 ? .5f : 1;
            var rotation = Turned(swing.From.Rotation, swing.To.Rotation, turn[n] * share, r);
            if (!free && swing.Lift > 0)
            {
                // Heel off first and toes up before landing, about the foot's own side axis, rolling over the ball.
                var along = Vector3.Transform(sole.Ball - sole.Heel, rotation) with { Y = 0 };
                if (along.Length() > .01f * body.Scale)
                {
                    var pitch = (22 * TransitionGround.Bump(t / .7f) - 9 * TransitionGround.Bump((t - .5f) / .5f)) * (MathF.PI / 180) * Math.Min(1, swing.Lift / (.07f * body.Scale));
                    var rolled = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitY, along)), pitch) * rotation);
                    place += Vector3.Transform(sole.Ball, rotation) - Vector3.Transform(sole.Ball, rolled);
                    rotation = rolled;
                }
            }
            var path = new MotionTransform(place, rotation, Vector3.One);
            if (k > 0 && k < n)
            {
                var low = body.Low(path, foot.Leg);
                // A foot coasting out of or into the motion doesn't coast through the floor.
                float Clear(MotionTransform stands, Vector3 coasted) => Math.Max(body.Low(stands with { Position = coasted }, foot.Leg), Math.Min(0, body.Low(stands, foot.Leg)));
                var (a, b) = (Clear(swing.From, from), Clear(swing.To, to));
                var clear = a + (b - a) * r + swing.Lift * TransitionGround.Bump(t);
                if (free ? low < floor : foot.DownA && foot.DownB || low < clear)
                    path = path with { Position = place + new Vector3(0, (free ? floor : clear) - low, 0) };
            }
            foot.Path[k] = path;
        }
    }

    /// <summary>Moves the hips over the standing foot while the other swings, then down as far as the legs need to reach their feet.</summary>
    private static void MovePelvis(TransitionWork work, Foot[] feet)
    {
        var body = work.Body;
        var n = work.Last;
        var most = .10f * body.Scale;
        var shift = new Vector3[n + 1];
        for (var k = 1; k < n; k++)
        {
            var move = Vector2.Zero;
            // A little ahead of the lift: the weight goes over first.
            var ahead = Math.Min(n, k + Math.Max(1, Math.Min(n / 12, 3 * work.Rate)));
            foreach (var foot in feet)
            {
                var stand = feet[1 - foot.Leg];
                var to = (Flat(stand.Path[k].Position) - Flat(work.Model[k][body.Hips].Position)) * .45f;
                move += to * (foot.Up[ahead] * (1 - stand.Up[ahead]) * Math.Min(1, most / Math.Max(to.Length(), 1e-4f)));
            }
            shift[k] = new Vector3(move.X, 0, move.Y) * TransitionGround.Ease(4f * Math.Min(k, n - k) / n);
        }
        TransitionGround.Smooth(shift, Math.Max(1, n / 10));

        var dip = new float[n + 1];
        for (var k = 1; k < n; k++)
            foreach (var foot in feet)
            {
                var chain = body.Legs[foot.Leg].Chain;
                float Straight(MotionTransform[] pose) => Vector3.Distance(pose[chain.Root].Position, pose[chain.End].Position) / Length(pose);
                float Length(MotionTransform[] pose) => Vector3.Distance(pose[chain.Root].Position, pose[chain.Mid].Position) + Vector3.Distance(pose[chain.Mid].Position, pose[chain.End].Position);
                // As straight as the nearer end has the leg, easing to the usual limit over a few frames, or the knee pops there.
                float Limit(int away, MotionTransform[] pose) => (1 - TransitionGround.Ease(away / (8f * work.Rate))) * (Math.Max(.985f, Straight(pose)) - .985f);
                var reach = Math.Min(.9995f, .985f + Limit(k, work.Model[0]) + Limit(n - k, work.Model[n])) * Length(work.Model[k]);
                var root = work.Model[k][chain.Root].Position + shift[k];
                var aim = foot.Path[k].Position;
                var across = Vector2.DistanceSquared(Flat(root), Flat(aim));
                dip[k] = Math.Max(dip[k], root.Y - aim.Y - MathF.Sqrt(Math.Max(0, reach * reach - across)));
            }
        var down = TransitionGround.Widened(dip, Math.Max(1, n / 8));
        for (var k = 1; k < n; k++)
            work.MoveBody(k, shift[k] - new Vector3(0, Math.Min(down[k], .35f * body.Scale) * work.Inside(k, 8), 0));
    }
}
