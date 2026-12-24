using System.Buffers.Binary;
using System.Collections.Immutable;

namespace InstantEdit.Services.Audio;

/// <summary>Each alternative's chance in whole percents, read as running-total limits, and the share that plays nothing.</summary>
internal sealed record ScdShares(ImmutableArray<int> Shares, int Nothing);

/// <summary>
/// Edits on one sound of an <see cref="ScdModel"/>, in place. A random set's limits are read as
/// running totals with order = index: 33/66/100 is three equal chances (76 of 126 vanilla sets
/// count up this way; confirmed in game 2026-11-22). The game plays only a set's first
/// <see cref="MaxPlayedSounds"/> entries: a roll that lands past them plays nothing. A track several entries share is
/// split before one entry's volume, wait or loop changes, so no other alternative moves. Pitch,
/// modulation, routing, attributes other than Loop, and markers are never touched. Dalamud-free.
/// </summary>
internal static partial class ScdEdits
{
    public const float MaxFileVolume = 2f;
    /// <summary>How many of a random set's entries the game plays (measured 2026-11-22); entries past these never play.</summary>
    public const int MaxPlayedSounds = 16;

    /// <summary>The percent of a set's rolls that land on entries past <see cref="MaxPlayedSounds"/>: 0 for a set of 16 or fewer, null when <see cref="Shares"/> can't read its chances.</summary>
    public static int? PastPlayedShare(ScdModelSound sound) => Shares(sound)?.Shares.Skip(MaxPlayedSounds).Sum();

    /// <summary>A GroupRandom set's chances, or null when its limits don't count up from order 0 to at most 100.</summary>
    public static ScdShares? Shares(ScdModelSound sound)
    {
        if (sound.Type != ScdSound.GroupRandom || sound.Entries.Count == 0)
            return null;
        var shares = ImmutableArray.CreateBuilder<int>(sound.Entries.Count);
        var previous = 0;
        for (var i = 0; i < sound.Entries.Count; i++)
        {
            var entry = sound.Entries[i];
            if (entry.Order != i || entry.Limit < previous || entry.Limit > 100)
                return null;
            shares.Add(entry.Limit - previous);
            previous = entry.Limit;
        }
        return new ScdShares(shares.MoveToImmutable(), 100 - previous);
    }

    /// <summary>Writes whole-percent chances as running-total limits with order = index; what is left of 100 plays nothing.</summary>
    public static void SetShares(ScdModelSound sound, IReadOnlyList<int> shares)
    {
        RequireRandomSet(sound);
        if (shares.Count != sound.Entries.Count)
            throw new ArgumentException("Every sound needs a chance.", nameof(shares));
        if (shares.Any(s => s < 0) || shares.Sum() > 100)
            throw new ArgumentOutOfRangeException(nameof(shares), "Chances must be 0% or more and total at most 100%.");
        var total = 0;
        for (var i = 0; i < shares.Count; i++)
        {
            total += shares[i];
            sound.Entries[i] = sound.Entries[i] with { Limit = (short)total, Order = (short)i };
        }
    }

    /// <summary>Writes raw limit and order pairs, for sets that follow their own rule.</summary>
    public static void SetLimits(ScdModelSound sound, IReadOnlyList<(short Limit, short Order)> raw)
    {
        RequireRandomSet(sound);
        if (raw.Count != sound.Entries.Count)
            throw new ArgumentException("Every sound needs a limit.", nameof(raw));
        for (var i = 0; i < raw.Count; i++)
            sound.Entries[i] = sound.Entries[i] with { Limit = raw[i].Limit, Order = raw[i].Order };
    }

    /// <summary>The track's first Volume command's value, or 1 when it has none.</summary>
    public static float TrackVolume(ScdModel m, int track)
        => track >= 0 && track < m.Tracks.Count && m.Tracks[track].Commands.Find(c => c.Type == ScdTrack.Volume) is { } volume
            ? BinaryPrimitives.ReadSingleLittleEndian(volume.Payload) : 1f;

    /// <summary>The loudest track volume among the sound's entries; 1 when none has a track or all are silent.</summary>
    public static float TopTrackVolume(ScdModel m, int sound)
    {
        var top = sound >= 0 && sound < m.Sounds.Count
            ? m.Sounds[sound].Entries.Where(e => e.Track >= 0 && e.Track < m.Tracks.Count).Select(e => TrackVolume(m, e.Track)).DefaultIfEmpty(1f).Max()
            : 1f;
        return top > 0 && float.IsFinite(top) ? top : 1f;
    }

    /// <summary>Sets one entry's track volume (0 or more; above 1 plays louder than the audio), adding a Volume command just before KeyOn when the track has none.</summary>
    public static void SetTrackVolume(ScdModel m, int sound, int entry, float volume)
    {
        if (!(volume >= 0 && float.IsFinite(volume)))
            throw new ArgumentOutOfRangeException(nameof(volume), "A sound's volume can't be below 0%.");
        var commands = m.Tracks[OwnTrack(m, sound, entry)].Commands;
        var payload = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(payload, volume);
        var at = commands.FindIndex(c => c.Type == ScdTrack.Volume);
        if (at >= 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), BinaryPrimitives.ReadInt32LittleEndian(commands[at].Payload.AsSpan(4)));
            commands[at] = commands[at] with { Payload = payload };
            return;
        }
        RequireNoJumps(commands);
        var keyOn = commands.FindIndex(c => c.Type == ScdTrack.KeyOn);
        commands.Insert(keyOn >= 0 ? keyOn : commands.Count - 1, new ScdCommand(ScdTrack.Volume, payload));
    }

    /// <summary>How long the track waits after KeyOn, in milliseconds: the sum of its Interval commands from KeyOn to the first KeyOff (or End).</summary>
    public static int Wait(ScdModel m, int track)
    {
        if (track < 0 || track >= m.Tracks.Count)
            return 0;
        var commands = m.Tracks[track].Commands;
        var keyOn = commands.FindIndex(c => c.Type == ScdTrack.KeyOn);
        return keyOn < 0 ? 0 : Intervals(commands, keyOn).Sum(i => BinaryPrimitives.ReadInt32LittleEndian(commands[i].Payload));
    }

    /// <summary>Sets how long one entry's track waits after KeyOn, by changing its last Interval before KeyOff (or adding one just before KeyOff).</summary>
    public static void SetWait(ScdModel m, int sound, int entry, int milliseconds)
    {
        CheckWait(m.Tracks[ExistingTrack(m, sound, entry)].Commands, milliseconds);
        WriteWait(m.Tracks[OwnTrack(m, sound, entry)].Commands, milliseconds);
    }

    /// <summary>Refuses a wait the track can't take: negative, a track without KeyOn, one that loops or jumps, or less than its earlier pauses.</summary>
    private static void CheckWait(List<ScdCommand> track, int milliseconds)
    {
        if (milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "A wait can't be negative.");
        var keyOn = track.FindIndex(c => c.Type == ScdTrack.KeyOn);
        if (keyOn < 0)
            throw new InvalidDataException("This sound's track never starts its audio, so you can't set a wait.");
        if (track.Any(c => c.Type is ScdTrack.LoopStart or ScdTrack.LoopEnd || Jumps(c)))
            throw new InvalidDataException("This sound's track loops, so you can't set a wait.");
        if (milliseconds < Intervals(track, keyOn).SkipLast(1).Sum(i => BinaryPrimitives.ReadInt32LittleEndian(track[i].Payload)))
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "This track already waits longer than that.");
    }

    /// <summary>Sets the last Interval between KeyOn and KeyOff so those waits add up to <paramref name="milliseconds"/>, adding one just before KeyOff when there is none.</summary>
    private static void WriteWait(List<ScdCommand> track, int milliseconds)
    {
        CheckWait(track, milliseconds);
        var keyOn = track.FindIndex(c => c.Type == ScdTrack.KeyOn);
        var intervals = Intervals(track, keyOn);
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, milliseconds - intervals.SkipLast(1).Sum(i => BinaryPrimitives.ReadInt32LittleEndian(track[i].Payload)));
        if (intervals.Length == 0)
            track.Insert(WaitEnd(track, keyOn), new ScdCommand(ScdTrack.Interval, payload));
        else
            track[intervals[^1]] = track[intervals[^1]] with { Payload = payload };
    }

    /// <summary>The Interval commands that time KeyOff: from KeyOn to the first KeyOff (or End). Intervals after KeyOff time the release.</summary>
    private static int[] Intervals(List<ScdCommand> track, int keyOn)
        => [.. Enumerable.Range(keyOn, WaitEnd(track, keyOn) - keyOn).Where(i => track[i].Type == ScdTrack.Interval)];

    /// <summary>The first KeyOff (or End) after KeyOn, or the track's end.</summary>
    private static int WaitEnd(List<ScdCommand> track, int keyOn)
    {
        var at = track.FindIndex(keyOn + 1, c => c.Type is ScdTrack.KeyOff or ScdTrack.End);
        return at >= 0 ? at : track.Count;
    }

    /// <summary>Jump and ZeroOneJump move by byte offsets inside the track, so nothing may be added before them.</summary>
    private static bool Jumps(ScdCommand command) => command.Type is ScdTrack.Jump or ZeroOneJump;

    private const int ZeroOneJump = 0x3E;

    /// <summary>An audio entry's length in whole milliseconds, rounded up; 0 for no audio or an unknown length.</summary>
    public static int AudioMilliseconds(ScdModel m, int audio)
        => audio >= 0 && audio < m.Audio.Count ? Milliseconds(m.Audio[audio]) : 0;

    /// <summary>The whole sound's volume, 0 to 2 (above 1 may clip).</summary>
    public static void SetVolume(ScdModelSound sound, float volume)
    {
        if (!(volume >= 0 && volume <= MaxFileVolume))
            throw new ArgumentOutOfRangeException(nameof(volume), "The volume must be between 0% and 200%.");
        sound.Volume = volume;
    }

    /// <summary>A Point layout's hearing range: full volume within <paramref name="fullWithin"/> (max range), silent past <paramref name="silentPast"/> (min range).</summary>
    public static void SetRange(ScdModel m, int sound, float fullWithin, float silentPast)
    {
        if (!(fullWithin > 0 && fullWithin <= silentPast && float.IsFinite(silentPast)))
            throw new ArgumentOutOfRangeException(nameof(fullWithin), "Full volume must reach past 0 and end before the sound goes silent.");
        if (m.MaxRange(sound) == null)
            throw new InvalidDataException("This sound's hearing range can't be changed.");
        var layout = m.Layouts[sound]!;
        BinaryPrimitives.WriteSingleLittleEndian(layout.AsSpan(48), fullWithin);
        BinaryPrimitives.WriteSingleLittleEndian(layout.AsSpan(52), silentPast);
    }

    /// <summary>The channel (bus) the sound plays on.</summary>
    public static void SetBus(ScdModelSound sound, int bus)
    {
        if (bus is < 0 or > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bus), "The channel must be between 0 and 255.");
        sound.Bus = bus;
    }

    /// <summary>
    /// The Loop attribute. Turning it on also gives every Vorbis or MS-ADPCM audio the sound plays
    /// that has no loop points a loop over all of it, in the codec's units (Vorbis data bytes,
    /// MS-ADPCM samples), as <c>TimelineEffectFiles.WithLoopPoints</c> does, and the track of each entry
    /// whose audio plays the loop shape looping files have (<see cref="LoopTrack"/>): the attribute alone
    /// plays a one-shot track once. Turning it off takes the loop off those tracks (<see cref="UnloopTracks"/>);
    /// the loop points stay. Audio another sound plays too is copied before it gets loop points: they would keep that sound
    /// from being cut (<see cref="ScdAudioCut.Apply"/>).
    /// </summary>
    public static void SetLoop(ScdModel m, int sound, bool on)
    {
        var target = RequireSound(m, sound);
        if (target.Type == ScdSound.Empty)
            throw new InvalidDataException("This sound can't loop.");
        target.Attributes = on ? target.Attributes | ScdSound.LoopAttribute : target.Attributes & ~ScdSound.LoopAttribute;
        if (!on)
        {
            UnloopTracks(m, sound);
            return;
        }
        foreach (var index in target.Entries.Select(e => e.Audio).Where(a => a >= 0 && a < m.Audio.Count).Distinct().ToArray())
        {
            var audio = m.Audio[index];
            if (audio.Codec is not (ScdCodec.Vorbis or ScdCodec.MsAdpcm) || audio.Data.Length == 0 || audio.LoopEnd > audio.LoopStart)
                continue;
            if (m.Sounds.Where((_, i) => i != sound).Any(s => s.Entries.Any(e => e.Audio == index)))
            {
                m.Audio.Add(audio = Fresh(audio));
                target.Entries = [.. target.Entries.Select(e => e.Audio == index ? e with { Audio = m.Audio.Count - 1 } : e)];
            }
            audio.LoopStart = 0;
            audio.LoopEnd = audio.Codec == ScdCodec.Vorbis ? audio.Data.Length : checked((int)Math.Round(audio.Seconds * audio.SampleRate));
        }
        LoopTracks(m, sound, pointedOnly: false);
    }

    /// <summary>
    /// Gives the track of each entry of <paramref name="sound"/> whose audio plays the loop shape (<see cref="LoopTrack"/>), only
    /// those whose audio has loop points when <paramref name="pointedOnly"/>. The attribute and the loop points aren't touched.
    /// </summary>
    internal static void LoopTracks(ScdModel m, int sound, bool pointedOnly)
    {
        var entries = RequireSound(m, sound).Entries;
        for (var i = 0; i < entries.Count; i++)
            if (PlayedTrack(m, entries[i]) is { } track && m.Audio[entries[i].Audio] is var audio && (!pointedOnly || audio.LoopEnd > audio.LoopStart) &&
                LoopTrack(m.Tracks[track].Commands, audio) is { } looped)
                m.Tracks[OwnTrack(m, sound, i)].Commands = looped;
    }

    /// <summary>
    /// Takes LoopStart and LoopEnd off the track of each entry of <paramref name="sound"/> whose audio plays, and adds a KeyOff
    /// before End when none follows KeyOn: a loop track as <see cref="SetLoop"/> writes it comes back as KeyOn, Interval, KeyOff,
    /// End. Tracks that jump stay as they are. The attribute and the loop points aren't touched.
    /// </summary>
    internal static void UnloopTracks(ScdModel m, int sound)
    {
        var entries = RequireSound(m, sound).Entries;
        for (var i = 0; i < entries.Count; i++)
            if (PlayedTrack(m, entries[i]) is { } track && Unlooped(m.Tracks[track].Commands) is { } once)
                m.Tracks[OwnTrack(m, sound, i)].Commands = once;
    }

    /// <summary>The entry's track when it has one and its audio plays; else null.</summary>
    private static int? PlayedTrack(ScdModel m, ScdModelEntry entry) =>
        entry.Track >= 0 && entry.Track < m.Tracks.Count && entry.Audio >= 0 && entry.Audio < m.Audio.Count &&
        m.Audio[entry.Audio] is { Null: false } audio && audio.Codec != ScdCodec.Empty && audio.Data.Length > 0 ? entry.Track : null;

    /// <summary>
    /// <paramref name="track"/> in the shape every looping vanilla and mod SCD measured has: up to KeyOn as it was, the
    /// commands other than Interval it had before KeyOff, then LoopStart, Interval (the audio's length), LoopEnd, End, with
    /// no KeyOff. A track that already loops is kept, but when its loop is one Interval and the audio loops whole, that
    /// Interval follows the audio's length (a cut can shorten it). An unknown length uses the track's wait. Null when
    /// nothing changes: a track that jumps, never starts its audio or doesn't end on End, or a length that is still unknown.
    /// </summary>
    private static List<ScdCommand>? LoopTrack(List<ScdCommand> track, ScdModelAudio audio)
    {
        var keyOn = track.FindIndex(c => c.Type == ScdTrack.KeyOn);
        if (keyOn < 0 || track.Any(Jumps))
            return null;
        var ms = Milliseconds(audio);
        var loopStart = track.FindIndex(c => c.Type == ScdTrack.LoopStart);
        if (loopStart >= 0 || track.Exists(c => c.Type == ScdTrack.LoopEnd))
        {
            if (ms <= 0 || !ScdGain.WholeLoop(audio) || loopStart < 0 || loopStart + 2 >= track.Count || track[loopStart + 1].Type != ScdTrack.Interval ||
                track[loopStart + 2].Type != ScdTrack.LoopEnd || BinaryPrimitives.ReadInt32LittleEndian(track[loopStart + 1].Payload) == ms)
                return null;
            var followed = Copy(track);
            followed[loopStart + 1] = new ScdCommand(ScdTrack.Interval, IntervalPayload(ms));
            return followed;
        }
        if (track[^1].Type != ScdTrack.End)
            return null;
        if (ms <= 0)
            ms = Intervals(track, keyOn).Sum(i => BinaryPrimitives.ReadInt32LittleEndian(track[i].Payload));
        if (ms <= 0)
            return null;
        var stop = WaitEnd(track, keyOn);
        return
        [
            .. Copy(track.GetRange(0, keyOn + 1)),
            .. Copy(track.GetRange(keyOn + 1, stop - keyOn - 1).FindAll(c => c.Type != ScdTrack.Interval)),
            new ScdCommand(ScdTrack.LoopStart, new byte[8]),
            new ScdCommand(ScdTrack.Interval, IntervalPayload(ms)),
            new ScdCommand(ScdTrack.LoopEnd, []),
            new ScdCommand(ScdTrack.End, []),
        ];
    }

    /// <summary><paramref name="track"/> without LoopStart and LoopEnd, with a KeyOff before End when none follows KeyOn; null when it jumps or lacks either loop command.</summary>
    private static List<ScdCommand>? Unlooped(List<ScdCommand> track)
    {
        if (track.Any(Jumps) || !track.Exists(c => c.Type == ScdTrack.LoopStart) || !track.Exists(c => c.Type == ScdTrack.LoopEnd))
            return null;
        var once = Copy(track.FindAll(c => c.Type is not (ScdTrack.LoopStart or ScdTrack.LoopEnd)));
        var keyOn = once.FindIndex(c => c.Type == ScdTrack.KeyOn);
        if (keyOn >= 0 && once.FindIndex(keyOn + 1, c => c.Type == ScdTrack.KeyOff) < 0 && once.FindIndex(keyOn + 1, c => c.Type == ScdTrack.End) is >= 0 and var end)
            once.Insert(end, new ScdCommand(ScdTrack.KeyOff, []));
        return once;
    }

    private static List<ScdCommand> Copy(List<ScdCommand> commands) => [.. commands.Select(c => c with { Payload = c.Payload.ToArray() })];

    private static byte[] IntervalPayload(int milliseconds)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, milliseconds);
        return payload;
    }

    /// <summary>
    /// Sets the extra block's play length to the longest audio the sound plays, when it has one.
    /// It stays as it is when any audio the sound plays has an unknown length (Seconds 0), or when
    /// the longest is 0.
    /// </summary>
    public static void UpdatePlayLength(ScdModel m, int sound)
    {
        var target = RequireSound(m, sound);
        if (target.ExtraAt < 0)
            return;
        var played = target.Entries.Select(e => e.Audio).Where(a => a >= 0 && a < m.Audio.Count && m.Audio[a] is { Null: false } audio && audio.Codec != ScdCodec.Empty).ToArray();
        if (played.Any(a => !(m.Audio[a].Seconds > 0)))
            return;
        var longest = played.Length == 0 ? 0 : played.Max(a => AudioMilliseconds(m, a));
        if (longest > 0)
            target.PlayLength = longest;
    }

    private static void RequireRandomSet(ScdModelSound sound)
    {
        if (sound.Type != ScdSound.GroupRandom)
            throw new InvalidDataException("Only a random set has chances.");
    }

    private static void RequireNoJumps(List<ScdCommand> commands)
    {
        if (commands.Any(Jumps))
            throw new InvalidDataException("This sound's track jumps, so nothing can be added to it.");
    }

    private static int ExistingTrack(ScdModel m, int sound, int entry)
    {
        var track = RequireEntry(m, sound, entry).Track;
        return track >= 0 && track < m.Tracks.Count ? track : throw new InvalidDataException("This sound has no track.");
    }

    private static ScdModelSound RequireSound(ScdModel m, int sound)
        => sound >= 0 && sound < m.Sounds.Count ? m.Sounds[sound] : throw new InvalidDataException("The sound file doesn't have that sound.");

    private static ScdModelEntry RequireEntry(ScdModel m, int sound, int entry)
    {
        var entries = RequireSound(m, sound).Entries;
        return entry >= 0 && entry < entries.Count ? entries[entry] : throw new InvalidDataException("This sound doesn't have that alternative.");
    }

    /// <summary>The entry's track, copied first when any other entry of any sound plays it too.</summary>
    private static int OwnTrack(ScdModel m, int sound, int entry)
    {
        var track = ExistingTrack(m, sound, entry);
        var shared = m.Sounds.Select((s, si) => s.Entries.Where((e, ei) => e.Track == track && (si != sound || ei != entry)).Any()).Any(x => x);
        if (!shared)
            return track;
        var copy = m.Tracks[track].Clone();
        copy.Trailing = [];
        m.Tracks.Add(copy);
        m.Sounds[sound].Entries[entry] = m.Sounds[sound].Entries[entry] with { Track = m.Tracks.Count - 1 };
        return m.Tracks.Count - 1;
    }
}
