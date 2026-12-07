using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Audio;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// How a sound moves the mouth, per timeline frame: how far it opens (0 to 1), and how much of each lip sync shape plays then
/// (<see cref="Shapes"/> values a frame, in <see cref="ShapeOf"/>'s order: A, E, Ee, O, Oo, M, then Hiss), already scaled by the opening.
/// </summary>
internal sealed record LipSyncCurve(ImmutableArray<float> Open, ImmutableArray<float> Amounts)
{
    /// <summary>Values a frame in <see cref="Amounts"/>: A, E, Ee, O, Oo and M (as <see cref="MouthShape"/>), then Hiss.</summary>
    public const int Shapes = 7, Hiss = 6;

    public int Frames => Open.Length;

    /// <summary>The mouth shape at <paramref name="index"/> of a frame's values; Hiss has none.</summary>
    public static MouthShape ShapeOf(int index) => (MouthShape)(index + 1);

    /// <summary>How much of the value <paramref name="index"/> frame <paramref name="frame"/> plays.</summary>
    public float At(int frame, int index) => Amounts[frame * Shapes + index];
}

/// <summary>
/// Turns decoded audio into a <see cref="LipSyncCurve"/> (lip sync analysis 3, tuned on the user's own sounds 2026-12-06). Dalamud-free.
/// <list type="bullet">
/// <item>Loudness against the sound's own loud level opens the mouth, so its volume doesn't matter.</item>
/// <item>Voiced frames (autocorrelation) get F1 and F2 from LPC roots, tracked across each voiced stretch, and play the vowel nearest them,
/// or M where they sit at a hum's. A frame whose only low resonance is the voice's own pitch has its jaw closed: M, or Oo or Ee by F2.</item>
/// <item>Short unvoiced frames mostly above 4 kHz hiss; breaths and frames with no reading play a small A; short drops inside loud
/// stretches press the lips (M).</item>
/// </list>
/// </summary>
internal static class LipSyncAudio
{
    /// <summary>The longest a face clip can play: frames past this get no lips.</summary>
    public const int MaxFrames = TimelineDocument.MaxFrames;

    private const int Fps = TimelineDocument.Fps;
    // Frames this far under the sound's loud level keep the mouth closed; the level counts only frames above the floor.
    private const float RangeDb = 30, FloorDb = -60, LoudPercentile = .95f;
    private const double AttackSeconds = .015, ReleaseSeconds = .080;
    // Voicing and formants come from a 40 ms window of the sound brought down to about 11 kHz.
    private const double WindowSeconds = .040, TargetRate = 11025;
    private const int Order = 12, DownsampleTaps = 63;
    private const float VoicedStrength = .35f, PitchLow = 70, PitchHigh = 500;
    // Pitch is the shortest lag whose correlation reaches this share of the best: a period's multiples correlate nearly as well.
    private const double OctaveShare = .9;
    // A voice whose strongly voiced frames sit above FemalePitch has its vowel centres raised by FemaleRaise.
    private const float StrongVoicing = .8f, FemalePitch = 165, FemaleRaise = 1.15f;
    // Formant resonances wider than these (Hz) are not formants.
    private const float MaxBandwidthF1 = 400, MaxBandwidthF2 = 500;
    // Vowel centres (F1, F2 in Hz) for a low voice, and how far (natural log) a formant may sit off a centre for about half membership.
    private static readonly (float F1, float F2)[] Vowels = [(750, 1250), (500, 1850), (300, 2250), (520, 900), (330, 820)];
    private const int A = 0, Ee = 2, Oo = 4, M = 5;
    private const float SpreadF1 = .22f, SpreadF2 = .18f;
    // A hum's low resonance and central F2 for a low voice: a reading near it plays M (the user's closed-mouth moans, 2026-12-06).
    private const float HumF1 = 360, HumF2 = 1650, HumSpreadF1 = .14f, HumSpreadF2 = .3f;
    // F1 tracking inside a voiced stretch: median window and outlier distance (natural log). A frame is closed with at least
    // MinClosedReads of the window's reads finding F1 only on the pitch, and most of them.
    private const int TrackWindow = 7, MinClosedReads = 3;
    private const float OutlierLog = .25f;
    // Hiss: unvoiced, this share of its energy above HissFrom Hz, at most HissMaxFrames long (longer is a breath).
    private const float HissShare = .7f, HissFrom = 4000;
    private const int HissMaxFrames = 12;
    // Short gaps (b, p, m, catch breaths): 2 to 6 frames over GapDb under both neighbours, which open at least GapLoud.
    private const int GapMin = 2, GapMax = 6;
    private const float GapDb = 20, GapLoud = .5f;
    // A vowel holds over HoldWindow frames; a breath plays BreathScale of a vowel, growing to a whole one by half voicing.
    private const int HoldWindow = 7;
    private const float BreathScale = .4f, BreathVoicing = .25f;
    // Shapes lead the sound by this many frames.
    private const int AnticipateFrames = 1;

    private enum Kind : byte { Silent, Hiss, Closed, Vowel, Unread, Breath, Held, Gap }

    /// <summary>How many timeline frames <paramref name="seconds"/> of sound covers, up to <see cref="MaxFrames"/>.</summary>
    public static int FrameCount(double seconds) =>
        (int)Math.Clamp(Math.Ceiling(seconds * TimelineDocument.Fps - 1e-6), 0, MaxFrames);

    public static LipSyncCurve Analyse(AudioClip clip)
    {
        var frames = FrameCount(clip.Seconds);
        var rate = clip.SampleRate;

        // Level, and the share of each frame's energy above HissFrom (a second-order low-pass taken off).
        var level = new float[frames];
        var high = new float[frames];
        var hissStep = Step(HissFrom, rate);
        float low1 = 0, low2 = 0;
        var sample = 0;
        for (var f = 0; f < frames; f++)
        {
            var end = (int)Math.Min((long)(f + 1) * rate / Fps, clip.Frames);
            double all = 0, above = 0;
            var count = 0;
            for (; sample < end; sample++, count++)
            {
                var x = Mono(clip, sample);
                low1 += hissStep * (x - low1);
                low2 += hissStep * (low1 - low2);
                var h = x - low2;
                all += x * x;
                above += h * h;
            }
            level[f] = count == 0 ? -120 : 10 * MathF.Log10((float)(all / count) + 1e-12f);
            high[f] = (float)(above / (all + 1e-12));
        }
        var loud = level.Where(db => db > FloorDb).Order().ToArray();
        var reference = loud.Length == 0 ? 0 : loud[Math.Min(loud.Length - 1, (int)(LoudPercentile * loud.Length))];
        var target = new float[frames];
        for (var f = 0; f < frames; f++)
            target[f] = loud.Length == 0 || level[f] <= FloorDb ? 0 : Math.Clamp((level[f] - (reference - RangeDb)) / RangeDb, 0, 1);

        // Voicing, pitch and formants on every frame above the floor.
        var factor = Math.Max(1, (int)Math.Round(rate / TargetRate));
        var lowRate = rate / (double)factor;
        var lowLength = clip.Frames / factor;
        var window = (int)(WindowSeconds * lowRate);
        double[] taps = factor == 1 ? [] : LowPassTaps(factor);
        var voicing = new float[frames];
        var pitch = new float[frames];
        var f1 = new float[frames];
        var f2 = new float[frames];
        var onPitch = new bool[frames];
        Array.Fill(pitch, float.NaN);
        Array.Fill(f1, float.NaN);
        Array.Fill(f2, float.NaN);
        for (var f = 0; f < frames; f++)
        {
            if (level[f] <= FloorDb)
                continue;
            var centre = (int)((f + .5) / Fps * lowRate);
            var start = Math.Clamp(centre - window / 2, 0, Math.Max(0, lowLength - window));
            var segment = Segment(clip, start, Math.Min(window, lowLength - start), factor, taps);
            (voicing[f], pitch[f]) = Voicing(segment, lowRate);
            (f1[f], f2[f], onPitch[f]) = Formants(segment, lowRate, voicing[f] >= VoicedStrength ? pitch[f] : float.NaN);
        }

        // Inside each voiced stretch: closed frames, then F1 and F2 tracked (outliers dropped, smoothed, gaps filled).
        var voicedRuns = Runs(Enumerable.Range(0, frames).Select(f => voicing[f] >= VoicedStrength && level[f] > FloorDb).ToArray()).ToList();
        var closed = new bool[frames];
        foreach (var (from, to) in voicedRuns)
            for (var f = from; f < to; f++)
            {
                int yes = 0, reads = 0;
                for (var g = Math.Max(from, f - TrackWindow / 2); g <= Math.Min(to - 1, f + TrackWindow / 2); g++)
                {
                    yes += onPitch[g] ? 1 : 0;
                    reads += onPitch[g] || !float.IsNaN(f1[g]) ? 1 : 0;
                }
                closed[f] = yes >= MinClosedReads && yes * 2 > reads;
            }
        foreach (var (from, to) in voicedRuns)
        {
            TrackFormant(f1, from, to);
            TrackFormant(f2, from, to);
            for (var f = from; f < to; f++)
                if (!float.IsNaN(f1[f]) && !(f2[f] > f1[f] + 150))
                    f2[f] = float.NaN;
        }

        // One voice per sound: a creaky stretch can read an octave low, so its own pitch doesn't decide.
        var strong = Enumerable.Range(0, frames).Where(f => voicing[f] >= StrongVoicing && !float.IsNaN(pitch[f])).Select(f => pitch[f]).Order().ToArray();
        var raise = strong.Length > 0 && strong[strong.Length / 2] > FemalePitch ? FemaleRaise : 1;

        // Each frame's kind and weights over A, E, Ee, O, Oo, M and Hiss.
        var weights = new float[frames][];
        var kind = new Kind[frames];
        var hissShare = HissShareAt(rate);
        for (var f = 0; f < frames; f++)
        {
            var w = new float[LipSyncCurve.Shapes];
            var voiced = voicing[f] >= VoicedStrength;
            if (target[f] <= 0)
                kind[f] = Kind.Silent;
            else if (!voiced && high[f] >= hissShare)
            {
                kind[f] = Kind.Hiss;
                w[LipSyncCurve.Hiss] = 1;
            }
            else if (voiced && closed[f] && !float.IsNaN(f2[f]))
            {
                // Jaw closed: F2 alone picks low Oo, central M (a hum, the user's ruling 2026-12-06) or high Ee.
                kind[f] = Kind.Closed;
                Normalise(w, [(Oo, Fit(f2[f], Vowels[Oo].F2 * raise, SpreadF2)), (M, Fit(f2[f], HumF2 * raise, HumSpreadF2)),
                    (Ee, Fit(f2[f], Vowels[Ee].F2 * raise, SpreadF2))], M);
            }
            else if (voiced && !float.IsNaN(f1[f]) && !float.IsNaN(f2[f]))
            {
                kind[f] = Kind.Vowel;
                var fits = new (int, double)[Vowels.Length + 1];
                for (var v = 0; v < Vowels.Length; v++)
                    fits[v] = (v, Fit(f1[f], Vowels[v].F1 * raise, SpreadF1) * Fit(f2[f], Vowels[v].F2 * raise, SpreadF2));
                fits[M] = (M, Fit(f1[f], HumF1 * raise, HumSpreadF1) * Fit(f2[f], HumF2 * raise, SpreadF2));
                Normalise(w, fits, A);
            }
            else
            {
                kind[f] = voiced ? Kind.Unread : Kind.Breath;
                w[A] = 1;
            }
            weights[f] = w;
        }

        // A voiced frame with no reading holds the shape before it (or after it, at a stretch's start).
        foreach (var (from, to) in Runs(kind.Select(k => k == Kind.Unread).ToArray()))
        {
            var source = from > 0 && kind[from - 1] is Kind.Vowel or Kind.Closed ? from - 1
                : to < frames && kind[to] is Kind.Vowel or Kind.Closed ? to : -1;
            if (source < 0)
                continue;
            for (var f = from; f < to; f++)
            {
                weights[f] = (float[])weights[source].Clone();
                kind[f] = Kind.Held;
            }
        }

        // Long hiss is a breath, not an "s".
        foreach (var (from, to) in Runs(kind.Select(k => k == Kind.Hiss).ToArray()))
            if (to - from > HissMaxFrames)
                for (var f = from; f < to; f++)
                {
                    kind[f] = Kind.Breath;
                    weights[f] = new float[LipSyncCurve.Shapes];
                    weights[f][A] = 1;
                }

        // A vowel holds: its weights averaged over a few frames inside each run of vowel frames.
        foreach (var (from, to) in Runs(kind.Select(k => k == Kind.Vowel).ToArray()))
        {
            var held = new float[to - from][];
            for (var f = from; f < to; f++)
            {
                var w = new float[LipSyncCurve.Shapes];
                var lo = Math.Max(from, f - HoldWindow / 2);
                var hi = Math.Min(to - 1, f + HoldWindow / 2);
                for (var g = lo; g <= hi; g++)
                    for (var v = 0; v <= M; v++)
                        w[v] += weights[g][v] / (hi - lo + 1);
                held[f - from] = w;
            }
            for (var f = from; f < to; f++)
                weights[f] = held[f - from];
        }

        // Short gaps press the lips.
        for (var f = 1; f < frames; f++)
        {
            for (var length = GapMin; length <= GapMax && f + length < frames; length++)
            {
                if (target[f - 1] < GapLoud || target[f + length] < GapLoud)
                    continue;
                var under = Math.Min(level[f - 1], level[f + length]) - GapDb;
                var all = true;
                for (var g = f; g < f + length; g++)
                    all &= level[g] < under;
                if (!all)
                    continue;
                for (var g = f; g < f + length; g++)
                {
                    weights[g] = new float[LipSyncCurve.Shapes];
                    weights[g][M] = 1;
                    kind[g] = Kind.Gap;
                }
                break;
            }
        }

        // A 3-frame median on each weight, then a 1-2-3-2-1 crossfade, so a shape changes over about 100 ms.
        var median = new float[frames][];
        for (var f = 0; f < frames; f++)
        {
            var w = new float[LipSyncCurve.Shapes];
            for (var p = 0; p < w.Length; p++)
            {
                var a = weights[Math.Max(0, f - 1)][p];
                var b = weights[f][p];
                var c = weights[Math.Min(frames - 1, f + 1)][p];
                w[p] = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
            }
            var sum = w.Sum();
            if (sum > 0)
                for (var p = 0; p < w.Length; p++)
                    w[p] /= sum;
            median[f] = w;
        }
        ReadOnlySpan<int> fade = [1, 2, 3, 2, 1];
        var faded = new float[frames][];
        for (var f = 0; f < frames; f++)
        {
            var w = new float[LipSyncCurve.Shapes];
            float total = 0;
            for (var i = 0; i < fade.Length; i++)
            {
                var g = f + i - fade.Length / 2;
                if (g < 0 || g >= frames || median[g].Sum() <= 0)
                    continue;
                for (var p = 0; p < w.Length; p++)
                    w[p] += fade[i] * median[g][p];
                total += fade[i];
            }
            if (total > 0)
                for (var p = 0; p < w.Length; p++)
                    w[p] /= total;
            faded[f] = w;
        }

        // Open: attack and release on the level.
        var open = new float[frames];
        var attack = (float)(1 - Math.Exp(-1.0 / Fps / AttackSeconds));
        var release = (float)(1 - Math.Exp(-1.0 / Fps / ReleaseSeconds));
        float shown = 0;
        for (var f = 0; f < frames; f++)
        {
            shown += (target[f] > shown ? attack : release) * (target[f] - shown);
            open[f] = shown;
        }

        // How much of a vowel plays, eased over a few frames so a flickering read never jumps.
        var size = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            float sum = 0;
            var lo = Math.Max(0, f - HoldWindow / 2);
            var hi = Math.Min(frames - 1, f + HoldWindow / 2);
            for (var g = lo; g <= hi; g++)
                sum += kind[g] is Kind.Vowel or Kind.Closed or Kind.Held or Kind.Hiss or Kind.Gap ? 1
                    : BreathScale + (1 - BreathScale) * Math.Clamp((voicing[g] - BreathVoicing) / (VoicedStrength + .15f - BreathVoicing), 0, 1);
            size[f] = sum / (hi - lo + 1);
        }

        // Per frame, a little ahead of the sound: vowels and hiss as open as the sound, M easing in with it (a gap presses fully).
        var shownOpen = new float[frames];
        var amounts = new float[frames * LipSyncCurve.Shapes];
        for (var f = 0; f < frames; f++)
        {
            var at = Math.Min(frames - 1, f + AnticipateFrames);
            var w = faded[at];
            shownOpen[f] = open[at];
            for (var v = 0; v < M; v++)
                amounts[f * LipSyncCurve.Shapes + v] = w[v] * size[at] * open[at];
            amounts[f * LipSyncCurve.Shapes + M] = w[M] * Math.Min(1, 2 * open[at] + (kind[at] == Kind.Gap ? 1 : 0));
            amounts[f * LipSyncCurve.Shapes + LipSyncCurve.Hiss] = w[LipSyncCurve.Hiss] * open[at];
        }
        return new LipSyncCurve([.. shownOpen], [.. amounts]);
    }

    /// <summary>How well <paramref name="hz"/> fits <paramref name="centre"/>: 1 on it, falling off by <paramref name="spread"/> (natural log).</summary>
    private static double Fit(float hz, float centre, float spread)
    {
        var d = Math.Log(hz / centre) / spread;
        return Math.Exp(-d * d / 2);
    }

    /// <summary>Puts <paramref name="fits"/> into <paramref name="w"/> as shares of their sum; <paramref name="none"/> when none fits at all.</summary>
    private static void Normalise(float[] w, ReadOnlySpan<(int Index, double Fit)> fits, int none)
    {
        double sum = 0;
        foreach (var (_, fit) in fits)
            sum += fit;
        if (sum < 1e-6)
        {
            w[none] = 1;
            return;
        }
        foreach (var (index, fit) in fits)
            w[index] = (float)(fit / sum);
    }

    /// <summary>
    /// <paramref name="count"/> samples of the sound brought down by <paramref name="factor"/> (low-passed by <paramref name="taps"/>),
    /// from its sample <paramref name="start"/> at that rate.
    /// </summary>
    private static float[] Segment(AudioClip clip, int start, int count, int factor, double[] taps)
    {
        var segment = new float[Math.Max(0, count)];
        for (var o = 0; o < segment.Length; o++)
        {
            var at = (start + o) * factor;
            if (factor == 1)
            {
                segment[o] = Mono(clip, at);
                continue;
            }
            double sum = 0;
            for (var i = 0; i < taps.Length; i++)
            {
                var s = at + i - (taps.Length - 1) / 2;
                if (s >= 0 && s < clip.Frames)
                    sum += taps[i] * Mono(clip, s);
            }
            segment[o] = (float)sum;
        }
        return segment;
    }

    /// <summary>A windowed-sinc low-pass at .45 of the brought-down rate's band, for bringing the sound down by <paramref name="factor"/>.</summary>
    private static double[] LowPassTaps(int factor)
    {
        var taps = new double[DownsampleTaps];
        var cut = .45 / factor;
        for (var i = 0; i < taps.Length; i++)
        {
            var m = i - (taps.Length - 1) / 2.0;
            var sinc = m == 0 ? 2 * cut : Math.Sin(2 * Math.PI * cut * m) / (Math.PI * m);
            taps[i] = sinc * (.54 - .46 * Math.Cos(2 * Math.PI * i / (taps.Length - 1)));
        }
        return taps;
    }

    /// <summary>The normalised autocorrelation peak between PitchHigh and PitchLow: its strength (0 to 1) and the pitch in Hz (NaN for none).</summary>
    private static (float Strength, float Pitch) Voicing(float[] segment, double rate)
    {
        var n = segment.Length;
        if (n < 32)
            return (0, float.NaN);
        var mean = segment.Average();
        var x = segment.Select(s => s - mean).ToArray();
        double r0 = 0;
        for (var i = 0; i < n; i++)
            r0 += x[i] * x[i];
        var minLag = (int)(rate / PitchHigh);
        var maxLag = Math.Min(n - 8, (int)(rate / PitchLow));
        if (r0 < 1e-9 || maxLag <= minLag)
            return (0, float.NaN);
        var correlation = new double[maxLag + 2];
        double best = 0;
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            double r = 0, e1 = 0, e2 = 0;
            for (var i = 0; i + lag < n; i++)
            {
                r += x[i] * x[i + lag];
                e1 += x[i] * x[i];
                e2 += x[i + lag] * x[i + lag];
            }
            correlation[lag] = r / Math.Sqrt(e1 * e2 + 1e-12);
            best = Math.Max(best, correlation[lag]);
        }
        var bestLag = 0;
        for (var lag = minLag; lag <= maxLag && bestLag == 0; lag++)
            if (correlation[lag] >= OctaveShare * best && (lag == minLag || correlation[lag] >= correlation[lag - 1]) && correlation[lag] >= correlation[lag + 1])
                bestLag = lag;
        return ((float)best, bestLag == 0 ? float.NaN : (float)(rate / bestLag));
    }

    /// <summary>
    /// F1 and F2 from the roots of the LPC polynomial (pre-emphasis, Hamming window, Levinson-Durbin, then Durand-Kerner), NaN when not
    /// found. F1 sits at least 1.4 times <paramref name="pitch"/> above it, since a high voice's pitch shows as a resonance too. When the
    /// only low resonance is on the pitch, the jaw is closed: F1 is NaN and <c>OnPitch</c> is set.
    /// </summary>
    private static (float F1, float F2, bool OnPitch) Formants(float[] segment, double rate, float pitch)
    {
        var n = segment.Length;
        if (n < Order * 3)
            return (float.NaN, float.NaN, false);
        var x = new double[n];
        for (var i = 0; i < n; i++)
            x[i] = (segment[i] - (i > 0 ? .97 * segment[i - 1] : 0)) * (.54 - .46 * Math.Cos(2 * Math.PI * i / (n - 1)));
        var r = new double[Order + 1];
        for (var k = 0; k <= Order; k++)
            for (var i = 0; i + k < n; i++)
                r[k] += x[i] * x[i + k];
        if (r[0] < 1e-12)
            return (float.NaN, float.NaN, false);
        r[0] *= 1.0001;
        var a = new double[Order + 1];
        var previous = new double[Order + 1];
        a[0] = 1;
        var error = r[0];
        for (var i = 1; i <= Order; i++)
        {
            var sum = r[i];
            for (var j = 1; j < i; j++)
                sum += a[j] * r[i - j];
            var k = -sum / error;
            Array.Copy(a, previous, a.Length);
            for (var j = 1; j < i; j++)
                a[j] = previous[j] + k * previous[i - j];
            a[i] = k;
            error *= 1 - k * k;
            if (error <= 0)
                return (float.NaN, float.NaN, false);
        }

        var roots = new Complex[Order];
        var seed = new Complex(.4, .9);
        for (var k = 0; k < Order; k++)
            roots[k] = Complex.Pow(seed, k);
        for (var iteration = 0; iteration < 400; iteration++)
        {
            double moved = 0;
            for (var k = 0; k < Order; k++)
            {
                var z = roots[k];
                var value = Complex.One;
                for (var j = 1; j <= Order; j++)
                    value = value * z + a[j];
                var product = Complex.One;
                for (var j = 0; j < Order; j++)
                    if (j != k)
                        product *= z - roots[j];
                var step = value / product;
                roots[k] = z - step;
                moved = Math.Max(moved, step.Magnitude);
            }
            if (moved < 1e-10)
                break;
        }
        // Each upper-half root inside the unit circle is a resonance at angle × rate / 2π, bandwidth −ln|r| × rate / π.
        var resonances = roots.Where(z => z.Imaginary > 0 && z.Magnitude < 1)
            .Select(z => (Hz: (float)(z.Phase * rate / (2 * Math.PI)), Width: (float)(-Math.Log(z.Magnitude) * rate / Math.PI)))
            .Where(c => c.Hz > 90 && c.Hz < rate / 2 - 50)
            .OrderBy(c => c.Hz).ToList();
        var floorHz = float.IsNaN(pitch) ? 200 : Math.Max(200, 1.4f * pitch);
        var first = resonances.FirstOrDefault(c => c.Hz >= floorHz && c.Hz <= 1100 && c.Width <= MaxBandwidthF1, (float.NaN, 0)).Hz;
        float Next(float f1) => resonances.FirstOrDefault(c => c.Hz >= f1 + 250 && c.Hz >= 600 && c.Hz <= 3200 && c.Width <= MaxBandwidthF2, (float.NaN, 0)).Hz;
        var onPitch = false;
        if (!float.IsNaN(first) && !float.IsNaN(pitch))
        {
            // A high voice's Oo or O has F1 just above its pitch, under the floor: read from there it may fit a vowel better (an "oo" at
            // 300 Hz read 375/1060 Hz, not 1060/2300; the user's ruling 2026-12-06).
            var low = resonances.FirstOrDefault(c => c.Hz < floorHz && MathF.Log(c.Hz / pitch) > -.25f && c.Width <= MaxBandwidthF1, (float.NaN, 0)).Hz;
            if (!float.IsNaN(low) && BestFit(low, Next(low)) > BestFit(first, Next(first)))
                first = low;
        }
        if (float.IsNaN(first) && !float.IsNaN(pitch))
        {
            first = resonances.FirstOrDefault(c => MathF.Abs(MathF.Log(c.Hz / pitch)) < .25f && c.Width <= MaxBandwidthF1, (float.NaN, 0)).Hz;
            onPitch = !float.IsNaN(first);
        }
        if (float.IsNaN(first))
            return (float.NaN, float.NaN, false);
        var second = Next(first);
        return onPitch ? (float.NaN, second, !float.IsNaN(second)) : (first, second, false);
    }

    /// <summary>How well the reading (<paramref name="f1"/>, <paramref name="f2"/>) fits its closest vowel or the hum, for either voice.</summary>
    private static double BestFit(float f1, float f2)
    {
        if (float.IsNaN(f1) || float.IsNaN(f2))
            return 0;
        var best = 0.0;
        foreach (var raise in (ReadOnlySpan<float>)[1, FemaleRaise])
        {
            foreach (var (c1, c2) in Vowels)
                best = Math.Max(best, Fit(f1, c1 * raise, SpreadF1) * Fit(f2, c2 * raise, SpreadF2));
            best = Math.Max(best, Fit(f1, HumF1 * raise, HumSpreadF1) * Fit(f2, HumF2 * raise, SpreadF2));
        }
        return best;
    }

    /// <summary>
    /// One formant across a voiced stretch [<paramref name="from"/>, <paramref name="to"/>): readings far off the running median go, the
    /// rest are median-smoothed, and frames without one are filled between their neighbours. A stretch with too few readings keeps none.
    /// </summary>
    private static void TrackFormant(float[] track, int from, int to)
    {
        var n = to - from;
        var raw = track.AsSpan(from, n).ToArray();
        if (raw.Count(v => !float.IsNaN(v)) < Math.Max(2, n / 4))
        {
            Array.Fill(track, float.NaN, from, n);
            return;
        }
        var kept = new float[n];
        for (var i = 0; i < n; i++)
        {
            var m = Median(raw, i, TrackWindow);
            kept[i] = float.IsNaN(raw[i]) || float.IsNaN(m) || MathF.Abs(MathF.Log(raw[i] / m)) > OutlierLog ? float.NaN : raw[i];
        }
        var smooth = new float[n];
        for (var i = 0; i < n; i++)
            smooth[i] = Median(kept, i, 5);
        var known = Enumerable.Range(0, n).Where(i => !float.IsNaN(smooth[i])).ToArray();
        if (known.Length == 0)
        {
            Array.Fill(track, float.NaN, from, n);
            return;
        }
        for (var i = 0; i < n; i++)
        {
            if (!float.IsNaN(smooth[i]))
                continue;
            var after = Array.FindIndex(known, k => k > i);
            if (after <= 0)
                smooth[i] = smooth[after < 0 ? known[^1] : known[0]];
            else
            {
                var (a, b) = (known[after - 1], known[after]);
                smooth[i] = smooth[a] + (smooth[b] - smooth[a]) * (i - a) / (b - a);
            }
        }
        smooth.CopyTo(track, from);
    }

    /// <summary>The median of <paramref name="values"/>' readings within <paramref name="window"/> frames around <paramref name="at"/>; NaN for none.</summary>
    private static float Median(float[] values, int at, int window)
    {
        var near = new List<float>(window);
        for (var g = Math.Max(0, at - window / 2); g <= Math.Min(values.Length - 1, at + window / 2); g++)
            if (!float.IsNaN(values[g]))
                near.Add(values[g]);
        if (near.Count == 0)
            return float.NaN;
        near.Sort();
        return near.Count % 2 == 1 ? near[near.Count / 2] : (near[near.Count / 2 - 1] + near[near.Count / 2]) / 2;
    }

    /// <summary>The [from, to) runs of true frames.</summary>
    private static IEnumerable<(int From, int To)> Runs(bool[] on)
    {
        for (var f = 0; f < on.Length; f++)
        {
            if (!on[f])
                continue;
            var start = f;
            while (f < on.Length && on[f])
                f++;
            yield return (start, f);
        }
    }

    private static float Step(float hz, int rate) => (float)(1 - Math.Exp(-2 * Math.PI * hz / rate));

    /// <summary>
    /// The share above <see cref="HissFrom"/> a hiss needs at <paramref name="rate"/>: <see cref="HissShare"/> at 44.1 kHz and up,
    /// lowered as white noise's share through the same filter falls at lower rates; none can hiss once that share is under .15.
    /// </summary>
    private static float HissShareAt(int rate)
    {
        var noise = NoiseShare(rate);
        return noise < .15f ? float.PositiveInfinity : HissShare * MathF.Min(1, noise / NoiseShare(44100));
    }

    /// <summary>White noise's share of energy the hiss filter's high side keeps at <paramref name="rate"/>.</summary>
    private static float NoiseShare(int rate)
    {
        var s = (double)Step(HissFrom, rate);
        const int points = 512;
        var sum = 0.0;
        for (var i = 0; i < points; i++)
        {
            var low = s / (Complex.One - (1 - s) * Complex.FromPolarCoordinates(1, -Math.PI * (i + .5) / points));
            var high = Complex.Abs(Complex.One - low * low);
            sum += high * high;
        }
        return (float)(sum / points);
    }

    // A damaged sample would stick in the level and hiss filters for the rest of the sound: it plays as silence.
    private static float Mono(AudioClip clip, int frame)
    {
        var x = clip.Channels == 1 ? clip.Samples[frame] : (clip.Samples[frame * 2] + clip.Samples[frame * 2 + 1]) * .5f;
        return float.IsFinite(x) ? x : 0;
    }
}
