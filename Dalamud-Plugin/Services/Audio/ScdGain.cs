using System.Buffers.Binary;
using System.Globalization;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Audio;

/// <summary>
/// A sound's volume in dB, baked into its audio with its cut and fade (<see cref="SoundTrim"/>): gain on the samples, with a
/// look-ahead peak limiter on boosts so the quiet parts rise by the full amount and only the loudest peaks are held under
/// <see cref="CeilingDb"/>. Dalamud-free.
/// </summary>
internal static class ScdGain
{
    public const float MinDb = -24f, MaxDb = 24f, StepDb = .5f;
    /// <summary>The limiter's ceiling in dBFS, a little under full scale so MS-ADPCM's overshoot stays clean.</summary>
    public const float CeilingDb = -1f;
    private const double LookSeconds = .005, ReleaseSeconds = .080;

    public static float Factor(float db) => MathF.Pow(10, db / 20);

    /// <summary>Why a sound's audio can't be reworked, so its dB goes into the file's own volume field instead.</summary>
    public enum GainBlock { Loops, Format, Kind }

    /// <summary>
    /// Null when every audio the sound plays can be reworked: a one-shot or random set whose tracks play
    /// no other sound and name no audio themselves, each entry mono or stereo PCM, MS-ADPCM or Vorbis
    /// without loop points or looping the whole file (other Vorbis loop points are data bytes and
    /// wouldn't carry over). Else the first reason, in the order Kind, Loops, Format.
    /// </summary>
    public static GainBlock? Problem(ScdModel m, int sound)
    {
        if (sound < 0 || sound >= m.Sounds.Count)
            return GainBlock.Kind;
        var target = m.Sounds[sound];
        if (target.Type is not (ScdSound.Normal or ScdSound.GroupRandom) ||
            target.Entries.Any(e => e.Track >= 0 && e.Track < m.Tracks.Count &&
                m.Tracks[e.Track].Commands.Any(c => c.Type is ScdEdits.PlayInnerSound or ScdEdits.ExternalAudio or ScdEdits.MidiExternalAudio)))
            return GainBlock.Kind;
        var played = Played(m, target).Select(a => m.Audio[a]).ToArray();
        if (played.Any(a => a.Codec == ScdCodec.Vorbis && a.LoopEnd > 0 && !WholeLoop(a)))
            return GainBlock.Loops;
        if (played.Any(a => a.Codec is not (ScdCodec.Pcm or ScdCodec.MsAdpcm or ScdCodec.Vorbis) || a.Channels is not (1 or 2)))
            return GainBlock.Format;
        return null;
    }

    /// <summary>The most the file's own volume field can add, in dB, for a file volume of <paramref name="fileVolume"/> (the field stops at 2.0).</summary>
    public static float HeaderMaxDb(float fileVolume) =>
        fileVolume > 0 ? Math.Min(MaxDb, MathF.Floor(20 * MathF.Log10(ScdEdits.MaxFileVolume / fileVolume) / StepDb) * StepDb) : MaxDb;

    /// <summary>The slider's tooltip when the dB goes into the file's volume field: why, and how far it goes.</summary>
    public static string BlockTip(GainBlock block, float maxDb)
    {
        var top = maxDb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " dB";
        return block switch
        {
            GainBlock.Loops => $"This sound loops, so it can only go up to {top}.",
            GainBlock.Format => $"This sound's format can only go up to {top}.",
            _ => $"This kind of sound can only go up to {top}.",
        };
    }

    /// <summary>
    /// Bakes <paramref name="db"/> into every audio the sound plays: each is reworked into a new entry
    /// the sound's entries then play, so another sound sharing it keeps the original (the old one goes
    /// when nothing plays it, in <see cref="ScdEdits.Compact"/>). PCM stays PCM and MS-ADPCM stays
    /// MS-ADPCM at its own rate, with their loop points; Vorbis becomes MS-ADPCM. A track that waited
    /// exactly as long as its audio waits for the new length. Nothing changes at 0 dB.
    /// </summary>
    public static void Apply(ScdModel m, int sound, float db) => Apply(m, sound, db, null);

    /// <summary>
    /// <see cref="Apply(ScdModel, int, float)"/> with <paramref name="trim"/>'s cut and fade (<see cref="SoundTrim"/>) in
    /// the same rework: each audio is decoded, cut (<see cref="ScdAudioCut.Trim"/>), gained and coded again. A loop over
    /// the whole audio loops the whole cut audio; a sound with other loop points is refused. An audio the cut leaves
    /// whole keeps its entry at 0 dB.
    /// </summary>
    public static void Apply(ScdModel m, int sound, float db, TimelineSoundEdit? trim)
    {
        var cut = Cut.Of(trim);
        if (db == 0 && cut == null)
            return;
        if (cut == null && Problem(m, sound) != null)
            throw new InvalidDataException("This sound's audio can't be processed.");
        if (cut != null && SoundTrim.Problem(m, sound) is { } reason)
            throw new InvalidDataException(reason);
        var entries = m.Sounds[sound].Entries;
        var reworked = new Dictionary<int, int>();
        for (var i = 0; i < entries.Count; i++)
        {
            var old = entries[i].Audio;
            if (!Plays(m, old))
                continue;
            if (!reworked.TryGetValue(old, out var index))
            {
                if (Rework(m.Audio[old], db, cut) is { } result)
                {
                    m.Audio.Add(result);
                    index = m.Audio.Count - 1;
                }
                else
                    index = old;
                reworked[old] = index;
            }
            if (index == old)
                continue;
            var oldMs = ScdEdits.AudioMilliseconds(m, old);
            entries[i] = entries[i] with { Audio = index };
            if (oldMs > 0 && ScdEdits.Wait(m, entries[i].Track) == oldMs && ScdEdits.AudioMilliseconds(m, index) != oldMs)
                ScdEdits.MatchWaitOf(m, sound, i, m.Audio[index]);
        }
    }

    /// <summary>
    /// A loop over the whole audio, as <see cref="ScdEdits.SetLoop"/> writes it (Vorbis in data bytes, MS-ADPCM in samples):
    /// it carries over as a whole loop.
    /// </summary>
    internal static bool WholeLoop(ScdModelAudio audio) => audio.LoopStart == 0 && audio.Codec switch
    {
        ScdCodec.Vorbis => audio.LoopEnd == audio.Data.Length,
        ScdCodec.MsAdpcm => audio.LoopEnd > 0 && audio.LoopEnd == (int)Math.Round(audio.Seconds * audio.SampleRate),
        _ => false,
    };

    private static bool Plays(ScdModel m, int audio) =>
        audio >= 0 && audio < m.Audio.Count && m.Audio[audio] is { Null: false } a && a.Codec != ScdCodec.Empty && a.Data.Length > 0;

    /// <summary>The audio entries <paramref name="sound"/> plays, each once.</summary>
    internal static IEnumerable<int> Played(ScdModel m, ScdModelSound sound) => sound.Entries.Select(e => e.Audio).Where(a => Plays(m, a)).Distinct();

    /// <summary>A sound edit's cut and fade, in seconds (<see cref="ScdAudioCut.Trim"/>).</summary>
    private readonly record struct Cut(float? From, float? To, float? Fade)
    {
        public static Cut? Of(TimelineSoundEdit? edit) => SoundTrim.IsSet(edit) ? new Cut(edit!.PlayFrom, edit.PlayTo, edit.FadeOut) : null;
    }

    private sealed record Kept(int Hash, float Db, Cut? Cut, byte[] Header, byte[] SubInfo, byte[] Data, ScdModelAudio? Result)
    {
        public long Bytes => Header.Length + SubInfo.Length + Data.Length + (Result?.SubInfo.Length ?? 0) + (Result?.Data.Length ?? 0);
    }

    /// <summary>Reworked audio by its source, gain and cut, oldest first, so a later apply with the same ones doesn't decode again.</summary>
    private static readonly LinkedList<Kept> Memo = new();
    private static long memoBytes;
    private const long MemoLimit = 128L << 20;

    /// <summary>
    /// A new entry: <paramref name="audio"/> decoded, cut, gained and coded again (see <see cref="Apply(ScdModel, int, float, TimelineSoundEdit?)"/>);
    /// null when nothing would change (0 dB and a cut that leaves it whole).
    /// </summary>
    private static ScdModelAudio? Rework(ScdModelAudio audio, float db, Cut? cut)
    {
        var hash = new HashCode();
        hash.AddBytes(audio.Header);
        hash.AddBytes(audio.SubInfo);
        hash.AddBytes(audio.Data);
        var key = hash.ToHashCode();
        lock (Memo)
            for (var node = Memo.First; node != null; node = node.Next)
            {
                var kept = node.Value;
                if (kept.Hash == key && kept.Db == db && kept.Cut == cut && kept.Header.AsSpan().SequenceEqual(audio.Header) &&
                    kept.SubInfo.AsSpan().SequenceEqual(audio.SubInfo) && kept.Data.AsSpan().SequenceEqual(audio.Data))
                {
                    // Used again, so it goes last: what the timeline still plays isn't the first to go.
                    Memo.Remove(node);
                    Memo.AddLast(node);
                    return kept.Result?.Clone();
                }
            }
        var result = Coded(audio, db, cut);
        lock (Memo)
        {
            var kept = new Kept(key, db, cut, audio.Header.ToArray(), audio.SubInfo.ToArray(), audio.Data.ToArray(), result?.Clone());
            Memo.AddLast(kept);
            memoBytes += kept.Bytes;
            while (memoBytes > MemoLimit && Memo.First is { } oldest && oldest != Memo.Last)
            {
                memoBytes -= oldest.Value.Bytes;
                Memo.RemoveFirst();
            }
        }
        return result;
    }

    private static ScdModelAudio? Coded(ScdModelAudio audio, float db, Cut? cut)
    {
        var whole = ScdAudioCut.Decode(audio);
        var clip = cut is { } c ? ScdAudioCut.Trim(whole, c.From ?? 0, c.To, c.Fade ?? 0) : whole;
        if (db == 0 && ReferenceEquals(clip, whole))
            return null;
        var copy = audio.Clone();
        copy.Trailing = [];
        copy.CutShort = null;
        // A cut moves the audio under its marker block's positions, so the block goes.
        var resized = clip.Frames != whole.Frames;
        if (resized)
            DropMarker(copy);
        if (audio.Codec == ScdCodec.Pcm)
        {
            var pcm = MsAdpcm.ToPcm16(Gain(clip.Samples, clip.Channels, clip.SampleRate, db));
            copy.Data = new byte[pcm.Length * 2];
            for (var i = 0; i < pcm.Length; i++)
                BinaryPrimitives.WriteInt16LittleEndian(copy.Data.AsSpan(i * 2), pcm[i]);
            copy.Seconds = (double)clip.Frames / clip.SampleRate;
        }
        else
        {
            // MS-ADPCM keeps its rate, so its loop points (in samples) stay; Vorbis moves to the rate an SCD gets.
            var vorbis = audio.Codec == ScdCodec.Vorbis;
            var source = vorbis ? AudioResampler.ForScd(clip) : clip;
            copy.Data = MsAdpcm.Encode(MsAdpcm.ToPcm16(Gain(source.Samples, source.Channels, source.SampleRate, db)), source.Channels);
            var flags = BinaryPrimitives.ReadInt32LittleEndian(copy.Header.AsSpan(28));
            var marker = !vorbis && (flags & ScdAudio.MarkerFlag) != 0 ? copy.SubInfo.AsSpan(0, BinaryPrimitives.ReadInt32LittleEndian(copy.SubInfo.AsSpan(4))).ToArray() : [];
            copy.SubInfo = [.. marker, .. MsAdpcm.FormatHeader(source.Channels, source.SampleRate)];
            if (vorbis)
            {
                BinaryPrimitives.WriteInt32LittleEndian(copy.Header.AsSpan(4), source.Channels);
                BinaryPrimitives.WriteInt32LittleEndian(copy.Header.AsSpan(8), source.SampleRate);
                BinaryPrimitives.WriteInt32LittleEndian(copy.Header.AsSpan(12), (int)ScdCodec.MsAdpcm);
                BinaryPrimitives.WriteInt32LittleEndian(copy.Header.AsSpan(28), flags & VersionFlag);
                copy.LoopStart = 0;
                copy.LoopEnd = 0;
            }
            copy.Seconds = (double)copy.Data.Length / MsAdpcm.BlockAlign(source.Channels) * MsAdpcm.SamplesPerBlock / source.SampleRate;
            // A whole-file loop of Vorbis, or of MS-ADPCM the cut made shorter, loops the whole new audio, in samples as SetLoop gives MS-ADPCM.
            if ((vorbis || resized) && WholeLoop(audio))
            {
                copy.LoopStart = 0;
                copy.LoopEnd = checked((int)Math.Round(copy.Seconds * source.SampleRate));
            }
        }
        BinaryPrimitives.WriteInt32LittleEndian(copy.Header.AsSpan(0), copy.Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(copy.Header.AsSpan(24), copy.SubInfo.Length);
        return copy;
    }

    /// <summary>Takes the marker block off the front of <paramref name="audio"/>'s sub-info and clears its header flag.</summary>
    private static void DropMarker(ScdModelAudio audio)
    {
        var flags = BinaryPrimitives.ReadInt32LittleEndian(audio.Header.AsSpan(28));
        if ((flags & ScdAudio.MarkerFlag) == 0)
            return;
        audio.SubInfo = audio.SubInfo[BinaryPrimitives.ReadInt32LittleEndian(audio.SubInfo.AsSpan(4))..];
        BinaryPrimitives.WriteInt32LittleEndian(audio.Header.AsSpan(28), flags & ~ScdAudio.MarkerFlag);
    }

    /// <summary>The audio header flag kept when Vorbis becomes MS-ADPCM; the marker and mono-split flags go.</summary>
    private const int VersionFlag = 0x01000000;

    /// <summary>
    /// <paramref name="interleaved"/> times the gain of <paramref name="db"/>, as a new array. A boost goes
    /// through the limiter: the gain each frame needs to stay under the ceiling is held from
    /// <c>look</c> frames ahead, averaged over <c>look</c> frames so it eases down before a peak, and
    /// released over about 80 ms.
    /// </summary>
    public static float[] Gain(float[] interleaved, int channels, int sampleRate, float db)
    {
        var g = Factor(db);
        var output = new float[interleaved.Length];
        if (db <= 0)
        {
            for (var i = 0; i < output.Length; i++)
                output[i] = interleaved[i] * g;
            return output;
        }
        var frames = interleaved.Length / channels;
        if (frames == 0)
            return output;
        var look = Math.Max(1, (int)Math.Round(sampleRate * LookSeconds));
        var release = Math.Exp(-1 / (sampleRate * ReleaseSeconds));
        var ceiling = Factor(CeilingDb);
        var need = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var peak = 0f;
            for (var c = 0; c < channels; c++)
                peak = Math.Max(peak, Math.Abs(interleaved[f * channels + c]));
            need[f] = peak * g > ceiling ? ceiling / (peak * g) : 1;
        }
        // hold[f]: the least gain needed from f to f + look (a sliding minimum over a monotonic deque).
        var hold = new float[frames];
        var window = new int[frames + 1];
        int head = 0, tail = 0;
        for (var f = frames - 1; f >= 0; f--)
        {
            while (tail > head && need[window[tail - 1]] >= need[f])
                tail--;
            window[tail++] = f;
            while (window[head] > f + look)
                head++;
            hold[f] = need[window[head]];
        }
        // Each hold[k] in f - look + 1 .. f is at most need[f], so their mean is too: the output never passes the ceiling.
        // Before the first frame the window holds hold[0], the least need of frames 0 .. look, so a loud start is held too.
        var sum = (double)look * hold[0];
        var env = 1.0;
        for (var f = 0; f < frames; f++)
        {
            sum += hold[f] - (f - look >= 0 ? hold[f - look] : hold[0]);
            var ramp = sum / look;
            env = ramp < env ? ramp : ramp + (env - ramp) * release;
            for (var c = 0; c < channels; c++)
            {
                var i = f * channels + c;
                output[i] = Math.Clamp((float)(interleaved[i] * g * env), -ceiling, ceiling);
            }
        }
        return output;
    }

    /// <summary>
    /// The dB the slider shows: the edit's own; else an old % volume as dB from the file's own volume;
    /// else 0. Clamped to the range and rounded to the step.
    /// </summary>
    public static float ShownDb(float? volumeDb, float? oldVolume, float originalVolume)
    {
        // An old volume of 0 is silent: the slider's bottom.
        var db = volumeDb ?? (oldVolume is <= 0 ? MinDb : oldVolume is > 0 && originalVolume > 0 ? 20 * MathF.Log10(oldVolume.Value / originalVolume) : 0);
        return Math.Clamp(MathF.Round(db / StepDb) * StepDb, MinDb, MaxDb);
    }
}
