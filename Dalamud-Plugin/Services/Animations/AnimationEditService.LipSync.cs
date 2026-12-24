using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Lips made from sounds, built for a save or preview: <paramref name="Document"/> plays each from its clip, <paramref name="Entries"/>
/// are the clips to put in the expression library, each with its binding's fingerprint, and <paramref name="Records"/> say which sound
/// made each, for the library's marker.
/// </summary>
internal sealed record LipSyncBuild(TimelineDocument Document, ImmutableArray<(byte[] Pap, int EntryIndex, string Name, string Print)> Entries,
    ImmutableArray<GeneratedLip> Records);

/// <summary>Lips made from a sound's audio (<see cref="LipSyncLinks"/>), built into the expression library on Save and Preview.</summary>
internal sealed partial class AnimationEditService
{
    // The game lip every generated clip is baked into: its entry, timeline and track layout. Every face.pap has it.
    private const string LipTemplate = LipSyncRaces.TemplateLip;
    private const short LipEntryType = LipSyncRaces.TemplateLipType;
    // Baked clips by bake key, before their timeline names them: an unchanged sound isn't baked again on the next preview, and the same
    // audio under another file name reuses the bake.
    private const int MaxBuiltLips = 32;
    private readonly ConcurrentDictionary<string, LipBake> builtLips = new(StringComparer.Ordinal);

    /// <summary>
    /// A sound lips follow, read once for every face: its clip's <paramref name="Name"/>, the decoded audio, Mouth open, the audio's hash
    /// the name comes from (<see cref="LipSyncNames.AudioHash"/>), and the audio's analysis, made the first time a bake needs it.
    /// <paramref name="Weights"/> is what the lips' weight adds to the name and bake (<see cref="LipWeights.BakeText"/>, "" for none), and
    /// <paramref name="Points"/> over <paramref name="Frames"/> (the lips' length) the weight itself.
    /// </summary>
    private sealed record LipSound(string Name, string SoundPath, string FileName, AudioClip Audio, float MouthOpen, byte[] AudioHash,
        Lazy<LipSyncCurve> Curve, string Weights, ImmutableArray<MotionWeight> Points, int Frames);

    /// <summary>
    /// A face folder's lip to bake into, read once for every sound: <paramref name="Race"/>'s <paramref name="Face"/> nor1 lip
    /// (<see cref="LipTemplateAsync"/>) and its mouth shapes bases, the Mouth shapes layer's (<see cref="MouthBasesAsync"/>).
    /// </summary>
    private sealed record LipFace(string Race, string Face, AnimationTimelineSource Source, MotionClip Clip, byte[] Pap, byte[] Skeleton, int Entry,
        string Fingerprint, MouthBases Bases);

    /// <summary>
    /// The clips <paramref name="document"/>'s lips made from sounds play, for <paramref name="race"/>'s face folder <paramref name="face"/>:
    /// each analysed from the audio its sound plays as saved (<paramref name="lipSounds"/>, else read through the collection), baked into the
    /// face's own nor1 lip and named from the sound and Mouth open. Null when the document has no such lips.
    /// </summary>
    /// <exception cref="IOException">A sound can't be read for lip sync, or the face has no lip to start from.</exception>
    private async Task<LipSyncBuild?> MakeLipsAsync(AnimationCapture capture, string race, string face, TimelineDocument document,
        IReadOnlyDictionary<string, byte[]>? lipSounds, string workDirectory, CancellationToken token)
    {
        if (document.Events.IsDefault || !document.Events.Any(ev => ev.LipsOf != null))
            return null;
        if (!ushort.TryParse(race.AsSpan(1), out _) || race.Length != 5 || race[0] != 'c')
            throw new InvalidDataException("Lip sync requires a single race and face.");
        native.EnsureAvailable();
        Status = "Making the lip sync";
        var lipFace = await LipFaceAsync(capture, race, face, token);
        var (lipped, sounds, records) = await ReadLipSoundsAsync(capture, document, lipSounds, token);
        var bakeDirectory = Path.Combine(workDirectory, "lips");
        Directory.CreateDirectory(bakeDirectory);
        var entries = ImmutableArray.CreateBuilder<(byte[] Pap, int EntryIndex, string Name, string Print)>(sounds.Count);
        foreach (var sound in sounds)
        {
            token.ThrowIfCancellationRequested();
            entries.Add(await BakeLipAsync(lipFace, sound, null, $"Making lip sync from {sound.FileName}", bakeDirectory, token));
        }
        return new LipSyncBuild(lipped, entries.MoveToImmutable(), records);
    }

    /// <summary>
    /// The sounds <paramref name="document"/>'s lips made from sounds follow, from the audio each plays as saved (<paramref name="lipSounds"/>,
    /// else read through the collection), with the document playing each lip from its clip's name and the record of which sound made it.
    /// Each file is read once, each of its sounds decoded once and hashed once per Mouth open, off the game thread.
    /// </summary>
    /// <exception cref="IOException">A sound can't be read for lip sync.</exception>
    private async Task<(TimelineDocument Document, List<LipSound> Sounds, ImmutableArray<GeneratedLip> Records)> ReadLipSoundsAsync(
        AnimationCapture capture, TimelineDocument document, IReadOnlyDictionary<string, byte[]>? lipSounds, CancellationToken token)
    {
        var events = document.Events.ToBuilder();
        var sounds = new List<LipSound>();
        var records = ImmutableArray.CreateBuilder<GeneratedLip>();
        var models = new Dictionary<string, ScdModel>(StringComparer.Ordinal);
        var audios = new Dictionary<(string Path, int Entry, int Alternative), AudioClip>();
        var hashed = new Dictionary<(string Path, int Entry, int Alternative, float MouthOpen, string Weights), (AudioClip Audio, byte[] Hash)>();
        for (var i = 0; i < events.Count; i++)
        {
            var lips = events[i];
            if (lips.LipsOf == null)
                continue;
            token.ThrowIfCancellationRequested();
            if (LipSyncLinks.SoundOf(document, lips) is not { Path.Length: > 0 } sound)
                throw new InvalidDataException("Lip sync lost its linked sound. Undo or delete the lip sync.");
            var fileName = Path.GetFileName(sound.Path);
            var path = sound.Path.ToLowerInvariant();
            var entry = TimelineSoundKey.Of(sound)?.Sound ?? 0;
            // A save moves a pinned sound onto a copy holding only that alternative; a pin left on is one of the sound's own.
            var alternative = sound.Pin is { } pin && new TimelineSoundAlternative(pin, 0, null, 0, 0, 0, null, null).Own is >= 0 and var own ? own : 0;
            var mouthOpen = LipSyncLinks.ClampMouthOpen(lips.MouthOpen ?? 1f);
            var weights = LipWeights.BakeText(lips);
            if (!hashed.TryGetValue((path, entry, alternative, mouthOpen, weights), out var read))
            {
                var bytes = models.ContainsKey(path) ? null : await LipSoundBytesAsync(capture, sound.Path, lipSounds, fileName, token);
                read = await Task.Run(() =>
                {
                    if (!models.TryGetValue(path, out var model))
                        models[path] = model = LipSoundModel(bytes!, fileName);
                    if (!audios.TryGetValue((path, entry, alternative), out var audio))
                        audios[(path, entry, alternative)] = audio = LipSyncNames.Decode(model, entry, alternative, fileName);
                    return (audio, LipSyncNames.AudioHash(audio.Samples, audio.SampleRate, mouthOpen, weights));
                }, token);
                hashed[(path, entry, alternative, mouthOpen, weights)] = read;
            }
            var name = LipSyncNames.For(sound.Path, read.Hash);
            if (sounds.All(s => s.Name != name))
            {
                var audio = read.Audio;
                sounds.Add(new LipSound(name, sound.Path, fileName, audio, mouthOpen, read.Hash, new Lazy<LipSyncCurve>(() => LipSyncAudio.Analyse(audio)),
                    weights, LipWeights.OnLips(lips), lips.Duration));
            }
            var encoded = LipWeights.Encode(lips.Weights);
            records.Add(new GeneratedLip(name, sound.Path, entry, sound.Pin, Convert.ToHexString(read.Hash), mouthOpen, encoded.Length > 0 ? encoded : null));
            events[i] = lips with { Path = name, Pack = null };
        }
        return (document with { Events = events.ToImmutable() }, sounds, records.ToImmutable());
    }

    /// <summary><paramref name="race"/>'s face folder <paramref name="face"/> as lips are baked into it, read through the capture's collection.</summary>
    /// <exception cref="IOException">The face has no lip to start from, or its skeleton could not be matched.</exception>
    private async Task<LipFace> LipFaceAsync(AnimationCapture capture, string race, string face, CancellationToken token)
    {
        var template = await LipTemplateAsync(capture, $"chara/human/{race}/animation/{face}/resident/face.pap", token);
        var read = await MouthBasesAsync(template.Source, template.Clip, new TimelineCatalogKey(ushort.Parse(race.AsSpan(1)), face), token);
        return new LipFace(race, face, template.Source, template.Clip, template.Pap, template.Skeleton, template.Entry, template.Fingerprint, read.Bases);
    }

    /// <summary>
    /// <paramref name="sound"/>'s lip baked into <paramref name="face"/>, named for its use: the bake comes from <see cref="builtLips"/> or
    /// <paramref name="bakes"/> when its bake key is there, and goes into <paramref name="bakes"/>, or <see cref="builtLips"/> without them.
    /// <paramref name="status"/> shows while a bake runs, when given.
    /// </summary>
    private async Task<(byte[] Pap, int EntryIndex, string Name, string Print)> BakeLipAsync(LipFace face, LipSound sound,
        Dictionary<string, LipBake>? bakes, string? status, string bakeDirectory, CancellationToken token)
    {
        var audio = sound.Audio;
        // The bake key hashes every sample again: off the game thread, once per face and sound.
        var (name, key) = await Task.Run(() => LipSyncNames.NameAndKey(sound.SoundPath, sound.AudioHash, audio.Samples, audio.SampleRate, sound.MouthOpen,
            face.Race, face.Face, face.Bases, face.Fingerprint, sound.Weights), token);
        if (!builtLips.TryGetValue(key, out var built) && (bakes == null || !bakes.TryGetValue(key, out built)))
        {
            if (status != null)
                Status = status;
            var motion = await Task.Run(() => LipSyncClip.Build(face.Clip.Skeleton,
                LipSyncShapes.From(sound.Curve.Value, round: !face.Bases.Round.IsEmpty, wide: !face.Bases.Wide.IsEmpty), face.Bases, sound.MouthOpen, face.Clip.BlendHint,
                face.Clip.SourceTracks, face.Clip.ReferenceFollowers, sound.Points, sound.Frames), token);
            var frames = Math.Clamp((int)Math.Round(motion.Duration * TimelineDocument.Fps), 1, LipSyncAudio.MaxFrames);
            var target = face.Source.MotionTarget;
            var baked = await baker.ReplaceAsync(face.Pap, face.Skeleton, target.Clip, target.Capture, motion, bakeDirectory, _ => { }, token);
            // The stamp changes only the entry's timeline, so the bake's fingerprint is every stamped copy's.
            var binding = new AnimationPap(baked.Bytes).Entries[face.Entry].Binding;
            var print = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPap(baked.Bytes).GetValueOrDefault(binding, string.Empty));
            built = new LipBake(baked.Bytes, face.Entry, frames, print);
            if (bakes != null)
                bakes[key] = built;
            else
            {
                if (builtLips.Count >= MaxBuiltLips)
                    builtLips.Clear();
                builtLips[key] = built;
            }
        }
        // The bake's own entry: a face mod changed since may hold its lip at another one.
        return await Task.Run(() => built.As(name), token);
    }

    /// <summary>A sound file lips follow, as the save writes it (<paramref name="lipSounds"/>) or through the collection.</summary>
    private async Task<byte[]> LipSoundBytesAsync(AnimationCapture capture, string gamePath, IReadOnlyDictionary<string, byte[]>? lipSounds,
        string fileName, CancellationToken token)
    {
        try
        {
            return lipSounds != null && lipSounds.TryGetValue(gamePath, out var given) ? given
                : (await ReadSoundAsync(capture.CollectionId, gamePath, token)).Bytes;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException)
        {
            throw new IOException(LipSyncNames.Unreadable(fileName), e);
        }
    }

    /// <summary>A sound file lips follow, read (<see cref="LipSoundBytesAsync"/>) and parsed.</summary>
    private static ScdModel LipSoundModel(byte[] bytes, string fileName)
    {
        try
        {
            return ScdModel.Read(bytes);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException)
        {
            throw new IOException(LipSyncNames.Unreadable(fileName), e);
        }
    }

    /// <summary>
    /// The face's nor1 lip in its resident face.pap, as <paramref name="owner"/>'s collection gives it: decoded on the face skeleton,
    /// with the file, the skeleton's bytes, its entry and its binding's fingerprint, to bake generated lips into.
    /// </summary>
    private async Task<(AnimationTimelineSource Source, MotionClip Clip, byte[] Pap, byte[] Skeleton, int Entry, string Fingerprint)> LipTemplateAsync(
        AnimationCapture owner, string gamePath, CancellationToken token)
    {
        var (resource, bytes) = await resources.ReadAsync(owner.CollectionId, gamePath, token);
        var pap = new AnimationPap(bytes);
        var found = Enumerable.Range(0, pap.Entries.Length).Where(i => pap.Entries[i].Name == LipTemplate && pap.Entries[i].Type == LipEntryType).ToArray();
        if (found.Length != 1)
            throw new IOException("Your character's face has no lip sync to start from.");
        var entry = found[0];
        var binding = pap.Entries[entry].Binding;
        var (fingerprint, seconds) = await framework.RunOnFrameworkThread(() =>
            (AnimationRuntime.InspectPap(bytes).GetValueOrDefault(binding, string.Empty),
             AnimationRuntime.InspectPapDurations(bytes).TryGetValue(binding, out var length) ? length : 0f));
        var clip = new AnimationClip(gamePath, LipTemplate, binding, 1, 0, FaceSkeletonPath(gamePath), BindingFingerprint: fingerprint, Duration: seconds);
        clip = clip with { Resolution = await skeletons.ResolveAsync(owner.CollectionId, clip, bytes, owner.LoadedResourcePaths, null, null, token) };
        var capture = owner with
        {
            Id = FaceCaptureId(owner.Id, gamePath, LipTemplate), DisplayName = LipTemplate, Clip = clip, Startup = null,
            ExpressionTimeline = null, Sources = [resource], FamilyPaths = [gamePath],
        };
        var source = await LoadTimelineAsync(capture, false, token);
        if (source.MotionTarget.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new IOException("Your character's face skeleton could not be matched for lip sync.");
        var motion = await DecodeMotionAsync(source, _ => { }, token);
        var skeleton = (await resources.ReadSkeletonAsync(owner.CollectionId, selected.Source, token)).Bytes;
        return (source, motion, bytes, skeleton, entry, fingerprint);
    }

    /// <summary>
    /// The lips made from sounds the library playing as <paramref name="pack"/> records, for <paramref name="race"/>'s face folder
    /// <paramref name="face"/> as <paramref name="collection"/> gives it: its Instant Edit marker's, and those its mod's own pack holds
    /// (<see cref="ModLipRecords"/>), each name once; none when there is no pack or the file isn't a mod's.
    /// </summary>
    public async Task<ImmutableArray<GeneratedLip>> GeneratedLipsAsync(Guid collection, string race, string face, string? pack, CancellationToken token)
    {
        if (string.IsNullOrEmpty(pack) || !TmbFile.IsSafePackName(pack))
            return [];
        try
        {
            var (resource, _) = await resources.ReadAsync(collection, FacePackPath(race, face, pack), token);
            if (resource.ModRoot is not { Length: > 0 } root)
                return [];
            ImmutableArray<GeneratedLip> marked = FaceLibraryMod.TryRead(root, out var marker) ? marker.GeneratedLips ?? [] : [];
            return [.. marked.Concat(ModLipRecords.Read(root).Select(record => record.Lip)).DistinctBy(lip => lip.Name, StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // How long a lip record write waits for another program to let go of the library's marker: about 1.5 s in all.
    private static readonly TimeSpan[] LipRecordWaits = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(800)];

    /// <summary>
    /// Adds <paramref name="records"/> to the marker of the library in <paramref name="root"/>, after the save that put their clips there,
    /// waiting a moment while another program holds the marker (<see cref="FaceLibraryMod.AddLipsAsync"/>).
    /// Not journaled: a record only links a clip back to its sound on open, and one whose clip a later undo removed links nothing.
    /// </summary>
    private async Task WriteLipRecordsAsync(string? root, ImmutableArray<GeneratedLip> records)
    {
        if (root == null || records.IsDefaultOrEmpty)
            return;
        if (!await FaceLibraryMod.AddLipsAsync(root, records, LipRecordWaits).ConfigureAwait(false) && FaceLibraryMod.TryRead(root, out _))
            log.Warning($"Could not note the lip sync in the expression library {root}: its marker stayed in use.");
    }

    /// <summary>
    /// Notes <paramref name="lips"/> in the lip records of the mod in <paramref name="root"/> for each of <paramref name="timelines"/> (the files the save
    /// wrote) after the save that put their clips in its pack, in place of the records those timelines had (<see cref="ModLipRecords.ReplaceAsync"/>).
    /// With <paramref name="merge"/> (a New option, or options sharing the game path) it replaces none: another option may play the same game
    /// path, so <paramref name="held"/>'s records for them stay. The journal of an In place save that replaces some holds them
    /// (<see cref="AnimationEditJournal.LipRecords"/>).
    /// </summary>
    private async Task WriteModLipRecordsAsync(string? root, bool merge, IReadOnlyCollection<string> timelines,
        ImmutableArray<ModLipRecord> held, ImmutableArray<GeneratedLip> lips)
    {
        if (string.IsNullOrEmpty(root))
            return;
        IEnumerable<ModLipRecord> records = LipRecordsFor(timelines, lips);
        if (merge)
            records = held.Where(record => timelines.Any(timeline => PenumbraMods.ModPaths.SameGamePath(timeline, record.Timeline))).Concat(records);
        if (!await ModLipRecords.ReplaceAsync(root, timelines, [.. records], LipRecordWaits).ConfigureAwait(false))
            log.Warning($"Could not note the lip sync in {root}: its lip records stayed in use.");
    }

    private static ModLipRecord[] LipRecordsFor(IReadOnlyCollection<string> timelines, ImmutableArray<GeneratedLip> lips) =>
        [.. timelines.SelectMany(timeline => (lips.IsDefault ? [] : lips).Select(lip => new ModLipRecord(timeline, lip)))];

    /// <summary>
    /// Takes back what an undone save changed in its mod's lip records (<see cref="ModLipRecords.ToUndo"/>). The files are back by now, so a
    /// failure is only logged.
    /// </summary>
    private async Task UndoLipRecordsAsync(ModLipRecordsEdit? edit)
    {
        if (edit != null && !await ModLipRecords.UndoAsync(edit, LipRecordWaits).ConfigureAwait(false))
            log.Warning($"Could not put back the lip sync records in {edit.ModRoot}: they stayed in use.");
    }
}
