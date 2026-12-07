using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

/// <summary>
/// Lip sync from a sound: how far each timeline frame opens the mouth and which shape it plays (vowels from formants, M for a hum
/// or a short gap, Hiss, a small A for a breath), on synthetic audio.
/// </summary>
internal static class LipSyncAudioFixture
{
    private const int Rate = 48000;

    public static void Run(Action<bool, string> check)
    {
        Silence(check);
        Burst(check);
        GainIgnored(check);
        Vowels(check);
        Hum(check);
        Hiss(check);
        Gap(check);
        Damaged(check);
        LongSound(check);
        Stereo(check);
    }

    private static void Silence(Action<bool, string> check)
    {
        var curve = LipSyncAudio.Analyse(new AudioClip(new float[Rate * 2], Rate, 1));
        check(curve.Frames == 60 && curve.Amounts.Length == 60 * LipSyncCurve.Shapes, "two seconds of audio give 60 frames");
        check(curve.Open.All(v => v == 0) && curve.Amounts.All(v => v == 0), "silence keeps the mouth closed");
    }

    private static void Burst(Action<bool, string> check)
    {
        var curve = LipSyncAudio.Analyse(new AudioClip(BurstSamples(1f), Rate, 1));
        check(Enumerable.Range(18, 25).All(i => curve.Open[i] >= .8f), "the mouth is open through a loud burst");
        check(Enumerable.Range(0, 13).All(i => curve.Open[i] <= .05f), "the mouth is closed before the burst");
        check(Enumerable.Range(54, 6).All(i => curve.Open[i] <= .05f), "the mouth closes after the burst");
        check(Enumerable.Range(18, 25).All(i => Main(curve, i) == MouthShape.A && curve.At(i, 0) >= .8f),
            "a plain tone (voiced, no vowel to read) opens to A");
    }

    private static void GainIgnored(Action<bool, string> check)
    {
        var loud = LipSyncAudio.Analyse(new AudioClip(BurstSamples(1f), Rate, 1));
        var quiet = LipSyncAudio.Analyse(new AudioClip(BurstSamples(.25f), Rate, 1));
        check(Enumerable.Range(0, loud.Amounts.Length).All(i => MathF.Abs(loud.Amounts[i] - quiet.Amounts[i]) <= .02f), "a quieter copy of a tone plays the same");
        var vowel = Spoken(Vowel(120, Formants[MouthShape.O], 1));
        var soft = vowel.Select(v => v * .1f).ToArray();
        var a = LipSyncAudio.Analyse(new AudioClip(vowel, Rate, 1));
        var b = LipSyncAudio.Analyse(new AudioClip(soft, Rate, 1));
        check(Enumerable.Range(0, a.Amounts.Length).All(i => MathF.Abs(a.Amounts[i] - b.Amounts[i]) <= .02f), "a quieter copy of a vowel plays the same");
    }

    // Formant frequency and bandwidth in Hz for a low voice; a high voice's sit 15 % higher.
    private static readonly Dictionary<MouthShape, (float Hz, float Width)[]> Formants = new()
    {
        [MouthShape.A] = [(750, 80), (1250, 90), (2600, 150), (3500, 200)],
        [MouthShape.E] = [(500, 70), (1850, 100), (2600, 150), (3500, 200)],
        [MouthShape.Ee] = [(270, 60), (2300, 100), (3000, 150), (3500, 200)],
        [MouthShape.O] = [(520, 70), (900, 80), (2400, 150), (3500, 200)],
        [MouthShape.Oo] = [(300, 60), (870, 80), (2250, 150), (3500, 200)],
    };

    private static void Vowels(Action<bool, string> check)
    {
        // Up to a high voice whose Oo F1 sits just above its pitch (300, 380 Hz).
        foreach (var pitch in new[] { 120f, 220f, 300f, 380f })
        {
            var raise = pitch > 165 ? 1.15f : 1;
            foreach (var (shape, formants) in Formants)
            {
                var curve = LipSyncAudio.Analyse(new AudioClip(Spoken(Vowel(pitch, [.. formants.Select(f => (f.Hz * raise, f.Width))], 1)), Rate, 1));
                var played = Enumerable.Range(15, 20).Select(f => Main(curve, f)).ToList();
                check(played.All(s => s == shape), FormattableString.Invariant($"a sung {shape} at {pitch} Hz plays {shape} ({string.Join(' ', played.Distinct())})"));
            }
        }
    }

    private static void Hum(Action<bool, string> check)
    {
        // A closed-mouth moan: the voice's only low resonance is its own pitch, the next a central 1.7 kHz.
        var curve = LipSyncAudio.Analyse(new AudioClip(Spoken(Vowel(300, [(300, 60), (1700, 100), (2600, 150), (3500, 200)], 1)), Rate, 1));
        var shapes = LipSyncShapes.From(curve);
        var frames = Enumerable.Range(15, 20).ToList();
        check(frames.All(f => Main(curve, f) == MouthShape.M && curve.At(f, (int)MouthShape.M - 1) > .8f),
            FormattableString.Invariant($"a hum presses the lips together (M) ({string.Join(' ', frames.Select(f => Main(curve, f)).Distinct())})"));
        check(frames.All(f => shapes.At(f)[MouthRecipes.Jaw] < .05f), "a hum keeps the jaw shut");
    }

    private static void Hiss(Action<bool, string> check)
    {
        var hiss = LipSyncAudio.Analyse(new AudioClip([.. new float[Rate / 4], .. Noise(.25f), .. new float[Rate / 4]], Rate, 1));
        var shapes = LipSyncShapes.From(hiss);
        check(Enumerable.Range(9, 4).All(f => hiss.At(f, LipSyncCurve.Hiss) > .5f && shapes.At(f)[MouthRecipes.Jaw] <= .15f),
            "a short hiss plays the hiss shape, the jaw nearly shut");
        var breath = LipSyncAudio.Analyse(new AudioClip([.. new float[Rate / 4], .. Noise(1), .. new float[Rate / 4]], Rate, 1));
        check(Enumerable.Range(12, 20).All(f => breath.At(f, LipSyncCurve.Hiss) == 0 && breath.At(f, 0) is > .2f and <= .45f),
            "a long hiss is a breath: a small A");
        // The same short hiss at half the rate: a narrower band above 4 kHz still hisses.
        var low = Noise(.25f).Where((_, i) => i % 2 == 0).ToArray();
        var lowHiss = LipSyncAudio.Analyse(new AudioClip([.. new float[Rate / 8], .. low, .. new float[Rate / 8]], Rate / 2, 1));
        check(Enumerable.Range(9, 4).All(f => lowHiss.At(f, LipSyncCurve.Hiss) > .5f), "a hiss at 24 kHz still plays the hiss shape");
    }

    private static void Damaged(Action<bool, string> check)
    {
        var vowel = Spoken(Vowel(120, Formants[MouthShape.A], 2));
        vowel[Rate / 4 + Rate / 2] = float.NaN;
        var curve = LipSyncAudio.Analyse(new AudioClip(vowel, Rate, 1));
        check(Enumerable.Range(40, 20).All(f => curve.At(f, 0) > .5f), "a damaged sample doesn't stop the lips");
    }

    private static void Gap(Action<bool, string> check)
    {
        // A vowel, a tenth of a second of silence, the vowel again: the lips press in the gap.
        var vowel = Vowel(120, Formants[MouthShape.A], .5f);
        var curve = LipSyncAudio.Analyse(new AudioClip([.. new float[Rate / 4], .. vowel, .. new float[Rate / 10], .. vowel, .. new float[Rate / 4]], Rate, 1));
        check(Enumerable.Range(20, 6).Any(f => curve.At(f, (int)MouthShape.M - 1) > .5f) && Main(curve, 14) == MouthShape.A && Main(curve, 32) == MouthShape.A,
            "a short gap between loud sounds presses the lips (M)");
    }

    private static void LongSound(Action<bool, string> check)
    {
        const int rate = 8000;
        var curve = LipSyncAudio.Analyse(new AudioClip(new float[rate * AudioClip.MaxSeconds], rate, 1));
        check(curve.Frames == 18000, "a ten-minute sound gets lips for all of it");
        check(LipSyncAudio.FrameCount(1100) == LipSyncAudio.MaxFrames, "lips stop at the longest a face clip can play");
        check(LipSyncAudio.FrameCount(2) == 60, "frame count rounds up at 30 frames a second");
    }

    private static void Stereo(Action<bool, string> check)
    {
        var mono = Spoken(Vowel(120, Formants[MouthShape.E], 1));
        var stereo = new float[mono.Length * 2];
        for (var i = 0; i < mono.Length; i++)
            stereo[i * 2] = mono[i];
        var one = LipSyncAudio.Analyse(new AudioClip(mono, Rate, 1));
        var two = LipSyncAudio.Analyse(new AudioClip(stereo, Rate, 2));
        check(Enumerable.Range(0, one.Amounts.Length).All(i => MathF.Abs(one.Amounts[i] - two.Amounts[i]) <= .02f),
            "a sound on one channel plays like the same sound in mono");
    }

    /// <summary>The shape frame <paramref name="frame"/> plays most of; Rest for Hiss or nothing.</summary>
    private static MouthShape Main(LipSyncCurve curve, int frame)
    {
        var best = Enumerable.Range(0, LipSyncCurve.Shapes).MaxBy(i => curve.At(frame, i));
        return curve.At(frame, best) <= 0 || best == LipSyncCurve.Hiss ? MouthShape.Rest : LipSyncCurve.ShapeOf(best);
    }

    /// <summary><paramref name="sound"/> with a quarter second of silence either side.</summary>
    private static float[] Spoken(float[] sound) => [.. new float[Rate / 4], .. sound, .. new float[Rate / 4]];

    /// <summary>
    /// A sung vowel of <paramref name="seconds"/>: a pulse train at <paramref name="pitch"/> through a falling glottal tilt, lip radiation and
    /// a chain of formant resonators, peaking at 0.5.
    /// </summary>
    private static float[] Vowel(float pitch, (float Hz, float Width)[] formants, float seconds)
    {
        var samples = new double[(int)(Rate * seconds)];
        var period = (int)(Rate / pitch);
        for (var i = 0; i < samples.Length; i += period)
            samples[i] = 1;
        var tilt = Math.Exp(-2 * Math.PI * 100 / Rate);
        for (var pass = 0; pass < 2; pass++)
        {
            double held = 0;
            for (var i = 0; i < samples.Length; i++)
                samples[i] = held = (1 - tilt) * samples[i] + tilt * held;
        }
        for (var i = samples.Length - 1; i > 0; i--)
            samples[i] -= samples[i - 1];
        foreach (var (hz, width) in formants)
        {
            var c = -Math.Exp(-2 * Math.PI * width / Rate);
            var b = 2 * Math.Exp(-Math.PI * width / Rate) * Math.Cos(2 * Math.PI * hz / Rate);
            var a = 1 - b - c;
            double y1 = 0, y2 = 0;
            for (var i = 0; i < samples.Length; i++)
            {
                var y = a * samples[i] + b * y1 + c * y2;
                y2 = y1;
                samples[i] = y1 = y;
            }
        }
        var peak = samples.Max(v => Math.Abs(v));
        return [.. samples.Select(v => (float)(v / peak * .5))];
    }

    /// <summary><paramref name="seconds"/> of white noise at 0.3, the same every run.</summary>
    private static float[] Noise(float seconds)
    {
        var random = new Random(4);
        return [.. Enumerable.Range(0, (int)(Rate * seconds)).Select(_ => (float)(random.NextDouble() * .6 - .3))];
    }

    /// <summary>Silence 0-0.5 s, a 220 Hz sine 0.5-1.5 s, silence to 2 s.</summary>
    private static float[] BurstSamples(float gain)
    {
        var samples = new float[Rate * 2];
        for (var i = Rate / 2; i < Rate * 3 / 2; i++)
            samples[i] = gain * .5f * MathF.Sin(2 * MathF.PI * 220 * i / Rate);
        return samples;
    }
}
