using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// One stretch between two of a bone's keys gone through as <see cref="MotionInterpolation.Flow"/>: a cubic with the bone's speed at
/// each key, so it passes through them instead of stopping there. A key's speed comes from the bone's keys either side of it
/// (<see cref="Of"/>), and with none at both ends the stretch is exactly <see cref="MotionInterpolation.Smooth"/>. Moves and scales go
/// channel by channel; turns as rotation vectors from the first key, the short way round.
/// </summary>
internal sealed class MotionFlow
{
    // The most a key's speed may be of the slower stretch beside it: up to it a cubic never runs past its keys.
    private const float MostSpeed = 3;

    /// <summary>A bone's speeds: per frame, or over a whole stretch. The turn is a rotation vector.</summary>
    private readonly record struct Speeds(Vector3 Move, Vector3 Turn, Vector3 Scale)
    {
        public static Speeds operator *(Speeds speeds, float by) => new(speeds.Move * by, speeds.Turn * by, speeds.Scale * by);
    }

    /// <summary>The way from one key to the next: its length in frames, its mean speeds and whether it holds.</summary>
    private readonly record struct Stretch(float Frames, Speeds Mean, bool Holds);

    // Over the whole stretch, at its first key and at its last; both turns as the change of the rotation vector.
    private readonly Speeds start, end;
    private readonly Vector3 turn;

    private MotionFlow(Stretch stretch, Speeds start, Speeds end)
    {
        turn = stretch.Mean.Turn * stretch.Frames;
        this.start = start * stretch.Frames;
        var last = end * stretch.Frames;
        this.end = last with { Turn = AtEnd(turn, last.Turn) };
    }

    /// <summary>Whether any of <paramref name="layers"/> goes a way as Flow, itself or by a key: builds from before it can't read them.</summary>
    public static bool Used(IEnumerable<MotionLayer> layers) =>
        layers.Any(layer => layer.Interpolation == MotionInterpolation.Flow || layer.Keys.Any(key => key.Ease == MotionInterpolation.Flow));

    /// <summary>The frames of <paramref name="layer"/>'s keys that go on as Flow; null when none does.</summary>
    public static HashSet<int>? Frames(MotionLayer layer)
    {
        HashSet<int>? frames = null;
        foreach (var key in layer.Keys)
            if (MotionEvaluator.KeyEase(layer, key) == MotionInterpolation.Flow)
                (frames ??= []).Add(key.Frame);
        return frames;
    }

    /// <summary>
    /// The Flow stretches of a bone's keys (<see cref="MotionEvaluator.Track"/>), by the key each starts at: those at the frames
    /// <paramref name="flowing"/> (<see cref="Frames"/>), and null where the stretch goes its curve's way, which is Smooth for a Flow stretch
    /// without speed at either key. Null when the bone has none. A key's speed is the mean of the stretches either side, the shorter one
    /// counting more, and none where the motion turns back or stays, beside a hold, and at the first and last key: unless the keys wrap round
    /// a <paramref name="loop"/>, where the stretches either side are taken round the seam. Keys on both ends of the loop are the same moment.
    /// </summary>
    public static MotionFlow?[]? Of(HashSet<int>? flowing, int[] frames, MotionTransform[] values, MotionCurve?[] curves, float loop)
    {
        // Two keys leave no speed: nothing either side, or the way back round the loop.
        if (flowing == null || frames.Length < 3 || !frames.Any(flowing.Contains))
            return null;
        // The way round the seam from the last key to the first. Under a frame it is no stretch: clips may end a little off a whole frame.
        var gap = loop > 0 ? frames[0] + loop - frames[^1] : float.NegativeInfinity;
        var wraps = gap >= 1;
        var closes = gap is > -1 and < 1;
        var stretches = new Stretch[wraps ? frames.Length : frames.Length - 1];
        for (var i = 0; i < stretches.Length; i++)
        {
            var next = (i + 1) % frames.Length;
            var length = next > i ? frames[next] - frames[i] : gap;
            var way = new Speeds(values[next].Position - values[i].Position, Turned(values[i].Rotation, values[next].Rotation), values[next].Scale - values[i].Scale);
            stretches[i] = new Stretch(length, way * (1 / length), curves[i] == null);
        }
        var speeds = new Speeds[frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            Stretch? before = i > 0 ? stretches[i - 1] : wraps || closes ? stretches[^1] : null;
            Stretch? after = i < stretches.Length ? stretches[i] : closes ? stretches[0] : null;
            if (before is { Holds: false } into && after is { Holds: false } onward)
                speeds[i] = Through(into, onward);
        }
        var flows = new MotionFlow?[frames.Length];
        for (var i = 0; i < stretches.Length; i++)
        {
            var (start, end) = (speeds[i], speeds[(i + 1) % frames.Length]);
            if (flowing.Contains(frames[i]) && (start != default || end != default))
                flows[i] = new MotionFlow(stretches[i], start, end);
        }
        return flows;
    }

    /// <summary>The value <paramref name="t"/> of the way (0 to 1) from the stretch's first key to its last.</summary>
    public MotionTransform At(MotionTransform from, MotionTransform to, float t)
    {
        // A cubic Hermite: the smoothstep between the keys, plus what each key's speed adds.
        var eased = MotionCurve.Smooth.Ease(t);
        var first = t * (1 - t) * (1 - t);
        var last = -t * t * (1 - t);
        var value = MotionEvaluator.Lerp(from, to, eased);
        return new(value.Position + start.Move * first + end.Move * last,
            start.Turn == Vector3.Zero && end.Turn == Vector3.Zero ? value.Rotation
                : Quaternion.Normalize(MotionCutter.Exp(turn * eased + start.Turn * first + end.Turn * last) * from.Rotation),
            Vector3.Clamp(value.Scale + start.Scale * first + end.Scale * last, new Vector3(MotionEvaluator.MinScale), new Vector3(MotionEvaluator.MaxScale)));
    }

    /// <summary>The speeds at the key between two stretches.</summary>
    private static Speeds Through(Stretch before, Stretch after)
    {
        var weight = after.Frames / (before.Frames + after.Frames);
        return new(Through(before.Mean.Move, after.Mean.Move, weight), Turning(before.Mean.Turn, after.Mean.Turn, weight),
            Through(before.Mean.Scale, after.Mean.Scale, weight));
    }

    private static Vector3 Through(Vector3 before, Vector3 after, float weight) =>
        new(Through(before.X, after.X, weight), Through(before.Y, after.Y, weight), Through(before.Z, after.Z, weight));

    private static float Through(float before, float after, float weight)
    {
        if (!(before > 0 && after > 0 || before < 0 && after < 0))
            return 0;
        var most = MostSpeed * MathF.Min(MathF.Abs(before), MathF.Abs(after));
        return Math.Clamp(before * weight + after * (1 - weight), -most, most);
    }

    private static Vector3 Turning(Vector3 before, Vector3 after, float weight)
    {
        if (!(Vector3.Dot(before, after) > 0))
            return Vector3.Zero;
        var speed = before * weight + after * (1 - weight);
        var most = MostSpeed * MathF.Min(before.Length(), after.Length());
        var length = speed.Length();
        return length > most ? speed * (most / length) : speed;
    }

    /// <summary>The turn from <paramref name="from"/> to <paramref name="to"/>, the short way, as a rotation vector.</summary>
    private static Vector3 Turned(Quaternion from, Quaternion to) => MotionCutter.Log(MotionEvaluator.Align(to, from) * Quaternion.Inverse(from));

    /// <summary>
    /// How the rotation vector changes at the end of <paramref name="turn"/> for the bone to be turning at <paramref name="speed"/> there: the
    /// same when both share an axis, else bent by the turn already made (the inverse left Jacobian of the rotation).
    /// </summary>
    private static Vector3 AtEnd(Vector3 turn, Vector3 speed)
    {
        var angle = turn.Length();
        var across = Vector3.Cross(turn, speed);
        // Near no turn the difference below is lost in rounding; it goes to a twelfth.
        var bend = angle < .1f ? 1 / 12f : (1 / angle - .5f / MathF.Tan(angle / 2)) / angle;
        return speed - across / 2 + Vector3.Cross(turn, across) * bend;
    }
}
