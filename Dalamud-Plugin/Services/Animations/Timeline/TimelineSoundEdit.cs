using System.Collections.Immutable;
using InstantEdit.Services.Audio;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// The sound an edit changes: a sound file's game path, in any case, and the sound index the events
/// play (C063 "SoundIndex"). Every event that plays that sound of that file shares one edit.
/// </summary>
internal readonly record struct TimelineSoundKey(string Path, int Sound)
{
    public const string SoundIndexField = "SoundIndex";

    public bool Equals(TimelineSoundKey other) => Sound == other.Sound && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Path ?? ""), Sound);

    /// <summary>The sound <paramref name="ev"/> plays; null when it is not a sound event with a file.</summary>
    public static TimelineSoundKey? Of(TimelineEvent ev) =>
        ev.Magic == "C063" && !string.IsNullOrEmpty(ev.Path)
            ? new TimelineSoundKey(ev.Path, (int)(ev.Values?.GetValueOrDefault(SoundIndexField) ?? 0))
            : null;
}

/// <summary>One alternative of an edited sound.</summary>
/// <param name="Id">"o" + its entry in the file for one of the file's own, "a" + a number for one added in the editor. Pins name it.</param>
/// <param name="Entry">Which entry of the import's sound 0 it plays when <paramref name="Import"/> is set; else its entry in the file.</param>
/// <param name="Import">The game path of an imported sound file whose audio it plays (added, or replacing the file's own); null for the file's own audio.</param>
/// <param name="Share">Its chance in whole percents, for a set whose limits follow the convention.</param>
/// <param name="Limit">Its raw limit, for a set with custom limits.</param>
/// <param name="Order">Its raw order, for a set with custom limits.</param>
/// <param name="Volume">Its track volume, 0 or more (above 1 plays louder than its audio); null keeps the file's.</param>
/// <param name="WaitMs">How long its track waits after starting the audio; null keeps the file's.</param>
internal sealed record TimelineSoundAlternative(string Id, int Entry, string? Import, int Share, short Limit, short Order, float? Volume, int? WaitMs)
{
    public const string OwnPrefix = "o", AddedPrefix = "a";

    /// <summary>The file's own entry this alternative is (or replaces); -1 for an added one.</summary>
    public int Own => Id.StartsWith(OwnPrefix, StringComparison.Ordinal) && int.TryParse(Id.AsSpan(1), out var entry) ? entry : -1;
}

/// <summary>
/// The changes to one sound of one file: the full list of alternatives in order (one the file has
/// that is missing here is removed) and the file settings, each null to keep the file's. Saving,
/// previewing and listening write it into the file (<see cref="TimelineSoundEdits.Apply"/>).
/// </summary>
/// <param name="Custom">The set's limits don't follow the running-total convention: <see cref="TimelineSoundAlternative.Limit"/> and Order are written as they are.</param>
/// <param name="FullWithin">The Point layout's max range: full volume within it.</param>
/// <param name="SilentPast">The Point layout's min range: silent past it.</param>
/// <param name="Bus">The channel the sound plays on.</param>
/// <param name="Random">Make a one-shot a random set (<see cref="ScdEdits.ToRandom"/>) before adding sounds.</param>
/// <param name="Volume">The file's own volume, 0 to 2, which older saves carry; the Volume slider sets <paramref name="VolumeDb"/>.</param>
/// <param name="VolumeDb">
/// The gain baked into the audio, in dB (<see cref="ScdGain.Apply"/>); where the audio can't be reworked, the file's own volume
/// times it, at most 2.0. Null keeps the audio. It replaces <paramref name="Volume"/>, which older saves still carry.
/// </param>
/// <param name="Gain">
/// A factor on every track's volume that saves from the percent slider carry: read as dB (<see cref="TimelineSoundEdits.GainDb"/>),
/// never set any more. Null for none.
/// </param>
/// <param name="PlayFrom">Where every alternative's audio starts playing, in seconds into it (<see cref="SoundTrim"/>); null plays from the start.</param>
/// <param name="PlayTo">Where every alternative's audio stops, in seconds into it; one shorter than this plays to its own end. Null plays to the end.</param>
/// <param name="FadeOut">How long the audio fades out before it stops, in seconds; null doesn't fade.</param>
internal sealed record TimelineSoundEdit(ImmutableArray<TimelineSoundAlternative> Alternatives, bool Custom, float? Volume = null,
    float? FullWithin = null, float? SilentPast = null, int? Bus = null, bool? Loop = null, bool Random = false, float? VolumeDb = null,
    float? PlayFrom = null, float? PlayTo = null, float? FadeOut = null, float? Gain = null)
{
    public bool Equals(TimelineSoundEdit? other) =>
        other is not null && (ReferenceEquals(this, other) ||
            Custom == other.Custom && Volume == other.Volume && FullWithin == other.FullWithin && SilentPast == other.SilentPast &&
            Bus == other.Bus && Loop == other.Loop && Random == other.Random && VolumeDb == other.VolumeDb && Gain == other.Gain &&
            PlayFrom == other.PlayFrom && PlayTo == other.PlayTo && FadeOut == other.FadeOut &&
            List(Alternatives).SequenceEqual(List(other.Alternatives)));

    public override int GetHashCode() =>
        HashCode.Combine(HashCode.Combine(List(Alternatives).Length, Custom, Volume, Bus, Loop, Random, VolumeDb), PlayFrom, PlayTo, FadeOut, Gain);

    private static ImmutableArray<TimelineSoundAlternative> List(ImmutableArray<TimelineSoundAlternative> list) => list.IsDefault ? [] : list;
}

/// <summary>Reading and writing sound edits. Dalamud-free.</summary>
internal static partial class TimelineSoundEdits
{
    /// <summary>The edit that changes nothing: the sound's own alternatives with their chances, or raw limits when they don't follow the convention.</summary>
    public static TimelineSoundEdit Initial(ScdModel m, int sound)
    {
        var target = m.Sounds[sound];
        var shares = ScdEdits.Shares(target);
        var single = target.Entries.Count == 1;
        return new TimelineSoundEdit(
            [.. target.Entries.Select((e, i) => new TimelineSoundAlternative($"{TimelineSoundAlternative.OwnPrefix}{i}", i, null,
                shares?.Shares[i] ?? (single ? 100 : 0), e.Limit, e.Order, null, null))],
            Custom: target.Random && shares == null);
    }

    /// <summary>
    /// The gain in dB <paramref name="edit"/> bakes into the audio: its <see cref="TimelineSoundEdit.VolumeDb"/>, with a percent-slider
    /// save's <see cref="TimelineSoundEdit.Gain"/> added as dB, clamped to the slider's range and rounded to its step (a gain of 0 is
    /// the bottom). Null when it carries neither.
    /// </summary>
    public static float? GainDb(TimelineSoundEdit? edit)
    {
        if (edit?.Gain is not { } gain)
            return edit?.VolumeDb;
        var db = (edit.VolumeDb ?? 0) + (gain > 0 ? 20 * MathF.Log10(gain) : float.NegativeInfinity);
        return Math.Clamp(MathF.Round(db / ScdGain.StepDb) * ScdGain.StepDb, ScdGain.MinDb, ScdGain.MaxDb);
    }

    /// <summary><paramref name="edit"/> without its cut and its dB, the parts that rework the audio; null stays null.</summary>
    public static TimelineSoundEdit? WithoutRework(TimelineSoundEdit? edit) =>
        SoundTrim.Without(edit) is { } without ? without with { VolumeDb = null, Gain = null } : null;

    /// <summary>
    /// An alternative's volume as its row shows it, 0 to 1: its track volume against the loudest track of
    /// <paramref name="original"/> (the file as read), so the rows don't move while one is dragged. An added sound copies the
    /// file's first track.
    /// </summary>
    public static float RowVolume(ScdModel original, int sound, TimelineSoundAlternative alternative)
    {
        var entries = original.Sounds[sound].Entries;
        var track = alternative.Own is >= 0 and var own && own < entries.Count ? entries[own].Track
            : entries.FindIndex(e => e.Track >= 0 && e.Track < original.Tracks.Count) is >= 0 and var first ? entries[first].Track : -1;
        return (alternative.Volume ?? ScdEdits.TrackVolume(original, track)) / ScdEdits.TopTrackVolume(original, sound);
    }

    /// <summary>
    /// <paramref name="original"/> with <paramref name="edit"/> written into its sound
    /// <paramref name="sound"/>, and the alternatives' ids in the written entry order. In order: a
    /// one-shot becomes a random set, replaced sounds come in, missing ones go, added ones come in
    /// (their files from <paramref name="import"/> by game path), then chances, each alternative's
    /// volume and wait, the file settings and the play length; what nothing plays is dropped. An
    /// edit that changes nothing returns <paramref name="original"/> itself.
    /// </summary>
    public static (byte[] Bytes, ImmutableArray<string> Ids) Apply(byte[] original, int sound, TimelineSoundEdit edit, Func<string, byte[]?> import)
    {
        var (bytes, ids, _) = ApplyModel(original, sound, edit, import);
        return (bytes, ids);
    }

    /// <summary>
    /// <see cref="Apply"/>, also giving the written file's model, so a caller needn't read the file again. <paramref name="maxSounds"/>
    /// above the game's 16 is only for showing an edit made past it (never for saving).
    /// </summary>
    public static (byte[] Bytes, ImmutableArray<string> Ids, ScdModel Model) ApplyModel(byte[] original, int sound, TimelineSoundEdit edit,
        Func<string, byte[]?> import, int maxSounds = ScdEdits.MaxPlayedSounds)
    {
        var m = ScdModel.Read(original);
        if (sound < 0 || sound >= m.Sounds.Count)
            throw new InvalidDataException("The sound file doesn't have that sound.");
        var initial = Initial(m, sound);
        if (edit.Equals(initial))
            return (original, [.. initial.Alternatives.Select(a => a.Id)], m);
        var target = m.Sounds[sound];
        var fileVolume = target.Volume;
        var wanted = edit.Alternatives.IsDefault ? [] : edit.Alternatives;
        if (wanted.IsEmpty)
            throw new InvalidDataException("A sound needs at least one alternative.");
        if (edit.Random && target.Type == ScdSound.Normal)
            ScdEdits.ToRandom(target);
        var clips = new Dictionary<string, ImmutableArray<ScdClip>>(StringComparer.OrdinalIgnoreCase);
        ScdClip Clip(string path, int entry)
        {
            if (!clips.TryGetValue(path, out var list))
                clips[path] = list = ScdEdits.Clips(import(path) ?? throw new InvalidDataException($"Added sound {Path.GetFileName(path)} is missing."));
            return entry >= 0 && entry < list.Length ? list[entry] : throw new InvalidDataException($"{Path.GetFileName(path)} doesn't have that sound.");
        }
        var ids = Enumerable.Range(0, target.Entries.Count).Select(i => $"{TimelineSoundAlternative.OwnPrefix}{i}").ToList();
        foreach (var alternative in wanted.Where(a => a.Own >= 0 && a.Import != null))
            ScdEdits.Replace(m, sound, IndexOf(ids, alternative.Id), Clip(alternative.Import!, alternative.Entry));
        // Removed sounds go before added ones, so a set at the game's 16 can swap one for another. A set keeps one entry;
        // when that one goes too, the first added sound takes its place.
        var keep = wanted.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        // Added sounds copy the set's first track as it was before the removals, as when they were added.
        int? template = target.Entries.FindIndex(e => e.Track >= 0 && e.Track < m.Tracks.Count) is >= 0 and var first ? target.Entries[first].Track : null;
        for (var i = ids.Count - 1; i >= 0; i--)
            if (!keep.Contains(ids[i]) && target.Entries.Count > 1)
            {
                ScdEdits.Remove(m, sound, i);
                ids.RemoveAt(i);
            }
        var adds = wanted.Where(a => a.Own < 0).ToList();
        ScdClip AddedClip(TimelineSoundAlternative a) => Clip(a.Import ?? throw new InvalidDataException("An added sound has no file."), a.Entry);
        if (adds.Count > 0 && ids.Count == 1 && !keep.Contains(ids[0]))
        {
            ScdEdits.Replace(m, sound, 0, AddedClip(adds[0]));
            ids[0] = adds[0].Id;
            adds.RemoveAt(0);
        }
        foreach (var alternative in adds)
        {
            ScdEdits.Add(m, sound, AddedClip(alternative), template, maxSounds);
            ids.Add(alternative.Id);
        }
        // Only when the edit keeps sounds the file no longer has (it changed under the edit) is one left.
        if (ids.Any(id => !keep.Contains(id)))
            throw new InvalidDataException("The sound file doesn't have those sounds any more.");
        // Each entry's audio length before the rework: a wait of exactly that matches the audio, so it follows the new length.
        var fullMs = target.Entries.Select(e => ScdEdits.AudioMilliseconds(m, e.Audio)).ToArray();
        // A cut and the dB go into the audio in one rework. The dB alone goes into the file's own volume field (below) when
        // the audio can't be reworked; a cut can't go anywhere else, so it is refused.
        float? headerDb = null;
        var db = GainDb(edit) ?? 0;
        // A shorter sound added after the cut was set can't leave the start past its end: the start stops short of it.
        var shortest = target.Entries.Select(e => e.Audio >= 0 && e.Audio < m.Audio.Count ? m.Audio[e.Audio].Seconds : 0).Where(s => s > 0).DefaultIfEmpty(0).Min();
        var cut = edit.PlayFrom is { } from && shortest > 0 && from >= shortest
            ? edit with { PlayFrom = shortest > SoundTrim.MinSeconds ? (float)(shortest - SoundTrim.MinSeconds) : null }
            : edit;
        if (SoundTrim.IsSet(cut))
        {
            if (SoundTrim.Problem(m, sound) is { } reason)
                throw new InvalidDataException(reason);
            ScdGain.Apply(m, sound, db, cut);
        }
        else if (db != 0)
        {
            if (ScdGain.Problem(m, sound) == null)
                ScdGain.Apply(m, sound, db);
            else
                headerDb = db;
        }
        var byId = wanted.ToDictionary(a => a.Id, StringComparer.Ordinal);
        // Only a random set has chances; other types keep their entries as they are.
        if (target.Type == ScdSound.GroupRandom && edit.Custom)
            ScdEdits.SetLimits(target, [.. ids.Select(id => (byId[id].Limit, byId[id].Order))]);
        else if (target.Type == ScdSound.GroupRandom)
            ScdEdits.SetShares(target, [.. ids.Select(id => byId[id].Share)]);
        for (var i = 0; i < ids.Count; i++)
        {
            if (byId[ids[i]].Volume is { } volume)
                ScdEdits.SetTrackVolume(m, sound, i, volume);
            if (byId[ids[i]].WaitMs is { } wait)
                ScdEdits.SetWait(m, sound, i,
                    wait > 0 && wait == fullMs[i] && ScdEdits.AudioMilliseconds(m, target.Entries[i].Audio) is > 0 and var nowMs ? nowMs : wait);
        }
        if (headerDb is { } headerGain)
            ScdEdits.SetVolume(target, Math.Min(ScdEdits.MaxFileVolume, fileVolume * ScdGain.Factor(headerGain)));
        else if (edit.Volume is { } oldVolume)
            ScdEdits.SetVolume(target, oldVolume);
        if (edit.FullWithin != null || edit.SilentPast != null)
            ScdEdits.SetRange(m, sound, edit.FullWithin ?? m.MaxRange(sound) ?? 0, edit.SilentPast ?? m.MinRange(sound) ?? 0);
        if (edit.Bus is { } bus)
            ScdEdits.SetBus(target, bus);
        if (edit.Loop is { } loop)
            ScdEdits.SetLoop(m, sound, loop);
        // A sound that really loops (the mark, and loop points on its Vorbis and MS-ADPCM audio) keeps or gets the loop track, whose
        // wait follows a cut or dB that changed its length. One marked to loop without points plays once and gets none added.
        else if ((target.Attributes & ScdSound.LoopAttribute) != 0 &&
                 ScdGain.Played(m, target).Select(a => m.Audio[a]).Where(a => a.Codec is ScdCodec.Vorbis or ScdCodec.MsAdpcm).ToArray() is { Length: > 0 } coded &&
                 coded.All(a => a.LoopEnd > a.LoopStart))
            ScdEdits.SetLoop(m, sound, true);
        ScdEdits.UpdatePlayLength(m, sound);
        ScdEdits.Compact(m);
        var bytes = m.Write();
        if (ScdFile.Read(bytes).Sounds[sound].Tracks.Length != ids.Count)
            throw new InvalidDataException("The edited sound file couldn't be read.");
        return (bytes, [.. ids], m);
    }

    /// <summary>
    /// Each alternative's audio length in seconds before <paramref name="edit"/>'s cut, in written order (0 for one
    /// without audio): the edit written without its cut and dB, so no audio is reworked.
    /// </summary>
    public static ImmutableArray<double> FullSeconds(byte[] original, int sound, TimelineSoundEdit edit, Func<string, byte[]?> import)
    {
        var model = ApplyModel(original, sound, WithoutRework(edit)!, import, byte.MaxValue).Model;
        return [.. model.Sounds[sound].Entries.Select(e => e.Audio >= 0 && e.Audio < model.Audio.Count ? model.Audio[e.Audio].Seconds : 0)];
    }

    /// <summary>Whether two documents' sound edits are the same, by content; keys ignore the path's case.</summary>
    public static bool Same(IReadOnlyDictionary<TimelineSoundKey, TimelineSoundEdit> a, IReadOnlyDictionary<TimelineSoundKey, TimelineSoundEdit> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;
        foreach (var (key, edit) in a)
            if (!b.TryGetValue(key, out var other) || !edit.Equals(other))
                return false;
        return true;
    }

    private static int IndexOf(List<string> ids, string id)
    {
        var index = ids.IndexOf(id);
        return index >= 0 ? index : throw new InvalidDataException("The sound file doesn't have that sound any more.");
    }
}
