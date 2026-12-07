using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The blend Close loop and Match startup to loop share. First, the seam gap (last sample to first, or to a match's Pose)
/// is spread across the blend window as one unified quintic ease with no halt at the seam. Then Smooth seam calms
/// speed changes across the seam without overshoot: for a two-sided seam (Centered Close loop), a variable-diffusivity
/// implicit Riemannian heat PDE solves on a constant-shifted view of the seam window (decoupled from the gap ease) and
/// re-composes the quintic offset; for a one-sided seam (Before, After, or Match startup to loop), a bounded C2 velocity
/// term carries the other side's speed into the seam. Rotations are turn vectors composed on the left, positions plain
/// vectors. Pure managed code: the bake and Live use it alike.
/// </summary>
internal static class SeamBlend
{
    /// <summary>
    /// The frames a seam blend changes, on an axis running through the seam: the end side's frames as they are, the start
    /// side's plus the clip's length, the seam at <see cref="At"/>. The gap is spread as one ease over
    /// [<see cref="From"/>, <see cref="To"/>]; the frames in (<see cref="Out"/>, <see cref="In"/>)
    /// (<c>From &lt;= Out &lt;= At &lt;= In &lt;= To</c>) are smoothed.
    /// </summary>
    internal readonly record struct Span(float From, float Out, float At, float In, float To);

    /// <summary>How a close's Smooth seam splits between the sides: Centered ceil(Seam / 2) at the end and floor at the start, Before all at the end, After all at the start.</summary>
    internal static (int End, int Start) Sides(MotionFix fix) => fix.Placement switch
    {
        JoinPlacement.Before => (fix.Seam, 0),
        JoinPlacement.After => (0, fix.Seam),
        _ => ((fix.Seam + 1) / 2, fix.Seam / 2),
    };

    /// <summary>
    /// A Close loop's span on a clip <paramref name="end"/> frames long: <see cref="MotionFixes.CloseSpans"/>' sides, the
    /// end side running to the last sample rather than the rounded end, and the layer's Seam clamped to each side
    /// (<see cref="Sides"/>).
    /// </summary>
    internal static Span ForClose(MotionLayer layer, float end)
    {
        var (endSpan, startSpan) = MotionFixes.CloseSpans(layer, end);
        var (endSeam, startSeam) = layer.Fix is { } fix ? Sides(fix) : (0, 0);
        var hasEnd = endSpan.End > endSpan.Start;
        var hasStart = startSpan.End > startSpan.Start;
        var from = hasEnd ? Math.Min(endSpan.Start, end) : end;
        var to = hasStart ? end + startSpan.End : end;
        return new Span(from, end - Math.Min(endSeam, end - from), end, end + Math.Min(startSeam, to - end), to);
    }

    /// <summary>A match's span: <see cref="MotionFixes.MatchSpan"/>'s start to the clip's last sample, the last Seam frames smoothed.</summary>
    internal static Span ForMatch(MotionLayer layer, MotionClip clip, float end)
    {
        var at = clip.Frame(clip.Samples - 1);
        var from = Math.Min(MotionFixes.MatchSpan(layer, end).Start, at);
        var seam = layer.Fix?.Seam ?? 0;
        return new Span(from, at - Math.Min(seam, at - from), at, at, at);
    }

    /// <summary>
    /// Blends one bone. <paramref name="target"/> null: a loop; the gap is the last sample to the first and the seam's
    /// start side is the clip's own start. Set: a match; the gap is the last sample to its Pose, the out-side target moves
    /// by (Next - Pose) a frame, and only the end side changes. The closed result is computed in full and each changed
    /// sample goes <paramref name="amount"/> of the way from the arriving motion to it; at full amount a loop's last sample
    /// is then its first. Only the samples around the span are read and written.
    /// </summary>
    internal static void Apply(MotionClip clip, int bone, Span span, bool rotate, bool move, float amount,
        (BoneTransform Pose, BoneTransform Next)? target = null)
    {
        var last = clip.Samples - 1;
        var length = last >= 1 ? clip.Frame(last) : 0;
        if (last < 1 || length <= 0 || !rotate && !move)
            return;
        amount = Math.Clamp(amount, 0, 1);
        const float tolerance = MotionEvaluator.FrameTolerance;
        var step = length / last;

        var arriving = new Arrived(clip, bone, span, target == null);
        var current = Quaternion.Normalize(arriving[last].Rotation);
        var aim = Quaternion.Normalize(target?.Pose.Rotation ?? arriving[0].Rotation);
        var turnGap = MotionCutter.Log(MotionEvaluator.Align(aim, current) * Quaternion.Inverse(current));
        var moveGap = (target?.Pose.Position ?? arriving[0].Position) - arriving[last].Position;

        var endFrames = span.At - span.From;
        var startFrames = target == null ? span.To - span.At : 0;
        var total = endFrames + startFrames;
        if (total <= 0)
            return;
        var frSeam = MotionCutter.Rise(Math.Clamp(endFrames / total, 0, 1));

        // Step 1: unified single-quintic gap spread over [From, To], continuous in value, speed and acceleration at the seam.
        float EndPart(float frame) => endFrames > 0 && frame >= span.From - tolerance
            ? MotionCutter.Rise(Math.Clamp((frame - span.From) / total, 0, 1)) : 0;
        float StartPart(float frame) => startFrames > 0 && frame + length <= span.To + tolerance
            ? MotionCutter.Rise(Math.Clamp((frame + length - span.From) / total, 0, 1)) - 1 : 0;

        // Step 2: decoupled seam smoothing on the constant-shifted C0 curves (avoiding quintic curvature leakage).
        var endSeam = span.At - span.Out;
        var startSeam = target == null ? span.In - span.At : 0;
        var width = endSeam + startSeam;
        var qEndShift = MotionCutter.Exp(turnGap * frSeam);
        var qStartShift = MotionCutter.Exp(turnGap * (frSeam - 1));

        // Two-sided state (Centered loop with Seam >= 2): solved over samples [-endK .. +startK].
        var usePde = false;
        int endK = 0, startK = 0;
        Quaternion[]? qf = null;
        Vector3[]? pf = null;

        // One-sided state (Before, After, Match, or 1-frame Centered seam).
        var useOneSided = false;
        var isEnd = false;
        float sideWidth = 0;
        Vector3 dvR = Vector3.Zero, dvP = Vector3.Zero;

        if (width > tolerance)
        {
            if (target == null && endSeam > tolerance && startSeam > tolerance)
            {
                endK = Math.Min((int)MathF.Ceiling(endSeam / step - tolerance), last);
                startK = Math.Min((int)MathF.Ceiling(startSeam / step - tolerance), last);
                if (endK + startK > last)
                {
                    endK = Math.Clamp((int)MathF.Round(last * (endSeam / width)), 1, Math.Max(1, last - 1));
                    startK = Math.Max(0, last - endK);
                }
                if (endK > 0 && startK > 0)
                {
                    usePde = true;
                    SolveTwoSidedPde(arriving, last, width, step, endK, startK, rotate, move, qEndShift, qStartShift, moveGap, frSeam, out qf, out pf);
                }
            }
            if (!usePde)
            {
                useOneSided = true;
                isEnd = endSeam > tolerance;
                sideWidth = isEnd ? endSeam : startSeam;
                ComputeOneSidedVelocity(clip, arriving, last, length, step, isEnd, sideWidth, rotate, move,
                    EndPart, StartPart, qEndShift, qStartShift, turnGap, moveGap, frSeam, target, out dvR, out dvP);
            }
        }

        // Step 3: combine Steps 1 and 2, blend by Amount, and write only samples touched by the span.
        for (var i = 0; i <= last; i = i == arriving.StartTo ? Math.Max(i + 1, arriving.EndFrom) : i + 1)
        {
            var frame = clip.Frame(i);
            var value = arriving[i];
            var rotation = Quaternion.Normalize(value.Rotation);
            Quaternion closedRotation = rotation;
            Vector3 closedPosition = value.Position;
            var changed = false;

            if (usePde && TryPdeOffset(i, last, endK, startK, out var k, out var j))
            {
                changed = true;
                var dp = MotionCutter.Rise(Math.Clamp((length + k * step - span.From) / total, 0, 1)) - frSeam;
                if (rotate)
                    closedRotation = Quaternion.Normalize(MotionCutter.Exp(turnGap * dp) * qf![j]);
                if (move)
                    closedPosition = pf![j] + moveGap * dp;
            }
            else if (useOneSided && isEnd && frame > span.At - sideWidth + tolerance && frame < span.At - tolerance)
            {
                changed = true;
                var s = (frame - (span.At - sideWidth)) / sideWidth;
                var w = sideWidth * CarryIn(s);
                var dp = MotionCutter.Rise(Math.Clamp((frame - span.From) / total, 0, 1)) - frSeam;
                if (rotate)
                    closedRotation = Quaternion.Normalize(MotionCutter.Exp(turnGap * dp) * MotionCutter.Exp(dvR * w) * Quaternion.Normalize(qEndShift * rotation));
                if (move)
                    closedPosition = value.Position + moveGap * frSeam + dvP * w + moveGap * dp;
            }
            else if (useOneSided && !isEnd && frame > tolerance && frame < sideWidth - tolerance)
            {
                changed = true;
                var s = frame / sideWidth;
                var w = -sideWidth * CarryOut(s);
                var dp = MotionCutter.Rise(Math.Clamp((frame + length - span.From) / total, 0, 1)) - frSeam;
                if (rotate)
                    closedRotation = Quaternion.Normalize(MotionCutter.Exp(turnGap * dp) * MotionCutter.Exp(dvR * w) * Quaternion.Normalize(qStartShift * rotation));
                if (move)
                    closedPosition = value.Position + moveGap * (frSeam - 1) + dvP * w + moveGap * dp;
            }
            else
            {
                var part = EndPart(frame) + StartPart(frame);
                if (part != 0)
                {
                    changed = true;
                    if (rotate)
                        closedRotation = Quaternion.Normalize(MotionCutter.Exp(turnGap * part) * rotation);
                    if (move)
                        closedPosition = value.Position + moveGap * part;
                }
            }

            if (!changed)
                continue;
            if (rotate)
                value = value with { Rotation = amount >= 1 ? MotionEvaluator.Align(closedRotation, rotation) : MotionEvaluator.Slerp(rotation, closedRotation, amount) };
            if (move)
                value = value with { Position = amount >= 1 ? closedPosition : Vector3.Lerp(value.Position, closedPosition, amount) };
            clip.Set(i, bone, value);
        }

        // At full amount a loop's last sample is its first, as the game wraps it, on its neighbour's hemisphere.
        if (target == null && amount >= 1)
        {
            var first = clip.Get(0, bone);
            var value = clip.Get(last, bone);
            if (rotate)
                value = value with { Rotation = MotionEvaluator.Align(first.Rotation, clip.Get(last - 1, bone).Rotation) };
            if (move)
                value = value with { Position = first.Position };
            clip.Set(last, bone, value);
        }
    }

    /// <summary>
    /// 0 at both ends, its slope 0 at the start and 1 at the end: carries a speed into the seam. A cubic, so the speed changes
    /// steadily over the Smooth seam frames; a quintic does most of it in the last sample or two, a kink of its own.
    /// </summary>
    private static float CarryIn(float s) => s * s * (s - 1);

    /// <summary>0 at both ends, its slope 1 at the start and 0 at the end: carries a speed out of the seam, as <see cref="CarryIn"/>.</summary>
    private static float CarryOut(float s) => s * (1 - s) * (1 - s);

    private static bool TryPdeOffset(int sample, int last, int endK, int startK, out int k, out int j)
    {
        if (sample == 0 || sample == last)
        {
            k = 0;
            j = endK;
            return true;
        }
        if (sample < startK)
        {
            k = sample;
            j = endK + k;
            return true;
        }
        if (sample > last - endK)
        {
            k = sample - last;
            j = endK + k;
            return true;
        }
        k = 0;
        j = 0;
        return false;
    }

    /// <summary>
    /// Variable-diffusivity implicit Riemannian heat PDE over interior samples [-endK + 1 .. startK - 1] with
    /// boundaries pinned at -endK and +startK. Diffusivity scales as sin^2(pi * u), giving a strictly diagonally
    /// dominant M-matrix per pass with guaranteed zero overshoot on any bone (including rapid oscillators).
    /// </summary>
    private static void SolveTwoSidedPde(Arrived arriving, int last, float width, float step, int endK, int startK,
        bool rotate, bool move, Quaternion qEndShift, Quaternion qStartShift, Vector3 moveGap, float frSeam,
        out Quaternion[]? qOut, out Vector3[]? pOut)
    {
        const int passes = 4, gnIterations = 2;
        var m = endK + startK + 1;
        var n = m - 2;
        var sigmaK = MathF.Max(.35f, .25f * width) / step;
        var tau = new float[n];
        for (var idx = 0; idx < n; idx++)
        {
            var bell = MathF.Sin(MathF.PI * (idx + 1) / (m - 1));
            tau[idx] = sigmaK * sigmaK / (2 * passes) * bell * bell;
        }

        qOut = rotate ? new Quaternion[m] : null;
        pOut = move ? new Vector3[m] : null;
        for (var j = 0; j < m; j++)
        {
            var k = j - endK;
            var s = k < 0 ? last + k : k;
            var v = arriving[s];
            if (rotate)
                qOut![j] = Quaternion.Normalize((k < 0 ? qEndShift : qStartShift) * Quaternion.Normalize(v.Rotation));
            if (move)
                pOut![j] = v.Position + moveGap * (k < 0 ? frSeam : frSeam - 1);
        }

        var rhs = new Vector3[n];
        var sol = new Vector3[n];
        var scratchC = new float[n];
        var scratchD = new Vector3[n];

        if (rotate)
        {
            var qf = qOut!;
            var qPrev = new Quaternion[m];
            var steps = new Vector3[m - 1];
            for (var pass = 0; pass < passes; pass++)
            {
                Array.Copy(qf, qPrev, m);
                for (var gn = 0; gn < gnIterations; gn++)
                {
                    for (var j = 0; j < m - 1; j++)
                        steps[j] = MotionCutter.Log(MotionEvaluator.Align(qf[j + 1], qf[j]) * Quaternion.Inverse(qf[j]));
                    for (var idx = 0; idx < n; idx++)
                    {
                        var j = idx + 1;
                        var fidelity = MotionCutter.Log(MotionEvaluator.Align(qf[j], qPrev[j]) * Quaternion.Inverse(qPrev[j]));
                        rhs[idx] = tau[idx] * (steps[j] - steps[j - 1]) - fidelity;
                    }
                    SolveTridiagonal(tau, rhs, sol, scratchC, scratchD);
                    for (var idx = 0; idx < n; idx++)
                        qf[idx + 1] = Quaternion.Normalize(MotionCutter.Exp(sol[idx]) * qf[idx + 1]);
                }
            }
        }

        if (move)
        {
            var pf = pOut!;
            for (var pass = 0; pass < passes; pass++)
            {
                for (var idx = 0; idx < n; idx++)
                {
                    var j = idx + 1;
                    rhs[idx] = tau[idx] * (pf[j - 1] - 2 * pf[j] + pf[j + 1]);
                }
                SolveTridiagonal(tau, rhs, sol, scratchC, scratchD);
                for (var idx = 0; idx < n; idx++)
                    pf[idx + 1] += sol[idx];
            }
        }
    }

    /// <summary>Solves the strictly diagonally dominant M-matrix system (1 + 2 tau[i]) x[i] - tau[i] x[i-1] - tau[i] x[i+1] = rhs[i] with zero Dirichlet boundaries.</summary>
    private static void SolveTridiagonal(float[] tau, Vector3[] rhs, Vector3[] solution, float[] c, Vector3[] d)
    {
        var n = tau.Length;
        for (var i = 0; i < n; i++)
        {
            var t = tau[i];
            var diag = 1 + 2 * t;
            if (i == 0)
            {
                c[0] = n > 1 ? -t / diag : 0;
                d[0] = rhs[0] / diag;
            }
            else
            {
                var denom = diag + t * c[i - 1];
                c[i] = i < n - 1 ? -t / denom : 0;
                d[i] = (rhs[i] + t * d[i - 1]) / denom;
            }
        }
        solution[n - 1] = d[n - 1];
        for (var i = n - 2; i >= 0; i--)
            solution[i] = d[i] - c[i] * solution[i + 1];
    }

    /// <summary>
    /// Computes the decoupled velocity change across a one-sided seam (Before, After, Match, or 1-frame Centered seam)
    /// and clamps peak displacement (4/27 * width * |dv|, <see cref="CarryIn"/>'s peak) to half the bone's step path length across the seam window.
    /// </summary>
    private static void ComputeOneSidedVelocity(MotionClip clip, Arrived arriving, int last, float length, float step,
        bool isEnd, float sideWidth, bool rotate, bool move, Func<float, float> endPart, Func<float, float> startPart,
        Quaternion qEndShift, Quaternion qStartShift, Vector3 turnGap, Vector3 moveGap, float frSeam,
        (BoneTransform Pose, BoneTransform Next)? target, out Vector3 dvR, out Vector3 dvP)
    {
        const float tolerance = MotionEvaluator.FrameTolerance;
        const float peakFactor = 4f / 27f;
        const float minTurnTravel = MathF.PI / 180;
        const float minMoveTravel = 2e-3f;

        (Quaternion R, Vector3 P) EndShifted(int i)
        {
            var v = arriving[i];
            return (Quaternion.Normalize(qEndShift * Quaternion.Normalize(v.Rotation)), v.Position + moveGap * frSeam);
        }
        (Quaternion R, Vector3 P) StartShifted(int i)
        {
            var v = arriving[i];
            return (Quaternion.Normalize(qStartShift * Quaternion.Normalize(v.Rotation)), v.Position + moveGap * (frSeam - 1));
        }

        var (qe0, pe0) = EndShifted(last);
        var (qe1, pe1) = EndShifted(last - 1);
        var veR = MotionCutter.Log(MotionEvaluator.Align(qe0, qe1) * Quaternion.Inverse(qe1)) / step;
        var veP = (pe0 - pe1) / step;
        if (last >= 2)
        {
            var (qe2, pe2) = EndShifted(last - 2);
            var veR2 = MotionCutter.Log(MotionEvaluator.Align(qe1, qe2) * Quaternion.Inverse(qe2)) / step;
            var veP2 = (pe1 - pe2) / step;
            veR = 1.5f * veR - .5f * veR2;
            veP = 1.5f * veP - .5f * veP2;
        }

        Vector3 vsR, vsP;
        if (target is { } landing)
        {
            var qAim = Quaternion.Normalize(landing.Pose.Rotation);
            vsR = MotionCutter.Log(MotionEvaluator.Align(Quaternion.Normalize(landing.Next.Rotation), qAim) * Quaternion.Inverse(qAim));
            vsP = landing.Next.Position - landing.Pose.Position;
        }
        else
        {
            var (qs0, ps0) = StartShifted(0);
            var (qs1, ps1) = StartShifted(1);
            vsR = MotionCutter.Log(MotionEvaluator.Align(qs1, qs0) * Quaternion.Inverse(qs0)) / step;
            vsP = (ps1 - ps0) / step;
            if (last >= 2)
            {
                var (qs2, ps2) = StartShifted(2);
                var vsR2 = MotionCutter.Log(MotionEvaluator.Align(qs2, qs1) * Quaternion.Inverse(qs1)) / step;
                var vsP2 = (ps2 - ps1) / step;
                vsR = 1.5f * vsR - .5f * vsR2;
                vsP = 1.5f * vsP - .5f * vsP2;
            }
        }

        dvR = rotate ? vsR - veR : Vector3.Zero;
        dvP = move ? vsP - veP : Vector3.Zero;

        float travelR = 0, travelP = 0;
        var i0 = isEnd ? Math.Max(0, (int)MathF.Floor((length - sideWidth) / step + tolerance)) : 0;
        var i1 = isEnd ? last : Math.Min(last, (int)MathF.Ceiling(sideWidth / step - tolerance));
        if (i1 > i0)
        {
            (Quaternion R, Vector3 P) SpreadPose(int i)
            {
                var v = arriving[i];
                var q = Quaternion.Normalize(v.Rotation);
                var part = isEnd ? endPart(clip.Frame(i)) : startPart(clip.Frame(i));
                return (part == 0 ? q : Quaternion.Normalize(MotionCutter.Exp(turnGap * part) * q), v.Position + moveGap * part);
            }
            var prev = SpreadPose(i0);
            for (var i = i0 + 1; i <= i1; i++)
            {
                var next = SpreadPose(i);
                if (rotate)
                    travelR += MotionCutter.Log(MotionEvaluator.Align(next.R, prev.R) * Quaternion.Inverse(prev.R)).Length();
                if (move)
                    travelP += Vector3.Distance(prev.P, next.P);
                prev = next;
            }
        }

        if (rotate)
        {
            var capR = .5f * MathF.Max(travelR, minTurnTravel);
            var peakR = peakFactor * sideWidth * dvR.Length();
            if (peakR > capR && peakR > 0)
                dvR *= capR / peakR;
        }
        if (move)
        {
            var capP = .5f * MathF.Max(travelP, minMoveTravel);
            var peakP = peakFactor * sideWidth * dvP.Length();
            if (peakP > capP && peakP > 0)
                dvP *= capP / peakP;
        }
    }

    /// <summary>
    /// A bone's samples as they arrived, read where a blend over a <see cref="Span"/> reads or writes them: from the clip's
    /// first sample through two frames past the span's start side (at least the first three for a loop, only the first for a
    /// match), and from two frames before its end side (at least the last three) through the last. One piece when the two meet.
    /// </summary>
    private readonly struct Arrived
    {
        private readonly MotionTransform[] start, end;

        /// <summary>The start piece's last sample.</summary>
        public int StartTo { get; }

        /// <summary>The end piece's first sample; past the clip's last when there is one piece.</summary>
        public int EndFrom { get; }

        public Arrived(MotionClip clip, int bone, Span span, bool loop)
        {
            var last = clip.Samples - 1;
            var length = clip.Frame(last);
            var (startTo, endFrom) = (last, last + 1);
            if (length > 0)
            {
                var startFrame = Math.Max(span.To, span.In) - length + 2;
                var endFrame = Math.Min(span.From, span.Out) - 2;
                var minStart = loop ? Math.Min(last, 2) : 0;
                var maxEnd = Math.Max(0, last - 2);
                var startSample = loop ? Math.Max(minStart, (int)MathF.Ceiling(startFrame / length * last) + 1) : 0;
                var endSample = Math.Min(maxEnd, (int)MathF.Floor(endFrame / length * last) - 1);
                if (endSample > startSample + 1)
                    (startTo, endFrom) = (Math.Clamp(startSample, 0, last), Math.Clamp(endSample, 0, last));
            }
            (StartTo, EndFrom) = (startTo, endFrom);
            start = new MotionTransform[startTo + 1];
            end = new MotionTransform[Math.Max(0, last - endFrom + 1)];
            for (var i = 0; i <= startTo; i++)
                start[i] = clip.Get(i, bone);
            for (var i = endFrom; i <= last; i++)
                end[i - endFrom] = clip.Get(i, bone);
        }

        public MotionTransform this[int i] => i <= StartTo ? start[i] : end[i - EndFrom];
    }
}
