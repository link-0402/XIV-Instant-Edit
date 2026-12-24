using System.Numerics;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// Cuts a decoded clip by a <see cref="MotionCuts"/>: each output sample plays the source frame the
/// parts map it to, then each join (and, when set, the loop seam) closes its pose gap across its
/// window with one unified quintic ease and matches speeds apart from the gap so frames outside the
/// window stay as the time map made them. A two-sided join smooths velocity changes across the join
/// with a short implicit Riemannian heat pass on the constant-shifted motion; a one-sided join adds
/// a short bounded C2 velocity carry in the join's tangent space. Speeds are compared per output
/// frame, each side at its own part's rate, so a blend into a slowed part also smooths the change of
/// speed. An eased loop seam changes the time map instead: the faster side's frames next to the seam
/// play at the slower side's speed and catch up, so every bone passes the seam gently along its own
/// path. A blend part plays no frames of its own: it coasts smoothly out of the part before, glides
/// along the geodesic between the coasted poses, and leads smoothly into the part after, matching
/// pose and speed at both edges with a fixed carry independent of the part's length, and the joins
/// at its edges blend nothing. A natural blend part then moves as a person would (<see cref="NaturalFill"/>).
/// Pure managed code: the bake and Live use it alike.
/// </summary>
internal static class MotionCutter
{
    /// <summary>How many output frames each edge of a blend part uses to decelerate out of or accelerate into its neighbours, capped at a third of the part.</summary>
    private const double BlendCarryFrames = 5;

    /// <summary>How many output frames each side of a two-sided join smooths with the heat pass, at most.</summary>
    private const double JoinSmoothHalf = 4;

    /// <summary>How many output frames at a one-sided join carry the other side's speed, capped at a third of the window.</summary>
    private const float OneSidedLeadFrames = 4;

    /// <summary>Implicit heat passes and Gauss-Newton steps per pass for two-sided join smoothing.</summary>
    private const int PdePasses = 4, PdeIterations = 2;

    /// <summary>
    /// How many samples a cut of <paramref name="source"/> <paramref name="length"/> frames long has: as
    /// many per frame as the source has, at least one.
    /// </summary>
    public static int OutputSamples(MotionClip source, int length) => OutputSamples(source.Samples, source.Duration, length);

    /// <summary>How many samples a cut <paramref name="length"/> frames long has of a source with <paramref name="samples"/> over <paramref name="duration"/> seconds.</summary>
    public static int OutputSamples(int samples, float duration, int length) => checked(length * Rate(samples, duration) + 1);

    /// <summary>
    /// <paramref name="source"/> cut by <paramref name="cuts"/> into a clip <paramref name="length"/> frames
    /// long: the same skeleton, tracks, blend hint and loop, with float tracks cut the same way. Natural blend parts follow
    /// <paramref name="guides"/> between postures; what each came out as goes into <paramref name="results"/>.
    /// </summary>
    public static MotionClip Apply(MotionClip source, MotionCuts cuts, int length, CancellationToken token = default, TransitionGuides? guides = null,
        List<TransitionResult>? results = null)
    {
        cuts.Validate();
        if (length < TimelineDocument.MinLength)
            throw new InvalidDataException("The cuts don't fit the animation.");
        var rate = Rate(source);
        var samples = OutputSamples(source, length);
        var floatTracks = source.TrackFloats == null ? 0 : source.FloatTracks;
        var output = new MotionClip(source.Skeleton, length / (float)TimelineDocument.Fps, samples,
            source.TrackFloats == null ? null : new float[checked(samples * floatTracks)], floatTracks)
        {
            SourceTracks = source.SourceTracks, ReferenceFollowers = source.ReferenceFollowers, BlendHint = source.BlendHint, Loops = source.Loops,
            HipsOnHara = source.HipsOnHara,
        };
        // Source frames each part plays per output frame: joins and blend parts match speeds at each side's own rate.
        var rates = new double[cuts.Parts.Length];
        for (var i = 0; i < rates.Length; i++)
            rates[i] = cuts.Rate(i, length);
        var drift = cuts.Parts.All(p => p.Stretch == 1) ? 0 : 1e-9 * length;

        // A blend part leaves the part before it as that one ends and arrives in the part after it as that one starts.
        var fills = new List<Fill>();
        for (var i = 1; i < cuts.Parts.Length - 1; i++)
        {
            if (!cuts.Parts[i].Blend)
                continue;
            int a = cuts.Parts[i - 1].To, b = cuts.Parts[i + 1].From;
            var start = cuts.PartStart(i, length);
            fills.Add(FillOf(source, a, Speed(source, a, -1), b, Speed(source, b, 1), rates[i - 1], rates[i + 1], start,
                cuts.PartEnd(i, length) - start));
        }

        var windows = new (double Before, double After)[cuts.Joins.Length];
        var anyJoin = false;
        for (var i = 0; i < cuts.Joins.Length; i++)
        {
            windows[i] = Window(cuts, i, length);
            anyJoin |= windows[i].Before > 0 || windows[i].After > 0;
        }
        var seamWindow = cuts.Seam != null ? Window(cuts, -1, length) : (Before: 0d, After: 0d);
        var hasSeam = seamWindow.Before > 0 || seamWindow.After > 0;
        var ease = EaseOf(source, cuts, length);

        // Pass 1: sample the time map (or each blend part's own curve) into the output.
        var pose = new MotionTransform[source.Bones];
        var floats = new float[floatTracks];
        var fillIndex = 0;
        var alignNow = !anyJoin && !hasSeam && !cuts.BlendsNaturally;
        for (var k = 0; k < samples; k++)
        {
            if ((k & 63) == 0)
                token.ThrowIfCancellationRequested();
            var o = (double)k / rate;
            while (fillIndex < fills.Count && o >= fills[fillIndex].End - drift)
                fillIndex++;
            if (fillIndex < fills.Count && fills[fillIndex].Contains(o, drift))
                fills[fillIndex].Play(o, pose, floats);
            else
                Sample(source, cuts.SourceAt(EasedTime(o, ease, length), length), pose, floats);
            for (var bone = 0; bone < pose.Length; bone++)
            {
                var value = pose[bone];
                if (alignNow && k > 0)
                    value = value with { Rotation = MotionEvaluator.Align(value.Rotation, output.Get(k - 1, bone).Rotation) };
                output.Set(k, bone, value);
            }
            if (floatTracks > 0)
                floats.CopyTo(output.TrackFloats.AsSpan(k * floatTracks, floatTracks));
        }

        // Pass 2: apply each join blend and, when set, the loop seam blend locally over its window.
        for (var i = 0; i < cuts.Joins.Length; i++)
        {
            var (before, after) = windows[i];
            if (before <= 0 && after <= 0)
                continue;
            token.ThrowIfCancellationRequested();
            var leftFrames = cuts.PartEnd(i, length) - cuts.PartStart(i, length);
            var rightFrames = cuts.PartEnd(i + 1, length) - cuts.PartStart(i + 1, length);
            var leftShared = i > 0 ? windows[i - 1].After > 0 : seamWindow.After > 0;
            var rightShared = i + 1 < cuts.Joins.Length ? windows[i + 1].Before > 0 : seamWindow.Before > 0;
            var smoothBefore = Math.Min(JoinSmoothHalf, leftShared ? Math.Min(before, leftFrames * .5) : before);
            var smoothAfter = Math.Min(JoinSmoothHalf, rightShared ? Math.Min(after, rightFrames * .5) : after);
            var at = cuts.PartEnd(i, length);
            var own = cuts.Joins[i].Clear ? Body(output, (at - before) * rate, (at + after) * rate, rate) : null;
            ApplyJoin(source, output, cuts, i, rates, length, rate, drift, before, after, smoothBefore, smoothAfter, token);
            if (own is not var (first, played) || Body(output, (at - before) * rate, (at + after) * rate, rate) is not var (_, blended))
                continue;
            NaturalFill.Write(output, first, TransitionGround.Settled(blended, played), blended);
        }

        if (hasSeam)
        {
            token.ThrowIfCancellationRequested();
            var lastPart = cuts.Parts.Length - 1;
            var leftFrames = cuts.PartEnd(lastPart, length) - cuts.PartStart(lastPart, length);
            var rightFrames = cuts.PartEnd(0, length) - cuts.PartStart(0, length);
            var leftShared = cuts.Joins.Length > 0 && windows[^1].After > 0;
            var rightShared = cuts.Joins.Length > 0 && windows[0].Before > 0;
            var smoothBefore = Math.Min(JoinSmoothHalf, leftShared ? Math.Min(seamWindow.Before, leftFrames * .5) : seamWindow.Before);
            var smoothAfter = Math.Min(JoinSmoothHalf, rightShared ? Math.Min(seamWindow.After, rightFrames * .5) : seamWindow.After);
            ApplySeam(source, output, cuts, rates, ease, length, rate, seamWindow.Before, seamWindow.After, smoothBefore, smoothAfter, token);
        }

        for (var i = 1; i < cuts.Parts.Length - 1; i++)
        {
            if (cuts.Parts[i] is not { Blend: true, Natural: true } part)
                continue;
            var first = Math.Clamp((int)Math.Floor(cuts.PartStart(i, length) * rate + 1e-6), 0, samples - 1);
            var last = Math.Clamp((int)Math.Ceiling(cuts.PartEnd(i, length) * rate - 1e-6), 0, samples - 1);
            var result = NaturalFill.Apply(output, i, first, last, rate, part.First, guides, token);
            results?.Add(result);
        }

        if (!alignNow)
            for (var k = 1; k < samples; k++)
            {
                if ((k & 63) == 0)
                    token.ThrowIfCancellationRequested();
                for (var bone = 0; bone < source.Bones; bone++)
                {
                    var value = output.Get(k, bone);
                    var aligned = MotionEvaluator.Align(value.Rotation, output.Get(k - 1, bone).Rotation);
                    if (aligned != value.Rotation)
                        output.Set(k, bone, value with { Rotation = aligned });
                }
            }

        // A seam closes the loop: the last sample is the first, as the game wraps it.
        if (hasSeam)
        {
            for (var bone = 0; bone < source.Bones; bone++)
            {
                var first = output.Get(0, bone);
                output.Set(samples - 1, bone, first with { Rotation = MotionEvaluator.Align(first.Rotation, output.Get(samples - 2, bone).Rotation) });
            }
            if (floatTracks > 0)
                output.TrackFloats.AsSpan(0, floatTracks).CopyTo(output.TrackFloats.AsSpan((samples - 1) * floatTracks, floatTracks));
        }
        return output;
    }

    /// <summary>The body between two samples of <paramref name="clip"/> and the first of them; null for a motion that has none or too short a stretch.</summary>
    private static (int First, TransitionWork Work)? Body(MotionClip clip, double from, double to, int rate)
    {
        var first = Math.Clamp((int)Math.Floor(from + 1e-6), 0, clip.Samples - 1);
        var last = Math.Clamp((int)Math.Ceiling(to - 1e-6), 0, clip.Samples - 1);
        return clip.BlendHint == 0 && last - first >= 2 && TransitionBody.Of(clip.Skeleton) is { } body
            ? (first, new TransitionWork(body, [.. Enumerable.Range(first, last - first + 1).Select(sample => NaturalFill.Read(clip, body, sample))], rate))
            : null;
    }

    /// <summary>
    /// The output frames a join's blend really uses before and after it, its windows clipped to the
    /// parts they lie on. <paramref name="join"/> -1 is the loop seam, whose before side is the end of
    /// the last part and whose after side is the start of the first. A join at a blend part's edge uses
    /// none: the blend part lines the motion up there.
    /// </summary>
    public static (double Before, double After) Window(MotionCuts cuts, int join, int length)
    {
        var blend = join < 0 ? cuts.Seam : cuts.Joins[join];
        if (blend == null || blend.Frames <= 0 || join >= 0 && cuts.BesideBlend(join))
            return (0, 0);
        var left = join < 0 ? cuts.Parts.Length - 1 : join;
        var right = join < 0 ? 0 : join + 1;
        var leftFrames = cuts.PartEnd(left, length) - cuts.PartStart(left, length);
        var rightFrames = cuts.PartEnd(right, length) - cuts.PartStart(right, length);
        double n = blend.Frames;
        // The seam of a clip in one part lies between that part's own ends, which share its frames.
        if (join < 0 && left == right && blend.Placement == JoinPlacement.Centered)
            n = Math.Min(n, leftFrames);
        return blend.Placement switch
        {
            JoinPlacement.Before => (Math.Min(n, leftFrames), 0),
            JoinPlacement.After => (0, Math.Min(n, rightFrames)),
            _ => (Math.Min(n / 2, leftFrames), Math.Min(n / 2, rightFrames)),
        };
    }

    /// <summary>
    /// The fastest an eased start may begin, as a share of normal speed: above 4 its time map would run
    /// backwards before it catches up, and at 2.5 it still slows to half speed on the way.
    /// </summary>
    public const float MaxEaseRate = 2.5f;

    /// <summary>
    /// Output frame <paramref name="output"/> of a start eased over <paramref name="frames"/> frames, as
    /// the time it plays: a cubic that leaves 0 at <paramref name="rate"/> times normal speed and reaches
    /// <paramref name="frames"/> at normal speed, rising all the way for rates up to 4. Frames outside
    /// the ease play as they are.
    /// </summary>
    public static double EaseTime(double output, double frames, double rate)
    {
        if (frames <= 0 || output <= 0 || output >= frames)
            return output;
        var s = output / frames;
        return frames * (rate * s * (1 - s) * (1 - s) + s * s * (2 - s));
    }

    /// <summary>
    /// The loop seam's ease for a cut <paramref name="length"/> frames long: its frames, clipped to the
    /// part it lies on, the rate the eased side plays at the seam (the other side's mean bone speed over
    /// its own, each per output frame at its part's rate, 1 when the eased side doesn't move, at most
    /// <see cref="MaxEaseRate"/>) and whether it is the end.
    /// </summary>
    public static (double Frames, double Rate, bool AtEnd) EaseOf(MotionClip source, MotionCuts cuts, int length)
    {
        if (cuts.Ease <= 0)
            return (0, 1, false);
        var (from, to) = cuts.EaseSpan(length);
        var frames = to - from;
        var gap = LoopSeam.Gap(source, cuts.Parts[^1].To, cuts.Parts[0].From);
        double first = cuts.Rate(0, length), last = cuts.Rate(cuts.Parts.Length - 1, length);
        var (eased, other, easedRate, otherRate) = cuts.EaseEnd ? (gap.SpeedIn, gap.SpeedOut, last, first) : (gap.SpeedOut, gap.SpeedIn, first, last);
        // Source speeds times their parts' rates; with both rates equal the ratio is the source speeds'.
        var rate = eased > 1e-3f ? Math.Clamp(other / eased * (otherRate / easedRate), 0, MaxEaseRate) : 1;
        return (frames, rate, cuts.EaseEnd);
    }

    /// <summary>
    /// The output time output frame <paramref name="output"/> plays at under <paramref name="ease"/>: the
    /// start's time map (see <see cref="EaseTime"/>), or the end's, its mirror, in a cut <paramref name="length"/> frames long.
    /// </summary>
    public static double EasedTime(double output, (double Frames, double Rate, bool AtEnd) ease, int length) =>
        ease.AtEnd ? length - EaseTime(length - output, ease.Frames, ease.Rate) : EaseTime(output, ease.Frames, ease.Rate);

    /// <summary>Rises from 0 to 1 with zero speed and acceleration at both ends.</summary>
    internal static float Rise(float s) => s * s * s * (10 + s * (-15 + s * 6));

    /// <summary>0 at both ends, its slope 0 at the start and 1 at the end: carries a speed into the end.</summary>
    internal static float RiseSpeed(float s) => s * s * s * (-4 + s * (7 - s * 3));

    /// <summary>Falls from 1 to 0 with zero speed and acceleration at both ends.</summary>
    internal static float Fall(float s) => 1 - Rise(s);

    /// <summary>0 at both ends, its slope 1 at the start and 0 at the end: carries a speed out of the start.</summary>
    internal static float FallSpeed(float s) => s + s * s * s * (-6 + s * (8 - s * 3));

    /// <summary>Samples per timeline frame: the source's, at least one.</summary>
    private static int Rate(MotionClip source) => Rate(source.Samples, source.Duration);

    private static int Rate(int samples, float duration)
    {
        var frames = duration * TimelineDocument.Fps;
        return frames <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling((samples - 1) / frames - 1e-4));
    }

    /// <summary>
    /// Every bone and float track at source frame <paramref name="frame"/>, between the two samples
    /// around it; a frame on a sample takes it exactly, and frames past the clip take its last.
    /// </summary>
    private static void Sample(MotionClip source, double frame, MotionTransform[] pose, float[] floats)
    {
        var at = source.Duration <= 0 ? 0 : Math.Clamp(frame / TimelineDocument.Fps / source.Duration, 0, 1) * (source.Samples - 1);
        if (Math.Abs(at - Math.Round(at)) < 1e-4)
            at = Math.Round(at);
        var low = Math.Min((int)at, source.Samples - 1);
        var high = Math.Min(low + 1, source.Samples - 1);
        var t = (float)(at - low);
        for (var b = 0; b < pose.Length; b++)
            pose[b] = high == low || t <= 0 ? source.Get(low, b) : MotionEvaluator.Lerp(source.Get(low, b), source.Get(high, b), t);
        if (source.TrackFloats is not { } values)
            return;
        var count = floats.Length;
        for (var f = 0; f < count; f++)
        {
            var a = values[low * count + f];
            floats[f] = high == low || t <= 0 ? a : a + (values[high * count + f] - a) * t;
        }
    }

    /// <summary>
    /// Every bone's and float's speed at source frame <paramref name="frame"/>, per source frame, over one source sample:
    /// <paramref name="side"/> -1 backward, 1 forward, 0 central.
    /// </summary>
    private static (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) Speed(MotionClip source, int frame, int side)
    {
        var end = source.Duration * TimelineDocument.Fps;
        var dt = 1.0 / Rate(source);
        var from = side > 0 ? frame : Math.Max(0, frame - dt);
        var to = side < 0 ? frame : Math.Min(end, frame + dt);
        var floatCount = source.TrackFloats == null ? 0 : source.FloatTracks;
        if (to <= from)
            return (new Vector3[source.Bones], new Vector3[source.Bones], new Vector3[source.Bones], new float[floatCount]);
        var span = (float)(to - from);
        var (a, af) = PoseAt(source, from, floatCount);
        var (b, bf) = PoseAt(source, to, floatCount);
        var position = new Vector3[a.Length];
        var rotation = new Vector3[a.Length];
        var scale = new Vector3[a.Length];
        for (var i = 0; i < a.Length; i++)
        {
            position[i] = (b[i].Position - a[i].Position) / span;
            rotation[i] = Log(b[i].Rotation * Quaternion.Conjugate(Quaternion.Normalize(a[i].Rotation))) / span;
            scale[i] = (b[i].Scale - a[i].Scale) / span;
        }
        var floats = new float[floatCount];
        for (var f = 0; f < floatCount; f++)
            floats[f] = (bf[f] - af[f]) / span;
        return (position, rotation, scale, floats);
    }

    /// <summary>Speeds <paramref name="factor"/> times as fast.</summary>
    private static (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) Scaled(
        (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) speed, double factor)
    {
        var k = (float)factor;
        return ([.. speed.Position.Select(v => v * k)], [.. speed.Rotation.Select(v => v * k)], [.. speed.Scale.Select(v => v * k)],
            [.. speed.Floats.Select(v => v * k)]);
    }

    private static (MotionTransform[] Pose, float[] Floats) PoseAt(MotionClip source, double frame, int floatCount)
    {
        var pose = new MotionTransform[source.Bones];
        var floats = new float[floatCount];
        Sample(source, frame, pose, floats);
        return (pose, floats);
    }

    /// <summary>
    /// A blend part <paramref name="frames"/> output frames long from output frame <paramref name="at"/>: from
    /// source frame <paramref name="left"/> moving at <paramref name="leftSpeed"/> to <paramref name="right"/>
    /// moving at <paramref name="rightSpeed"/>, speeds per source frame, the part before playing
    /// <paramref name="leftRate"/> and the part after <paramref name="rightRate"/> source frames per output frame.
    /// </summary>
    private static Fill FillOf(MotionClip source, int left, (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) leftSpeed,
        int right, (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) rightSpeed, double leftRate, double rightRate,
        double at, double frames)
    {
        var floatCount = leftSpeed.Floats.Length;
        var (l, lf) = PoseAt(source, left, floatCount);
        var (r, rf) = PoseAt(source, right, floatCount);
        var carry = Math.Min(BlendCarryFrames, frames / 3.0);
        var coast = (float)(.5 * carry);
        for (var i = 0; i < l.Length; i++)
            l[i] = l[i] with { Rotation = Quaternion.Normalize(l[i].Rotation) };
        var fill = new Fill(at, frames, carry, l, lf);
        float kl = (float)leftRate, kr = (float)rightRate;
        for (var i = 0; i < l.Length; i++)
        {
            var q0 = l[i].Rotation;
            var q1 = Quaternion.Normalize(r[i].Rotation);
            var w0 = leftSpeed.Rotation[i] * kl;
            var w1 = rightSpeed.Rotation[i] * kr;
            var p0In = leftSpeed.Position[i] * kl;
            var p1Out = rightSpeed.Position[i] * kr;
            var s0In = leftSpeed.Scale[i] * kl;
            var s1Out = rightSpeed.Scale[i] * kr;
            var q0Star = coast == 0 || w0 == Vector3.Zero ? q0 : Quaternion.Normalize(Exp(w0 * coast) * q0);
            var q1Star = coast == 0 || w1 == Vector3.Zero ? q1 : Quaternion.Normalize(Exp(-w1 * coast) * q1);
            fill.StartCoast[i] = q0Star;
            fill.RotationMid[i] = Log(q1Star * Quaternion.Conjugate(q0Star));
            fill.PositionMid[i] = (r[i].Position - p1Out * coast) - (l[i].Position + p0In * coast);
            fill.ScaleMid[i] = (r[i].Scale - s1Out * coast) - (l[i].Scale + s0In * coast);
            fill.PositionIn[i] = p0In;
            fill.RotationIn[i] = w0;
            fill.ScaleIn[i] = s0In;
            fill.PositionOut[i] = p1Out;
            fill.RotationOut[i] = w1;
            fill.ScaleOut[i] = s1Out;
        }
        for (var f = 0; f < floatCount; f++)
        {
            var fIn = leftSpeed.Floats[f] * kl;
            var fOut = rightSpeed.Floats[f] * kr;
            fill.FloatIn[f] = fIn;
            fill.FloatOut[f] = fOut;
            fill.FloatMid[f] = (rf[f] - fOut * coast) - (lf[f] + fIn * coast);
        }
        return fill;
    }

    /// <summary>Applies the blend for join <paramref name="join"/> onto <paramref name="output"/> in place.</summary>
    private static void ApplyJoin(MotionClip source, MotionClip output, MotionCuts cuts, int join, double[] rates, int length, int rate, double drift,
        double before, double after, double smoothBefore, double smoothAfter, CancellationToken token)
    {
        var samples = output.Samples;
        int a = cuts.Parts[join].To, b = cuts.Parts[join + 1].From;
        var at = cuts.PartEnd(join, length);
        var kLeftStart = PartFirstSample(cuts, join, length, rate, samples, drift);
        var kJoin = PartFirstSample(cuts, join + 1, length, rate, samples, drift);
        var kRightEnd = PartFirstSample(cuts, join + 2, length, rate, samples, drift);
        if (before > 0 && after > 0)
            ApplyTwoSidedJoin(source, output, cuts, join, a, b, at, before, after, smoothBefore, smoothAfter, kLeftStart, kJoin, kRightEnd, rate, token);
        else
            ApplyOneSided(source, output, a, b, rates[join], rates[join + 1], Speed(source, a, -1), Speed(source, b, 1),
                at, before > 0 ? before : after, before > 0, before > 0 ? kLeftStart : kJoin, before > 0 ? kJoin : kRightEnd, rate);
    }

    /// <summary>Applies the legacy loop seam blend onto <paramref name="output"/> in place.</summary>
    private static void ApplySeam(MotionClip source, MotionClip output, MotionCuts cuts, double[] rates, (double Frames, double Rate, bool AtEnd) ease,
        int length, int rate, double before, double after, double smoothBefore, double smoothAfter, CancellationToken token)
    {
        int a = cuts.Parts[^1].To, b = cuts.Parts[0].From;
        if (before > 0 && after > 0)
        {
            ApplyTwoSidedSeam(source, output, a, b, length, before, after, smoothBefore, smoothAfter, rate, token);
            return;
        }
        // An eased side plays at the ease's rate at the seam: a one-sided blend aims at that speed, not its own.
        var (endSpeed, startSpeed) = (Speed(source, a, -1), Speed(source, b, 1));
        if (ease.Frames > 0)
            (endSpeed, startSpeed) = ease.AtEnd ? (Scaled(endSpeed, ease.Rate), startSpeed) : (endSpeed, Scaled(startSpeed, ease.Rate));
        var isBefore = before > 0;
        ApplyOneSided(source, output, a, b, rates[^1], rates[0], endSpeed, startSpeed,
            isBefore ? length : 0, isBefore ? before : after, isBefore, 0, isBefore ? output.Samples : output.Samples - 1, rate);
    }

    /// <summary>
    /// Two-sided join blend: one unified quintic spreads the pose gap across [at - before, at + after], while an implicit
    /// Riemannian heat pass over the short sub-window [at - smoothBefore, at + smoothAfter] calms speed changes across the
    /// join on the constant-shifted motion with zero overshoot.
    /// </summary>
    private static void ApplyTwoSidedJoin(MotionClip source, MotionClip output, MotionCuts cuts, int join, int a, int b, double at,
        double before, double after, double smoothBefore, double smoothAfter, int kLeftStart, int kJoin, int kRightEnd, int rate, CancellationToken token)
    {
        var samples = output.Samples;
        var bones = output.Bones;
        var floatCount = output.FloatTracks;
        var (gapPos, gapRot, gapScale, gapFloat) = ComputeGaps(source, a, b, floatCount);

        var winLeft = at - before;
        var winRight = at + after;
        var total = before + after;
        var frJoin = Rise((float)(before / total));

        var kMin = Math.Max(kLeftStart, Math.Clamp((int)Math.Ceiling((at - smoothBefore) * rate - 1e-6), 0, samples - 1));
        var kMax = Math.Min(kRightEnd, Math.Clamp((int)Math.Floor((at + smoothAfter) * rate + 1e-6), 0, samples - 1));
        var usePde = kMin < kJoin && kMax > kJoin;

        if (usePde)
        {
            var rightFromSource = kMax == kRightEnd && join + 1 < cuts.Parts.Length - 1;
            MotionTransform[]? rightEndPose = null;
            float[]? rightEndFloats = null;
            if (rightFromSource)
                (rightEndPose, rightEndFloats) = PoseAt(source, cuts.Parts[join + 1].To, floatCount);

            var m = kMax - kMin + 1;
            var n = m - 2;
            var step = 1f / rate;
            var sigmaK = MathF.Max(.35f, .25f * (m - 1) * step) / step;
            var tau = new float[n];
            var dp = new float[n];
            double oMin = (double)kMin / rate, oMax = (double)kMax / rate;
            for (var idx = 0; idx < n; idx++)
            {
                var o = (double)(kMin + idx + 1) / rate;
                var u = o <= at
                    ? .5 * (o - oMin) / Math.Max(at - oMin, 1e-6)
                    : .5 + .5 * (o - at) / Math.Max(oMax - at, 1e-6);
                var bell = MathF.Sin(MathF.PI * (float)Math.Clamp(u, 0, 1));
                tau[idx] = sigmaK * sigmaK / (2 * PdePasses) * bell * bell;
                dp[idx] = Rise((float)Math.Clamp((o - winLeft) / total, 0, 1)) - frJoin;
            }
            var factorC = new float[n];
            var invDenom = new float[n];
            FactorTridiagonal(tau, factorC, invDenom);

            var qBuf = new Quaternion[m];
            var qPrev = new Quaternion[m];
            var steps = new Vector3[m - 1];
            var pBuf = new Vector3[m];
            var sBuf = new Vector3[m];
            var rhs = new Vector3[n];
            var sol = new Vector3[n];
            var scratchD = new Vector3[n];

            for (var bone = 0; bone < bones; bone++)
            {
                if ((bone & 31) == 0)
                    token.ThrowIfCancellationRequested();
                var qLeftShift = Exp(gapRot[bone] * frJoin);
                var qRightShift = Exp(gapRot[bone] * (frJoin - 1));
                for (var j = 0; j < m; j++)
                {
                    var k = kMin + j;
                    var v = rightFromSource && j == m - 1 ? rightEndPose![bone] : output.Get(k, bone);
                    var left = k < kJoin;
                    var shift = left ? frJoin : frJoin - 1;
                    qBuf[j] = Quaternion.Normalize((left ? qLeftShift : qRightShift) * Quaternion.Normalize(v.Rotation));
                    pBuf[j] = v.Position + gapPos[bone] * shift;
                    sBuf[j] = v.Scale + gapScale[bone] * shift;
                }
                SmoothRotation(qBuf, qPrev, steps, tau, factorC, invDenom, rhs, sol, scratchD);
                SmoothVector(pBuf, tau, factorC, invDenom, rhs, sol, scratchD);
                SmoothVector(sBuf, tau, factorC, invDenom, rhs, sol, scratchD);
                for (var idx = 0; idx < n; idx++)
                {
                    var j = idx + 1;
                    var d = dp[idx];
                    var q = gapRot[bone] == Vector3.Zero || d == 0 ? qBuf[j] : Quaternion.Normalize(Exp(gapRot[bone] * d) * qBuf[j]);
                    output.Set(kMin + j, bone, new MotionTransform(pBuf[j] + gapPos[bone] * d, q, sBuf[j] + gapScale[bone] * d));
                }
            }

            if (floatCount > 0)
            {
                var fBuf = new float[m];
                var fRhs = new float[n];
                var fSol = new float[n];
                var fD = new float[n];
                var trackFloats = output.TrackFloats!;
                for (var f = 0; f < floatCount; f++)
                {
                    for (var j = 0; j < m; j++)
                    {
                        var k = kMin + j;
                        var v = rightFromSource && j == m - 1 ? rightEndFloats![f] : trackFloats[k * floatCount + f];
                        fBuf[j] = v + gapFloat[f] * (k < kJoin ? frJoin : frJoin - 1);
                    }
                    SmoothScalar(fBuf, tau, factorC, invDenom, fRhs, fSol, fD);
                    for (var idx = 0; idx < n; idx++)
                        trackFloats[(kMin + idx + 1) * floatCount + f] = fBuf[idx + 1] + gapFloat[f] * dp[idx];
                }
            }
        }

        // Apply the quintic gap offset to samples in the join window outside the PDE interior.
        var kFirst = Math.Max(kLeftStart, (int)Math.Floor(winLeft * rate));
        var kLast = Math.Min(kRightEnd, (int)Math.Ceiling(winRight * rate));
        for (var k = kFirst; k < kLast; k++)
        {
            if (usePde && k > kMin && k < kMax)
                continue;
            var o = (double)k / rate;
            var left = k < kJoin;
            if (left ? o <= winLeft + 1e-9 : o >= winRight - 1e-9)
                continue;
            var part = Rise((float)Math.Clamp((o - winLeft) / total, 0, 1)) - (left ? 0 : 1);
            if (part == 0)
                continue;
            for (var bone = 0; bone < bones; bone++)
            {
                var v = output.Get(k, bone);
                var q = gapRot[bone] == Vector3.Zero ? v.Rotation : Quaternion.Normalize(Exp(gapRot[bone] * part) * Quaternion.Normalize(v.Rotation));
                output.Set(k, bone, new MotionTransform(v.Position + gapPos[bone] * part, q, v.Scale + gapScale[bone] * part));
            }
            if (floatCount > 0)
            {
                var span = output.TrackFloats.AsSpan(k * floatCount, floatCount);
                for (var f = 0; f < floatCount; f++)
                    span[f] += gapFloat[f] * part;
            }
        }
    }

    /// <summary>
    /// Two-sided legacy loop seam blend: the same unified quintic gap spread and implicit Riemannian heat pass as
    /// <see cref="ApplyTwoSidedJoin"/>, wrapped around the loop seam between the end and the start.
    /// </summary>
    private static void ApplyTwoSidedSeam(MotionClip source, MotionClip output, int a, int b, int length,
        double before, double after, double smoothBefore, double smoothAfter, int rate, CancellationToken token)
    {
        var samples = output.Samples;
        var last = samples - 1;
        var bones = output.Bones;
        var floatCount = output.FloatTracks;
        var (gapPos, gapRot, gapScale, gapFloat) = ComputeGaps(source, a, b, floatCount);

        var total = before + after;
        var frSeam = Rise((float)(before / total));
        var step = 1f / rate;
        var endK = Math.Min((int)Math.Floor(smoothBefore * rate + 1e-6), last);
        var startK = Math.Min((int)Math.Floor(smoothAfter * rate + 1e-6), last);
        if (endK + startK > last)
        {
            endK = Math.Clamp((int)Math.Round(last * (smoothBefore / (smoothBefore + smoothAfter))), 1, Math.Max(1, last - 1));
            startK = Math.Max(0, last - endK);
        }
        var usePde = endK > 0 && startK > 0;

        var m = usePde ? endK + startK + 1 : 0;
        var n = usePde ? m - 2 : 0;
        var tau = usePde ? new float[n] : [];
        var dp = usePde ? new float[n] : [];
        var factorC = usePde ? new float[n] : [];
        var invDenom = usePde ? new float[n] : [];
        if (usePde)
        {
            var sigmaK = MathF.Max(.35f, .25f * (m - 1) * step) / step;
            for (var idx = 0; idx < n; idx++)
            {
                var k = idx + 1 - endK;
                var u = k <= 0 ? .5 * (idx + 1) / endK : .5 + .5 * k / startK;
                var bell = MathF.Sin(MathF.PI * (float)Math.Clamp(u, 0, 1));
                tau[idx] = sigmaK * sigmaK / (2 * PdePasses) * bell * bell;
                dp[idx] = Rise((float)Math.Clamp((before + k * step) / total, 0, 1)) - frSeam;
            }
            FactorTridiagonal(tau, factorC, invDenom);
        }

        var orig = new MotionTransform[samples];
        var qBuf = usePde ? new Quaternion[m] : [];
        var qPrev = usePde ? new Quaternion[m] : [];
        var steps = usePde ? new Vector3[m - 1] : [];
        var pBuf = usePde ? new Vector3[m] : [];
        var sBuf = usePde ? new Vector3[m] : [];
        var rhs = usePde ? new Vector3[n] : [];
        var sol = usePde ? new Vector3[n] : [];
        var scratchD = usePde ? new Vector3[n] : [];

        for (var bone = 0; bone < bones; bone++)
        {
            if ((bone & 31) == 0)
                token.ThrowIfCancellationRequested();
            for (var s = 0; s < samples; s++)
                orig[s] = output.Get(s, bone);
            var qLeftShift = Exp(gapRot[bone] * frSeam);
            var qRightShift = Exp(gapRot[bone] * (frSeam - 1));
            if (usePde)
            {
                for (var j = 0; j < m; j++)
                {
                    var k = j - endK;
                    var v = orig[k < 0 ? last + k : k];
                    var shift = k < 0 ? frSeam : frSeam - 1;
                    qBuf[j] = Quaternion.Normalize((k < 0 ? qLeftShift : qRightShift) * Quaternion.Normalize(v.Rotation));
                    pBuf[j] = v.Position + gapPos[bone] * shift;
                    sBuf[j] = v.Scale + gapScale[bone] * shift;
                }
                SmoothRotation(qBuf, qPrev, steps, tau, factorC, invDenom, rhs, sol, scratchD);
                SmoothVector(pBuf, tau, factorC, invDenom, rhs, sol, scratchD);
                SmoothVector(sBuf, tau, factorC, invDenom, rhs, sol, scratchD);
            }
            for (var s = 0; s < samples; s++)
            {
                if (usePde && TrySeamPdeInterior(s, last, endK, startK, out var j))
                {
                    var d = dp[j - 1];
                    var q = gapRot[bone] == Vector3.Zero || d == 0 ? qBuf[j] : Quaternion.Normalize(Exp(gapRot[bone] * d) * qBuf[j]);
                    output.Set(s, bone, new MotionTransform(pBuf[j] + gapPos[bone] * d, q, sBuf[j] + gapScale[bone] * d));
                    continue;
                }
                var o = (double)s / rate;
                var endPart = o > length - before + 1e-9 ? Rise((float)Math.Clamp((o - (length - before)) / total, 0, 1)) : 0f;
                var startPart = s < last && o < after - 1e-9 ? Rise((float)Math.Clamp((before + o) / total, 0, 1)) - 1 : 0f;
                var part = endPart + startPart;
                if (part == 0)
                    continue;
                var v = orig[s];
                var rot = gapRot[bone] == Vector3.Zero ? v.Rotation : Quaternion.Normalize(Exp(gapRot[bone] * part) * Quaternion.Normalize(v.Rotation));
                output.Set(s, bone, new MotionTransform(v.Position + gapPos[bone] * part, rot, v.Scale + gapScale[bone] * part));
            }
        }

        if (floatCount > 0)
        {
            var trackFloats = output.TrackFloats!;
            var origF = new float[samples];
            var fBuf = usePde ? new float[m] : [];
            var fRhs = usePde ? new float[n] : [];
            var fSol = usePde ? new float[n] : [];
            var fD = usePde ? new float[n] : [];
            for (var f = 0; f < floatCount; f++)
            {
                for (var s = 0; s < samples; s++)
                    origF[s] = trackFloats[s * floatCount + f];
                if (usePde)
                {
                    for (var j = 0; j < m; j++)
                    {
                        var k = j - endK;
                        fBuf[j] = origF[k < 0 ? last + k : k] + gapFloat[f] * (k < 0 ? frSeam : frSeam - 1);
                    }
                    SmoothScalar(fBuf, tau, factorC, invDenom, fRhs, fSol, fD);
                }
                for (var s = 0; s < samples; s++)
                {
                    if (usePde && TrySeamPdeInterior(s, last, endK, startK, out var j))
                    {
                        trackFloats[s * floatCount + f] = fBuf[j] + gapFloat[f] * dp[j - 1];
                        continue;
                    }
                    var o = (double)s / rate;
                    var endPart = o > length - before + 1e-9 ? Rise((float)Math.Clamp((o - (length - before)) / total, 0, 1)) : 0f;
                    var startPart = s < last && o < after - 1e-9 ? Rise((float)Math.Clamp((before + o) / total, 0, 1)) - 1 : 0f;
                    var part = endPart + startPart;
                    if (part != 0)
                        trackFloats[s * floatCount + f] = origF[s] + gapFloat[f] * part;
                }
            }
        }
    }

    /// <summary>
    /// One-sided join or seam blend (Before or After): spreads the gap over the window with a quintic and adds a bounded
    /// C2 velocity carry in the join's tangent space so pose and speed match the untouched side without growing with window length.
    /// </summary>
    private static void ApplyOneSided(MotionClip source, MotionClip output, int a, int b, double leftRate, double rightRate,
        (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) leftSpeed,
        (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) rightSpeed,
        double at, double window, bool isBefore, int kStart, int kEnd, int rate)
    {
        var bones = output.Bones;
        var floatCount = output.FloatTracks;
        var (gapPos, gapRot, gapScale, gapFloat) = ComputeGaps(source, a, b, floatCount);

        var qShift = new Quaternion[bones];
        var dvPos = new Vector3[bones];
        var dvRot = new Vector3[bones];
        var dvScale = new Vector3[bones];
        var dvFloat = new float[floatCount];
        float kl = (float)leftRate, kr = (float)rightRate;
        for (var i = 0; i < bones; i++)
        {
            qShift[i] = gapRot[i] == Vector3.Zero ? Quaternion.Identity : Exp(isBefore ? gapRot[i] : -gapRot[i]);
            var vLPos = leftSpeed.Position[i] * kl;
            var vRPos = rightSpeed.Position[i] * kr;
            var vLRot = leftSpeed.Rotation[i] * kl;
            var vRRot = rightSpeed.Rotation[i] * kr;
            var vLScale = leftSpeed.Scale[i] * kl;
            var vRScale = rightSpeed.Scale[i] * kr;
            if (isBefore)
            {
                dvPos[i] = vRPos - vLPos;
                dvRot[i] = vRRot - Vector3.Transform(vLRot, qShift[i]);
                dvScale[i] = vRScale - vLScale;
            }
            else
            {
                dvPos[i] = vLPos - vRPos;
                dvRot[i] = vLRot - Vector3.Transform(vRRot, qShift[i]);
                dvScale[i] = vLScale - vRScale;
            }
        }
        for (var f = 0; f < floatCount; f++)
        {
            var vL = leftSpeed.Floats[f] * kl;
            var vR = rightSpeed.Floats[f] * kr;
            dvFloat[f] = isBefore ? vR - vL : vL - vR;
        }

        var from = isBefore ? Math.Max(kStart, (int)Math.Floor((at - window) * rate)) : kStart;
        var to = isBefore ? kEnd : Math.Min(kEnd, (int)Math.Ceiling((at + window) * rate));
        var winF = (float)window;
        for (var k = from; k < to; k++)
        {
            var o = (double)k / rate;
            if (isBefore ? o <= at - window + 1e-9 : o >= at + window - 1e-9)
                continue;
            var s = (float)Math.Clamp((o - (isBefore ? at - window : at)) / window, 0, 1);
            var rise = Rise(s);
            var dp = isBefore ? rise - 1 : rise;
            var linearGap = isBefore ? rise : -(1 - rise);
            var w = isBefore ? OneSidedCarryBefore((float)(o - at), winF) : -OneSidedCarryBefore((float)(at - o), winF);
            for (var i = 0; i < bones; i++)
            {
                var v = output.Get(k, i);
                var q = v.Rotation;
                if (gapRot[i] != Vector3.Zero || dvRot[i] != Vector3.Zero)
                {
                    var turn = qShift[i];
                    if (w != 0 && dvRot[i] != Vector3.Zero)
                        turn = Exp(dvRot[i] * w) * turn;
                    if (dp != 0 && gapRot[i] != Vector3.Zero)
                        turn = Exp(gapRot[i] * dp) * turn;
                    q = Quaternion.Normalize(turn * Quaternion.Normalize(q));
                }
                output.Set(k, i, new MotionTransform(
                    v.Position + gapPos[i] * linearGap + dvPos[i] * w,
                    q,
                    v.Scale + gapScale[i] * linearGap + dvScale[i] * w));
            }
            if (floatCount > 0)
            {
                var span = output.TrackFloats.AsSpan(k * floatCount, floatCount);
                for (var f = 0; f < floatCount; f++)
                    span[f] += gapFloat[f] * linearGap + dvFloat[f] * w;
            }
        }
    }

    private static (Vector3[] Position, Vector3[] Rotation, Vector3[] Scale, float[] Floats) ComputeGaps(
        MotionClip source, int left, int right, int floatCount)
    {
        var (l, lf) = PoseAt(source, left, floatCount);
        var (r, rf) = PoseAt(source, right, floatCount);
        var bones = l.Length;
        var pos = new Vector3[bones];
        var rot = new Vector3[bones];
        var scale = new Vector3[bones];
        for (var i = 0; i < bones; i++)
        {
            pos[i] = r[i].Position - l[i].Position;
            rot[i] = Log(r[i].Rotation * Quaternion.Conjugate(Quaternion.Normalize(l[i].Rotation)));
            scale[i] = r[i].Scale - l[i].Scale;
        }
        var floats = new float[floatCount];
        for (var f = 0; f < floatCount; f++)
            floats[f] = rf[f] - lf[f];
        return (pos, rot, scale, floats);
    }

    /// <summary>The first output sample index belonging to <paramref name="part"/>, matching <see cref="MotionCuts.PartAt"/>.</summary>
    private static int PartFirstSample(MotionCuts cuts, int part, int length, int rate, int samples, double drift)
    {
        if (part <= 0)
            return 0;
        if (part >= cuts.Parts.Length)
            return samples;
        var start = cuts.PartStart(part, length);
        var k = Math.Clamp((int)Math.Ceiling((start - drift) * rate), 0, samples);
        while (k > 0 && cuts.PartAt((double)(k - 1) / rate, length) >= part)
            k--;
        while (k < samples && cuts.PartAt((double)k / rate, length) < part)
            k++;
        return k;
    }

    private static bool TrySeamPdeInterior(int sample, int last, int endK, int startK, out int j)
    {
        if (sample == 0 || sample == last)
        {
            j = endK;
            return true;
        }
        if (sample < startK)
        {
            j = endK + sample;
            return true;
        }
        if (sample > last - endK)
        {
            j = endK + (sample - last);
            return true;
        }
        j = 0;
        return false;
    }

    /// <summary>
    /// Bounded C2 velocity carry on [-window, 0]: 0 with zero slope and curvature at -window, 0 with slope 1 and zero
    /// curvature at 0. Velocity ramps from 0 to 1 over the last min(<see cref="OneSidedLeadFrames"/>, window / 3) frames
    /// via SmoothStep (peaking at -0.5 * lead) and returns smoothly to 0 over the rest of the window.
    /// </summary>
    private static float OneSidedCarryBefore(float offset, float window)
    {
        if (window <= 0 || offset <= -window || offset >= 0)
            return 0;
        var lead = MathF.Min(OneSidedLeadFrames, window / 3f);
        var peak = .5f * lead;
        if (offset < -lead)
            return -peak * Rise((offset + window) / (window - lead));
        var v = (offset + lead) / lead;
        return lead * (v * v * v * (1 - .5f * v) - .5f);
    }

    /// <summary>Integral of <see cref="Fall"/> from 0 to <paramref name="u"/>: rises from 0 to 0.5 with slope 1 at 0 and slope 0 at 1.</summary>
    private static double FallIntegral(double u)
    {
        var u2 = u * u;
        var u4 = u2 * u2;
        return u + u4 * (-2.5 + u * (3 - u));
    }

    /// <summary>Factors the strictly diagonally dominant M-matrix (1 + 2 tau[i]) x[i] - tau[i] x[i-1] - tau[i] x[i+1] once per join.</summary>
    private static void FactorTridiagonal(float[] tau, float[] c, float[] invDenom)
    {
        var n = tau.Length;
        for (var i = 0; i < n; i++)
        {
            var t = tau[i];
            var diag = 1 + 2 * t;
            var denom = i == 0 ? diag : diag + t * c[i - 1];
            invDenom[i] = 1f / denom;
            c[i] = i < n - 1 ? -t * invDenom[i] : 0;
        }
    }

    private static void SolveTridiagonal(float[] tau, float[] c, float[] invDenom, Vector3[] rhs, Vector3[] sol, Vector3[] d)
    {
        var n = tau.Length;
        d[0] = rhs[0] * invDenom[0];
        for (var i = 1; i < n; i++)
            d[i] = (rhs[i] + tau[i] * d[i - 1]) * invDenom[i];
        sol[n - 1] = d[n - 1];
        for (var i = n - 2; i >= 0; i--)
            sol[i] = d[i] - c[i] * sol[i + 1];
    }

    private static void SolveTridiagonal(float[] tau, float[] c, float[] invDenom, float[] rhs, float[] sol, float[] d)
    {
        var n = tau.Length;
        d[0] = rhs[0] * invDenom[0];
        for (var i = 1; i < n; i++)
            d[i] = (rhs[i] + tau[i] * d[i - 1]) * invDenom[i];
        sol[n - 1] = d[n - 1];
        for (var i = n - 2; i >= 0; i--)
            sol[i] = d[i] - c[i] * sol[i + 1];
    }

    /// <summary>Implicit Riemannian heat smoothing over interior samples of <paramref name="q"/> with boundaries pinned.</summary>
    private static void SmoothRotation(Quaternion[] q, Quaternion[] prev, Vector3[] steps, float[] tau, float[] c, float[] invDenom,
        Vector3[] rhs, Vector3[] sol, Vector3[] d)
    {
        var m = q.Length;
        var first = q[0];
        var varies = false;
        for (var j = 1; j < m; j++)
            if (q[j] != first && q[j] != -first)
            {
                varies = true;
                break;
            }
        if (!varies)
            return;
        var n = tau.Length;
        for (var pass = 0; pass < PdePasses; pass++)
        {
            Array.Copy(q, prev, m);
            for (var it = 0; it < PdeIterations; it++)
            {
                for (var j = 0; j < m - 1; j++)
                    steps[j] = Log(MotionEvaluator.Align(q[j + 1], q[j]) * Quaternion.Conjugate(q[j]));
                for (var idx = 0; idx < n; idx++)
                {
                    var j = idx + 1;
                    var fidelity = Log(MotionEvaluator.Align(q[j], prev[j]) * Quaternion.Conjugate(prev[j]));
                    rhs[idx] = tau[idx] * (steps[j] - steps[j - 1]) - fidelity;
                }
                SolveTridiagonal(tau, c, invDenom, rhs, sol, d);
                for (var idx = 0; idx < n; idx++)
                    q[idx + 1] = Quaternion.Normalize(Exp(sol[idx]) * q[idx + 1]);
            }
        }
    }

    /// <summary>Implicit heat smoothing over interior samples of <paramref name="v"/> with boundaries pinned.</summary>
    private static void SmoothVector(Vector3[] v, float[] tau, float[] c, float[] invDenom, Vector3[] rhs, Vector3[] sol, Vector3[] d)
    {
        var m = v.Length;
        var first = v[0];
        var varies = false;
        for (var j = 1; j < m; j++)
            if (v[j] != first)
            {
                varies = true;
                break;
            }
        if (!varies)
            return;
        var n = tau.Length;
        for (var pass = 0; pass < PdePasses; pass++)
        {
            for (var idx = 0; idx < n; idx++)
            {
                var j = idx + 1;
                rhs[idx] = tau[idx] * (v[j - 1] - 2 * v[j] + v[j + 1]);
            }
            SolveTridiagonal(tau, c, invDenom, rhs, sol, d);
            for (var idx = 0; idx < n; idx++)
                v[idx + 1] += sol[idx];
        }
    }

    /// <summary>Implicit heat smoothing over interior samples of scalar track <paramref name="v"/> with boundaries pinned.</summary>
    private static void SmoothScalar(float[] v, float[] tau, float[] c, float[] invDenom, float[] rhs, float[] sol, float[] d)
    {
        var m = v.Length;
        var first = v[0];
        var varies = false;
        for (var j = 1; j < m; j++)
            if (v[j] != first)
            {
                varies = true;
                break;
            }
        if (!varies)
            return;
        var n = tau.Length;
        for (var pass = 0; pass < PdePasses; pass++)
        {
            for (var idx = 0; idx < n; idx++)
            {
                var j = idx + 1;
                rhs[idx] = tau[idx] * (v[j - 1] - 2 * v[j] + v[j + 1]);
            }
            SolveTridiagonal(tau, c, invDenom, rhs, sol, d);
            for (var idx = 0; idx < n; idx++)
                v[idx + 1] += sol[idx];
        }
    }

    /// <summary>The rotation vector of a rotation, the short way round: its axis scaled by its angle in radians.</summary>
    internal static Vector3 Log(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        if (q.W < 0)
            q = -q;
        var sin = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z);
        if (sin < 1e-7f)
            return new Vector3(q.X, q.Y, q.Z) * 2;
        var angle = 2 * MathF.Atan2(sin, q.W);
        return new Vector3(q.X, q.Y, q.Z) * (angle / sin);
    }

    /// <summary>The rotation of a rotation vector: the inverse of <see cref="Log"/>.</summary>
    internal static Quaternion Exp(Vector3 v)
    {
        var angle = v.Length();
        if (angle < 1e-7f)
            return Quaternion.Normalize(new Quaternion(v * .5f, 1));
        var half = angle / 2;
        return new Quaternion(v * (MathF.Sin(half) / angle), MathF.Cos(half));
    }

    /// <summary>
    /// One blend part's motion: decelerates out of the part before over <paramref name="carry"/> frames into a coasted
    /// pose, glides at constant speed along the geodesic to the part after's lead-in pose, and accelerates into the part
    /// after over <paramref name="carry"/> frames. Composing the three rotations on SO(3) keeps both edges exact in pose
    /// and velocity and keeps excursion bounded by half the carry times each edge speed at any part length.
    /// </summary>
    private sealed class Fill(double at, double frames, double carry, MotionTransform[] start, float[] startFloats)
    {
        private readonly double coast = .5 * carry, cruiseSpan = frames - carry;

        public double End => at + frames;
        public readonly Quaternion[] StartCoast = new Quaternion[start.Length];
        public readonly Vector3[] PositionMid = new Vector3[start.Length], RotationMid = new Vector3[start.Length], ScaleMid = new Vector3[start.Length];
        public readonly Vector3[] PositionIn = new Vector3[start.Length], RotationIn = new Vector3[start.Length], ScaleIn = new Vector3[start.Length];
        public readonly Vector3[] PositionOut = new Vector3[start.Length], RotationOut = new Vector3[start.Length], ScaleOut = new Vector3[start.Length];
        public readonly float[] FloatMid = new float[startFloats.Length], FloatIn = new float[startFloats.Length], FloatOut = new float[startFloats.Length];

        public bool Contains(double o, double drift) => frames > 0 && o >= at - drift && o < at + frames - drift;

        /// <summary>Puts the blend's pose for output frame <paramref name="o"/> in place of the motion's.</summary>
        public void Play(double o, MotionTransform[] pose, float[] floats)
        {
            var t = Math.Clamp(o - at, 0, frames);
            var inLeft = carry > 0 && t < carry;
            var rem = frames - t;
            var inRight = carry > 0 && rem < carry;
            var i0D = inLeft ? carry * FallIntegral(t / carry) : coast;
            var j1D = inRight ? coast - carry * FallIntegral(rem / carry) : 0;
            var alphaD = cruiseSpan > 0 ? Math.Clamp((t - i0D - j1D) / cruiseSpan, 0, 1) : 0;
            float i0 = (float)i0D, j1 = (float)j1D, alpha = (float)alphaD;

            for (var i = 0; i < pose.Length; i++)
            {
                var from = start[i];
                Quaternion q;
                if (inLeft)
                    q = i0 != 0 && RotationIn[i] != Vector3.Zero ? Exp(RotationIn[i] * i0) * from.Rotation : from.Rotation;
                else
                    q = StartCoast[i];
                if (alpha != 0 && RotationMid[i] != Vector3.Zero)
                    q = Exp(RotationMid[i] * alpha) * q;
                if (j1 != 0 && RotationOut[i] != Vector3.Zero)
                    q = Exp(RotationOut[i] * j1) * q;
                pose[i] = new MotionTransform(
                    from.Position + PositionIn[i] * i0 + PositionMid[i] * alpha + PositionOut[i] * j1,
                    Quaternion.Normalize(q),
                    from.Scale + ScaleIn[i] * i0 + ScaleMid[i] * alpha + ScaleOut[i] * j1);
            }
            for (var f = 0; f < floats.Length; f++)
                floats[f] = startFloats[f] + FloatIn[f] * i0 + FloatMid[f] * alpha + FloatOut[f] * j1;
        }
    }
}
