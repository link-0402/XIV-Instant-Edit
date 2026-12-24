using System.Buffers.Binary;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Audio;

/// <summary>
/// Cuts a sound's audio with the motion it plays to: decodes an SCD audio entry (PCM, MS-ADPCM or
/// Vorbis), takes spans out of it with a short crossfade at each join, and writes the result back as
/// MS-ADPCM in place of the entry, keeping every other setting of the sound. Dalamud-free.
/// </summary>
internal static class ScdAudioCut
{
    /// <summary>How long each join of a cut crossfades, in seconds.</summary>
    public const double FadeSeconds = .010;

    public const string FormatProblem = "This sound's format can't be cut.";
    public const string LoopProblem = "This sound loops, so it can't be cut.";

    /// <summary>The entry's audio as samples; other codecs (HCA, ATRAC, XMA) are refused.</summary>
    public static AudioClip Decode(ScdModelAudio audio)
    {
        if (audio.Null || audio.Data.Length == 0)
            throw new InvalidDataException("The sound has no audio to cut.");
        var channels = audio.Channels;
        var rate = audio.SampleRate;
        var info = CodecInfo(audio);
        // The format and length are checked before a decoded copy is made (the Ogg reader checks its own).
        switch (audio.Codec)
        {
            case ScdCodec.Pcm:
            {
                AudioClip.CheckFormat(rate, channels);
                AudioClip.CheckLength(audio.Data.Length / 2 / channels, rate, channels);
                var count = audio.Data.Length / 2 / channels * channels;
                var samples = new float[count];
                for (var i = 0; i < count; i++)
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(audio.Data.AsSpan(i * 2)) / 32768f;
                return AudioClip.FromInterleaved(samples, rate, channels, default);
            }
            case ScdCodec.MsAdpcm:
            {
                if (info.Length < 14)
                    throw new InvalidDataException(FormatProblem);
                var align = BinaryPrimitives.ReadUInt16LittleEndian(info[12..]);
                AudioClip.CheckFormat(rate, channels);
                AudioClip.CheckLength(MsAdpcm.FramesIn(audio.Data.Length, channels, align), rate, channels);
                var pcm = MsAdpcm.Decode(audio.Data, channels, align);
                var samples = new float[pcm.Length];
                for (var i = 0; i < pcm.Length; i++)
                    samples[i] = pcm[i] / 32768f;
                return AudioClip.FromInterleaved(samples, rate, channels, default);
            }
            case ScdCodec.Vorbis:
                return OggReader.Read(Ogg(audio, info));
            default:
                throw new InvalidDataException(FormatProblem);
        }
    }

    /// <summary>
    /// <paramref name="clip"/> without <paramref name="spans"/>, applied in order, each at its place in
    /// the audio the ones before it left. Each join crossfades over <see cref="FadeSeconds"/> from the
    /// audio that would have played on into what plays now, so the length is exactly what the spans
    /// leave; a span past the end trims the tail and fades it out. A negative span plays the clip's own
    /// audio from its <see cref="TimelineAudioSpan.From"/> again, so the audio grows by exactly its length.
    /// </summary>
    public static AudioClip Cut(AudioClip clip, IReadOnlyList<TimelineAudioSpan> spans)
    {
        var original = clip.Samples;
        var samples = clip.Samples;
        var channels = clip.Channels;
        var rate = clip.SampleRate;
        var fade = Math.Max(1, (int)Math.Round(rate * FadeSeconds));
        foreach (var span in spans)
        {
            var frames = samples.Length / channels;
            var at = (int)Math.Clamp(Math.Round(span.At * rate), 0, frames);
            if (span.Seconds < 0)
            {
                var again = double.IsFinite(span.Seconds) ? (int)Math.Round(-span.Seconds * rate) : 0;
                if (again > 0)
                    samples = PlayAgain(samples, original, channels, at, again, (int)Math.Round(span.From * rate), fade);
                continue;
            }
            if (at >= frames || !(span.Seconds > 0))
                continue;
            var end = double.IsPositiveInfinity(span.Seconds) ? frames : (int)Math.Min(frames, at + Math.Round(span.Seconds * rate));
            if (end <= at)
                continue;
            float[] next;
            if (end >= frames)
            {
                next = samples[..(at * channels)];
                var tail = Math.Min(fade, at);
                for (var i = 0; i < tail; i++)
                    for (var c = 0; c < channels; c++)
                        next[(at - tail + i) * channels + c] *= 1 - (i + 1f) / tail;
            }
            else
            {
                next = new float[(frames - (end - at)) * channels];
                samples.AsSpan(0, at * channels).CopyTo(next);
                samples.AsSpan(end * channels).CopyTo(next.AsSpan(at * channels));
                // The audio the cut skipped fades out while the audio after it fades in.
                var blend = Math.Min(fade, frames - end);
                for (var i = 0; i < blend; i++)
                {
                    var t = (i + 1f) / (blend + 1);
                    for (var c = 0; c < channels; c++)
                        next[(at + i) * channels + c] = samples[(at + i) * channels + c] * (1 - t) + samples[(end + i) * channels + c] * t;
                }
            }
            if (next.Length < channels)
                throw new InvalidDataException("Cutting would leave the sound empty.");
            samples = next;
        }
        return ReferenceEquals(samples, clip.Samples) ? clip : new AudioClip(samples, rate, channels);
    }

    /// <summary>
    /// <paramref name="clip"/>'s frames from <paramref name="from"/> to <paramref name="to"/> seconds (null: to the end), each
    /// kept inside the clip. A cut start fades in over <see cref="FadeSeconds"/>, linearly; the end fades out over the last
    /// <paramref name="fadeOut"/> seconds, at least <see cref="FadeSeconds"/> where the end was cut, as a raised cosine down
    /// to silence. The same clip when nothing changes; a cut that would leave nothing is refused.
    /// </summary>
    public static AudioClip Trim(AudioClip clip, double from, double? to, double fadeOut)
    {
        var (rate, channels, frames) = (clip.SampleRate, clip.Channels, clip.Frames);
        var start = (int)Math.Clamp(Math.Round(from * rate), 0, frames);
        var end = to is { } until ? (int)Math.Clamp(Math.Round(until * rate), 0, frames) : frames;
        var length = end - start;
        if (length <= 0)
            throw new InvalidDataException("Cutting would leave the sound empty.");
        var tailSeconds = Math.Max(fadeOut, end < frames ? FadeSeconds : 0);
        var tail = tailSeconds > 0 ? Math.Min(length, Math.Max(1, (int)Math.Round(tailSeconds * rate))) : 0;
        if (start == 0 && end == frames && tail == 0)
            return clip;
        var samples = clip.Samples[(start * channels)..(end * channels)];
        var head = start > 0 ? Math.Min(length, Math.Max(1, (int)Math.Round(rate * FadeSeconds))) : 0;
        for (var i = 0; i < head; i++)
        {
            var g = (float)i / head;
            for (var c = 0; c < channels; c++)
                samples[i * channels + c] *= g;
        }
        for (var i = 0; i < tail; i++)
        {
            var g = (float)(.5 * (1 + Math.Cos(Math.PI * (i + 1) / tail)));
            for (var c = 0; c < channels; c++)
                samples[(length - tail + i) * channels + c] *= g;
        }
        return new AudioClip(samples, rate, channels);
    }

    /// <summary>
    /// <paramref name="samples"/> with <paramref name="again"/> frames of <paramref name="original"/> from frame
    /// <paramref name="from"/> inserted at <paramref name="at"/>: the insert fades in while the audio that would have played on
    /// fades out, and after it the audio carries on from <paramref name="at"/>. Where the insert reaches before the sound's
    /// start or past its end it is silent, so what follows stays in step.
    /// </summary>
    private static float[] PlayAgain(float[] samples, float[] original, int channels, int at, int again, int from, int fade)
    {
        var frames = samples.Length / channels;
        var next = new float[(frames + again) * channels];
        samples.AsSpan(0, at * channels).CopyTo(next);
        var first = Math.Clamp(-from, 0, again);
        var last = Math.Clamp(original.Length / channels - from, first, again);
        if (last > first)
            original.AsSpan((from + first) * channels, (last - first) * channels).CopyTo(next.AsSpan((at + first) * channels));
        samples.AsSpan(at * channels).CopyTo(next.AsSpan((at + again) * channels));
        var blend = Math.Min(fade, Math.Min(again, frames - at));
        for (var i = 0; i < blend; i++)
        {
            var t = (i + 1f) / (blend + 1);
            for (var c = 0; c < channels; c++)
                next[(at + i) * channels + c] = samples[(at + i) * channels + c] * (1 - t) + next[(at + i) * channels + c] * t;
        }
        return next;
    }

    /// <summary>
    /// The SCD <paramref name="scd"/> with every alternative of sound <paramref name="sound"/> cut by
    /// <paramref name="spans"/> and written as MS-ADPCM, built on <paramref name="template"/> as imports
    /// are; the sound's tracks, chances and volume stay, and an alternative on an empty audio slot stays silent. A sound with
    /// loop points is refused.
    /// </summary>
    public static byte[] Apply(byte[] scd, int sound, IReadOnlyList<TimelineAudioSpan> spans, byte[] template)
    {
        var model = ScdModel.Read(scd);
        if (sound < 0 || sound >= model.Sounds.Count)
            throw new InvalidDataException("The sound file doesn't have that sound.");
        var entries = model.Sounds[sound].Entries;
        var played = ScdGain.Played(model, model.Sounds[sound]).ToHashSet();
        bool Plays(ScdModelEntry e) => played.Contains(e.Audio);
        if (entries.Any(e => Plays(e) && model.Audio[e.Audio].LoopEnd > 0))
            throw new InvalidDataException(LoopProblem);
        for (var i = 0; i < entries.Count; i++)
        {
            if (!Plays(entries[i]))
                continue;
            var cut = Cut(Decode(model.Audio[entries[i].Audio]), spans);
            ScdEdits.Replace(model, sound, i, ScdEdits.Clips(ScdBuilder.Build(template, cut, 1f))[0]);
        }
        ScdEdits.UpdatePlayLength(model, sound);
        ScdEdits.Compact(model);
        return model.Write();
    }

    /// <summary>The codec's part of the entry's sub-info: after the marker block when it has one.</summary>
    private static ReadOnlySpan<byte> CodecInfo(ScdModelAudio audio)
    {
        var info = audio.SubInfo.AsSpan();
        var flags = BinaryPrimitives.ReadInt32LittleEndian(audio.Header.AsSpan(28));
        if ((flags & ScdAudio.MarkerFlag) == 0)
            return info;
        var marker = info.Length >= 8 ? BinaryPrimitives.ReadInt32LittleEndian(info[4..]) : -1;
        if (marker < 8 || marker > info.Length)
            throw new InvalidDataException(FormatProblem);
        return info[marker..];
    }

    /// <summary>
    /// The Ogg stream of a Vorbis entry: the header pages from the sub-info (after its 0x20-byte block and
    /// the seek table) and the audio pages as data. Mode 0x2002 XORs the headers with one byte, 0x2003
    /// headers and data with the table, keyed by the data's length.
    /// </summary>
    private static byte[] Ogg(ScdModelAudio audio, ReadOnlySpan<byte> info)
    {
        if (info.Length < 0x20)
            throw new InvalidDataException(FormatProblem);
        var mode = BinaryPrimitives.ReadInt16LittleEndian(info);
        var encodeByte = (byte)BinaryPrimitives.ReadInt16LittleEndian(info[2..]);
        var seekTable = BinaryPrimitives.ReadInt32LittleEndian(info[16..]);
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(info[20..]);
        // Old VFXEditor imports store a whole Ogg stream, from its first page (beginning-of-stream flag), as the data.
        if (seekTable < 0 || headerSize < 0 || 0x20L + seekTable + headerSize > info.Length)
            return OggReader.IsOgg(audio.Data) && audio.Data.Length > 5 && (audio.Data[5] & 0x02) != 0 ? [.. audio.Data] : throw new InvalidDataException(FormatProblem);
        byte[] ogg = [.. info.Slice(0x20 + seekTable, headerSize), .. audio.Data];
        if (mode == 0x2002 && encodeByte != 0)
            for (var i = 0; i < headerSize; i++)
                ogg[i] ^= encodeByte;
        else if (mode == 0x2003)
        {
            var key = (audio.CutShort?.Declared ?? audio.Data.Length) & 0x7F;
            for (var i = 0; i < ogg.Length; i++)
                ogg[i] ^= (byte)(ScdFile.VorbisXor[((key & 0x3F) + i) & 0xFF] ^ key);
        }
        if (!OggReader.IsOgg(ogg))
            throw new InvalidDataException(FormatProblem);
        return ogg;
    }
}
