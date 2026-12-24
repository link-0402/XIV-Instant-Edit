using System.Numerics;

namespace InstantEdit.Services.Physics;

/// <summary>
/// What a chain's tip hangs on, in the skeleton's rest pose: model space in metres from the bone's head, +Y up and +Z forward.
/// <paramref name="Rest"/> is where the animation puts the tip, <paramref name="Axis"/> the middle of the swing cone (zero without one),
/// <paramref name="Targets"/> where its springs pull it, <paramref name="Main"/> the strongest of those (-1 without one) and
/// <paramref name="Gravity"/> the area's.
/// </summary>
internal sealed record PhysicsTipShape(Vector3 Rest, Vector3 Axis, Vector3[] Targets, int Main, Vector3 Gravity, int Loops)
{
    public float Length { get; } = Rest.Length();
}

/// <summary>
/// The settings that decide how a tip hangs and moves: <paramref name="Springs"/> are the strengths of the shape's targets,
/// <paramref name="Lift"/> how far the main spring's target moved up, in metres, <paramref name="Swing"/> is in radians and
/// <paramref name="MaxSpeed"/> in metres a second.
/// </summary>
internal sealed record PhysicsTipSettings(float Weight, float Settle, float Follow, float[] Springs, float Lift, float Swing, float MaxSpeed)
{
    public bool Same(PhysicsTipSettings other)
        => Weight == other.Weight && Settle == other.Settle && Follow == other.Follow && Lift == other.Lift && Swing == other.Swing &&
           MaxSpeed == other.MaxSpeed && Springs.AsSpan().SequenceEqual(other.Springs);
}

/// <summary> A made-up motion that stands in for the game's animations. </summary>
internal enum PhysicsStandIn
{
    Still,
    Walk,
    Run,
}

/// <summary>
/// One bone's tip moved the way the game's solver moves it, a 1/60 second at a time: speed left over, gravity, then each pass its
/// springs, Follow pose, the swing cone and the bone's length. Other points, ties and collisions aren't in it. Checked against
/// recordings of the game (vault, "PHYB File Format").
/// </summary>
internal static class PhysicsTipMotion
{
    public const float Step = 1f / 60;

    private const int Frames = 300;
    // What the start of a motion still shows of the tip's first place isn't measured.
    private const int Settling = Frames / 5;

    private static readonly (Vector3 Shift, Quaternion Turn)[][] Tables = [Table(PhysicsStandIn.Walk), Table(PhysicsStandIn.Run)];

    /// <summary>
    /// Where a made-up walk or run has the body after <paramref name="seconds"/>: how far it moved, in metres, and turned, in radians,
    /// per axis. The body dips at every step and sways and turns with every second one; step rates and sizes are those recorded from the
    /// game's walk and run.
    /// </summary>
    public static (Vector3 Shift, Vector3 Turn) Body(PhysicsStandIn motion, float seconds)
    {
        if (motion == PhysicsStandIn.Still)
            return default;
        var run = motion == PhysicsStandIn.Run;
        var move = run ? new Vector3(0.0256f, 0.031f, 0.0193f) : new Vector3(0.0095f, 0.0229f, 0.0202f);
        var turn = (run ? new Vector3(3, 10.4f, 6.6f) : new Vector3(1.7f, 7.7f, 4.4f)) * (MathF.PI / 180);
        var step = MathF.Tau * (run ? 3f : 1.72f) * seconds;
        var stride = step / 2;
        return (new Vector3(MathF.Sin(stride), MathF.Sin(step), MathF.Cos(step)) * move,
            new Vector3(MathF.Sin(step + 0.8f), MathF.Sin(stride), MathF.Cos(stride)) * turn);
    }

    /// <summary> The turn of small angles about each axis. </summary>
    public static Quaternion Turned(Vector3 radians) => Quaternion.Normalize(new Quaternion(radians / 2, 1));

    private static (Vector3, Quaternion)[] Table(PhysicsStandIn motion)
        => Enumerable.Range(0, Frames).Select(i => Body(motion, i * Step)).Select(body => (body.Shift, Turned(body.Turn))).ToArray();

    /// <summary> The share of the way back the tip is pulled each step, by its springs and Follow pose together. </summary>
    public static float Pull(PhysicsTipSettings settings, int loops)
    {
        var left = 1 - MathF.Min(settings.Follow, 1);
        foreach (var spring in settings.Springs)
            left *= 1 - MathF.Min(spring, 1);
        return 1 - MathF.Pow(left, loops);
    }

    /// <summary>
    /// Where the tip comes to rest while the body stands still, as a direction from the bone's head. Every pull counts by the share of it
    /// that is left after the pulls that follow it; gravity counts by what all of them leave.
    /// </summary>
    public static Vector3 Hang(PhysicsTipShape shape, PhysicsTipSettings settings)
    {
        var left = 1f;
        var sum = Vector3.Zero;
        var follow = MathF.Min(settings.Follow, 1);
        for (var loop = 0; loop < shape.Loops; loop++)
        {
            sum += shape.Rest * (left * follow);
            left *= 1 - follow;
            for (var k = settings.Springs.Length - 1; k >= 0; k--)
            {
                var strength = MathF.Min(settings.Springs[k], 1);
                sum += Target(shape, settings, k) * (left * strength);
                left *= 1 - strength;
            }
        }
        sum += Capped(shape.Gravity * (settings.Weight * Step * Step), settings.MaxSpeed * Step) * left;
        return sum.LengthSquared() < 1e-14f ? Vector3.Normalize(shape.Rest) : Held(Vector3.Normalize(sum), shape.Axis, settings.Swing);
    }

    /// <summary> Where a spring pulls to, moved up or down by the settings when it's the main one. </summary>
    public static Vector3 Target(PhysicsTipShape shape, PhysicsTipSettings settings, int spring)
        => spring == shape.Main ? shape.Targets[spring] + Vector3.UnitY * settings.Lift : shape.Targets[spring];

    /// <summary> Moves the tip on by one step, all places in model space. </summary>
    public static void Advance(PhysicsTipShape shape, PhysicsTipSettings settings, Vector3 head, Vector3 rest, Vector3 axis, ReadOnlySpan<Vector3> targets,
        ref Vector3 tip, ref Vector3 previous)
    {
        var moved = Capped((tip - previous) * (1 - settings.Settle) + shape.Gravity * (settings.Weight * Step * Step), settings.MaxSpeed * Step);
        previous = tip;
        tip += moved;
        var follow = MathF.Min(settings.Follow, 1);
        for (var loop = 0; loop < shape.Loops; loop++)
        {
            for (var k = 0; k < targets.Length; k++)
                tip += (targets[k] - tip) * MathF.Min(settings.Springs[k], 1);
            tip += (rest - tip) * follow;
            var away = tip - head;
            tip = head + Held(away.LengthSquared() < 1e-14f ? Vector3.Normalize(rest - head) : Vector3.Normalize(away), axis, settings.Swing) * shape.Length;
        }
    }

    private static Vector3 Capped(Vector3 move, float most)
        => move.LengthSquared() > most * most ? move * (most / move.Length()) : move;

    /// <summary> A direction kept inside the swing cone. </summary>
    private static Vector3 Held(Vector3 direction, Vector3 axis, float swing)
    {
        if (swing >= MathF.PI - 1e-4f || axis == Vector3.Zero)
            return direction;
        var along = Vector3.Dot(direction, axis);
        if (along >= MathF.Cos(swing))
            return direction;
        var side = direction - axis * along;
        var length = side.Length();
        return length < 1e-6f ? axis : axis * MathF.Cos(swing) + side * (MathF.Sin(swing) / length);
    }

    /// <summary> The made-up walk and run as one chain goes through them, worked out once for the many settings tried on it. </summary>
    internal sealed class Track
    {
        // A part that rests this steeply has no up and down of its own.
        private const float Steep = 0.8f;

        private readonly PhysicsTipShape shape;
        private readonly Vector3 outwards;
        private readonly Vector3[][] rests;
        private readonly Vector3[][] axes;
        private readonly Vector3[][] targets;

        public Track(PhysicsTipShape shape, PhysicsTipSettings settings)
        {
            this.shape = shape;
            outwards = MathF.Abs(shape.Rest.Y) > Steep * shape.Length ? Vector3.Zero : Vector3.Normalize(shape.Rest with { Y = 0 });
            var count = shape.Targets.Length;
            rests = Tables.Select(table => table.Select(body => body.Shift + Vector3.Transform(shape.Rest, body.Turn)).ToArray()).ToArray();
            axes = Tables.Select(table => table.Select(body => Vector3.Transform(shape.Axis, body.Turn)).ToArray()).ToArray();
            targets = Tables.Select(table =>
            {
                var places = new Vector3[table.Length * count];
                for (var i = 0; i < places.Length; i++)
                    places[i] = table[i / count].Shift + Vector3.Transform(Target(shape, settings, i % count), table[i / count].Turn);
                return places;
            }).ToArray();
        }

        /// <summary>
        /// How far the tip swings up and down, in degrees from one end to the other, walking and running averaged: either one alone barely
        /// changes, or turns back, on some parts as they get firmer. Up and down is along the arc the tip makes from where it hangs, so a
        /// sagging part swings outwards too. Drifting sideways doesn't count, since it looks like floating, not bouncing; only a part that
        /// rests straight down counts every way.
        /// </summary>
        public float Bounce(PhysicsTipSettings settings)
        {
            var hang = Hang(shape, settings);
            var arc = outwards == Vector3.Zero ? Vector3.Zero : Vector3.UnitY * MathF.Sqrt(MathF.Max(0, 1 - hang.Y * hang.Y)) - outwards * hang.Y;
            return (Bounce(settings, 0, hang * shape.Length, arc) + Bounce(settings, 1, hang * shape.Length, arc)) / 2;
        }

        private float Bounce(PhysicsTipSettings settings, int motion, Vector3 start, Vector3 arc)
        {
            var table = Tables[motion];
            var count = shape.Targets.Length;
            var tip = table[0].Shift + Vector3.Transform(start, table[0].Turn);
            var previous = tip;
            Vector3 first = default, sum = default;
            var squares = 0f;
            for (var i = 0; i < table.Length; i++)
            {
                Advance(shape, settings, table[i].Shift, rests[motion][i], axes[motion][i], targets[motion].AsSpan(i * count, count), ref tip, ref previous);
                if (i < Settling)
                    continue;
                if (i == Settling)
                    first = tip - rests[motion][i];
                var off = tip - rests[motion][i] - first;
                if (arc != Vector3.Zero)
                    off = arc * Vector3.Dot(off, arc);
                sum += off;
                squares += off.LengthSquared();
            }
            var n = table.Length - Settling;
            // An even swing goes 2 x sqrt 2 times its root mean square from end to end.
            return MathF.Sqrt(MathF.Max(0, squares / n - (sum / n).LengthSquared())) * 2 * MathF.Sqrt(2) / shape.Length * (180 / MathF.PI);
        }
    }
}
