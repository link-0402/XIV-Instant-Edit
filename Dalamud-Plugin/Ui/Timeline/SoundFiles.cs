using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The sound files the timeline's sound events play, read on a task the first time one is needed, and
/// each sound as the document's changes leave it. Saves and previews write those changes, pins and
/// the sounds cut with the motion into files from here (<see cref="TimelineSoundEdits"/>).
/// </summary>
internal sealed class SoundFiles(TimelineSession session)
{
    // Sounds read for the inspector, by game path, as the collection in soundsCollection resolves them.
    private readonly Dictionary<string, SoundRead> soundReads = new(StringComparer.OrdinalIgnoreCase);
    private Guid? soundsCollection;
    // Each sound as its edit leaves it, made again when the edit or the file changes.
    private readonly Dictionary<TimelineSoundKey, SoundShown> soundsShown = new();
    private readonly Dictionary<string, (byte[] Bytes, ScdModel Model)> originalModels = new(StringComparer.OrdinalIgnoreCase);
    // A sound whose dB or cut changed, written on a task (reworking audio takes too long for a frame), for that edit and file.
    private readonly Dictionary<TimelineSoundKey, (TimelineSoundEdit? Edit, byte[] Original, Task<(byte[] Bytes, ImmutableArray<string> Ids, ScdModel Model)> Task)> gainWrites = new();

    public sealed class SoundRead
    {
        public Task<(AnimationResource Resource, byte[] Bytes)>? Task;
        public byte[]? Bytes;
        public AnimationResource? Resource;
        public bool Imported;
        public string? Error;
    }

    /// <summary>
    /// One sound of a file as its edit leaves it: the original file and the edit that change nothing
    /// (<see cref="Initial"/>), the written file, its alternatives' ids in order and its model. When
    /// the edit can't be written (<see cref="Error"/>), the file as it is. Model is null when even the
    /// original can't be read.
    /// </summary>
    public sealed record SoundShown(TimelineSoundEdit? Edit, byte[] Original, TimelineSoundEdit? Initial, byte[] Bytes,
        ImmutableArray<string> Ids, ScdModel? Model, string? Error)
    {
        /// <summary>Each alternative's length in seconds, in order; empty when the file can't be read.</summary>
        public ImmutableArray<double> Seconds { get; init; } = [];
        /// <summary>Some alternative's track ends before its audio.</summary>
        public bool EndsEarly { get; init; }
        /// <summary>The sound keeps playing (<see cref="TimelineWindowViews.FileLoops"/>).</summary>
        public bool Loops { get; init; }
        /// <summary>A dB change or a cut is being written on a task; until it ends this is the sound as it was before.</summary>
        public bool Working { get; init; }
        /// <summary>A cut is being dragged: nothing is written until it ends, and this is the sound as it was before with the new lengths.</summary>
        public bool Pending { get; init; }
        /// <summary>What <see cref="Working"/> or <see cref="Pending"/> waits for is a new cut, not a new volume.</summary>
        public bool Cutting { get; init; }
        /// <summary>Each alternative's length before the cut (<see cref="SoundTrim"/>), in order; <see cref="Seconds"/> without one.</summary>
        public ImmutableArray<double> FullSeconds { get; init; } = [];
        /// <summary>The sound's own volume field in the original file.</summary>
        public float OriginalVolume { get; init; }
    }

    /// <summary> Forgets the sounds read for another clip. </summary>
    public void Forget()
    {
        soundReads.Clear();
        soundsShown.Clear();
        originalModels.Clear();
        gainWrites.Clear();
        soundsCollection = null;
    }

    /// <summary> Whether a read of the sound at <paramref name="path"/> started. </summary>
    public bool Started(string path) => soundReads.ContainsKey(path);

    /// <summary> Where the collection gets the sound at <paramref name="path"/>, once read from it; null for an import or before. </summary>
    public AnimationResource? Resource(string path) => soundReads.TryGetValue(path, out var read) ? read.Resource : null;

    /// <summary> <paramref name="shown"/> with what the canvas draws from it: lengths, an alternative that ends early, whether it loops. </summary>
    internal static SoundShown Measured(SoundShown shown, int sound)
    {
        if (shown.Model is not { } model || sound < 0 || sound >= model.Sounds.Count)
            return shown;
        var entries = model.Sounds[sound].Entries;
        return shown with
        {
            Seconds = [.. entries.Select(e => e.Audio >= 0 && e.Audio < model.Audio.Count ? model.Audio[e.Audio].Seconds : 0)],
            EndsEarly = entries.Any(e => ScdEdits.Wait(model, e.Track) is > 0 and var wait && wait < ScdEdits.AudioMilliseconds(model, e.Audio)),
            Loops = TimelineWindowViews.FileLoops(model, sound),
        };
    }

    /// <summary> The sound at <paramref name="gamePath"/> for the inspector: an import's own bytes, else read from the collection on a task. </summary>
    public SoundRead SoundFor(string gamePath, AnimationTimelineSource current)
    {
        if (soundsCollection != current.Capture.CollectionId)
        {
            soundReads.Clear();
            soundsShown.Clear();
            originalModels.Clear();
            gainWrites.Clear();
            soundsCollection = current.Capture.CollectionId;
        }
        if (!soundReads.TryGetValue(gamePath, out var read))
        {
            read = new SoundRead();
            soundReads[gamePath] = read;
            if (session.ImportBytes(gamePath) is { } bytes)
                (read.Bytes, read.Imported) = (bytes, true);
            else if (session.Animations is { } service)
            {
                var collection = current.Capture.CollectionId;
                read.Task = Task.Run(() => service.ReadSoundAsync(collection, gamePath, CancellationToken.None));
            }
            else
                read.Error = "Animation editing is unavailable.";
        }
        if (read.Task is { IsCompleted: true } task)
        {
            read.Task = null;
            if (task.IsCompletedSuccessfully)
                (read.Resource, read.Bytes) = task.Result;
            else
                read.Error = TimelineSession.ErrorText(task.Exception);
        }
        return read;
    }

    /// <summary> The bytes of a sound the inspector read, or an import's; null when it wasn't read. </summary>
    public byte[]? SoundBytes(string gamePath) =>
        soundReads.TryGetValue(gamePath, out var read) && read.Bytes != null ? read.Bytes : session.ImportBytes(gamePath);

    /// <summary> <paramref name="key"/>'s sound as the document's edit leaves it; null while its file is read. </summary>
    public SoundShown? ShownSound(TimelineDocument doc, TimelineSoundKey key, AnimationTimelineSource loaded)
    {
        if (SoundFor(key.Path, loaded).Bytes is not { } original)
            return null;
        var edit = doc.SoundEdits.GetValueOrDefault(key);
        if (soundsShown.TryGetValue(key, out var shown) && ReferenceEquals(shown.Edit, edit) && ReferenceEquals(shown.Original, original))
            return shown;
        var before = shown != null && ReferenceEquals(shown.Original, original) ? shown : null;
        ScdModel? model = null;
        TimelineSoundEdit? initial = null;
        try
        {
            model = OriginalModel(key.Path, original);
            if (key.Sound < 0 || key.Sound >= model.Sounds.Count)
                throw new InvalidDataException("The file has no sound at this entry.");
            initial = TimelineSoundEdits.Initial(model, key.Sound);
            if (Reworks(edit, before))
            {
                // Reworking audio for a new dB or cut, or new audio under one, takes longer than a frame: the sound as it was shows until
                // the task ends, with the new edit so nothing changed meanwhile drops it (the inspector's controls wait too). While a
                // cut is dragged nothing is written: each frame's would decode the whole file.
                var held = session.Editor?.Gesture is TimelineGesture.SoundCutStart or TimelineGesture.SoundCutEnd;
                if (held || GainWritten(key, edit, original) is not { } result)
                    return before == null ? null : Waiting(before, edit, initial, held);
                shown = new SoundShown(edit, original, initial, result.Bytes, result.Ids, result.Model, null);
            }
            else
            {
                // A control held down changes the edit every frame: read the file once, and keep the model the edit wrote.
                var (bytes, ids, written) = TimelineSoundEdits.ApplyModel(original, key.Sound, edit ?? initial, session.ImportBytes);
                shown = new SoundShown(edit, original, initial, bytes, ids, written, null);
            }
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
        {
            shown = Unwritable(edit, original, initial, model, key, e.Message, session.ImportBytes);
        }
        shown = Measured(shown, key.Sound) with { OriginalVolume = model != null && key.Sound >= 0 && key.Sound < model.Sounds.Count ? model.Sounds[key.Sound].Volume : 0 };
        shown = WithFull(shown, before, key.Sound, session.ImportBytes);
        soundsShown[key] = shown;
        return shown;
    }

    /// <summary>The dB <paramref name="edit"/> bakes into the audio (<see cref="TimelineSoundEdits.GainDb"/>); 0 for none.</summary>
    internal static float Gain(TimelineSoundEdit? edit) => TimelineSoundEdits.GainDb(edit) ?? 0;

    /// <summary>
    /// Whether writing <paramref name="edit"/> needs its audio reworked on a task: it has a dB or a cut, and its dB, its cut or the
    /// imported audio under them changed since <paramref name="before"/> was written.
    /// </summary>
    internal static bool Reworks(TimelineSoundEdit? edit, SoundShown? before) =>
        (Gain(edit) != 0 || SoundTrim.IsSet(edit)) &&
        (Gain(edit) != Gain(before?.Edit) || NewAudio(edit!, before?.Edit) || CutChanged(edit, before?.Edit));

    /// <summary>Whether <paramref name="edit"/> cuts or fades the sound otherwise than <paramref name="before"/>.</summary>
    internal static bool CutChanged(TimelineSoundEdit? edit, TimelineSoundEdit? before) =>
        edit?.PlayFrom != before?.PlayFrom || edit?.PlayTo != before?.PlayTo || edit?.FadeOut != before?.FadeOut;

    /// <summary>The edit without its cut and dB, which leave the alternatives as they are; null stays null.</summary>
    private static TimelineSoundEdit? Uncut(TimelineSoundEdit? edit) => TimelineSoundEdits.WithoutRework(edit);

    /// <summary>
    /// What shows while <paramref name="edit"/> is reworked (or, <paramref name="held"/>, while its cut is dragged): the sound as it was
    /// before, with the new edit; when only the cut changed, its lengths are already the cut ones, so the clip and its lips are right at once.
    /// </summary>
    internal static SoundShown Waiting(SoundShown before, TimelineSoundEdit? edit, TimelineSoundEdit? initial, bool held)
    {
        var cutOnly = Equals(Uncut(edit ?? initial), Uncut(before.Edit ?? initial)) && !before.FullSeconds.IsDefaultOrEmpty;
        var waiting = before with { Edit = edit, Working = !held, Pending = held, Cutting = CutChanged(edit, before.Edit) };
        return cutOnly ? waiting with { Seconds = SoundTrim.Seconds(before.FullSeconds, edit) } : waiting;
    }

    /// <summary>
    /// <paramref name="shown"/> with each alternative's length before its cut: its own lengths without a cut, the ones <paramref name="before"/>
    /// knew when only the cut or the dB changed, else measured from the edit written without its cut.
    /// </summary>
    internal static SoundShown WithFull(SoundShown shown, SoundShown? before, int sound, Func<string, byte[]?> import)
    {
        if (!SoundTrim.IsSet(shown.Edit) || shown.Error != null)
            return shown with { FullSeconds = shown.Seconds };
        if (before is { FullSeconds.IsDefaultOrEmpty: false } && Equals(Uncut(shown.Edit ?? shown.Initial), Uncut(before.Edit ?? before.Initial)))
            return shown with { FullSeconds = before.FullSeconds };
        try
        {
            return shown with { FullSeconds = TimelineSoundEdits.FullSeconds(shown.Original, sound, shown.Edit!, import) };
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
        {
            return shown with { FullSeconds = shown.Seconds };
        }
    }

    /// <summary>Whether <paramref name="edit"/> plays imported audio <paramref name="before"/> didn't, which its dB or cut has to rework.</summary>
    internal static bool NewAudio(TimelineSoundEdit edit, TimelineSoundEdit? before)
    {
        var had = before == null || before.Alternatives.IsDefault ? []
            : before.Alternatives.Where(a => a.Import != null).Select(a => (a.Import!.ToLowerInvariant(), a.Entry)).ToHashSet();
        return !edit.Alternatives.IsDefault && edit.Alternatives.Any(a => a.Import != null && !had.Contains((a.Import.ToLowerInvariant(), a.Entry)));
    }

    /// <summary>
    /// <paramref name="edit"/> written into <paramref name="original"/> on a task: the result once it is done, null while it
    /// runs. A task for another edit is left to finish and forgotten. A failed write throws its exception here.
    /// </summary>
    private (byte[] Bytes, ImmutableArray<string> Ids, ScdModel Model)? GainWritten(TimelineSoundKey key, TimelineSoundEdit? edit, byte[] original)
    {
        if (!gainWrites.TryGetValue(key, out var pending) || !ReferenceEquals(pending.Edit, edit) || !ReferenceEquals(pending.Original, original))
        {
            var written = edit ?? TimelineSoundEdits.Initial(OriginalModel(key.Path, original), key.Sound);
            // The imports are read here, on the framework thread; the task only uses these bytes.
            var imports = written.Alternatives.IsDefault ? [] : written.Alternatives.Where(a => a.Import != null).Select(a => a.Import!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, session.ImportBytes, StringComparer.OrdinalIgnoreCase);
            pending = (edit, original, Task.Run(() => TimelineSoundEdits.ApplyModel(original, key.Sound, written, p => imports.GetValueOrDefault(p))));
            gainWrites[key] = pending;
        }
        if (!pending.Task.IsCompleted)
            return null;
        gainWrites.Remove(key);
        return pending.Task.IsCompletedSuccessfully ? pending.Task.Result
            : throw pending.Task.Exception?.InnerException ?? new InvalidOperationException("Could not change the volume.");
    }

    /// <summary> The model of a sound file as read, kept while those bytes are the file's (it is never edited). </summary>
    public ScdModel OriginalModel(string path, byte[] original)
    {
        if (originalModels.TryGetValue(path, out var kept) && ReferenceEquals(kept.Bytes, original))
            return kept.Model;
        var model = ScdModel.Read(original);
        originalModels[path] = (original, model);
        return model;
    }

    /// <summary>
    /// What a cut of sound event <paramref name="ev"/> works from (<see cref="SoundCutEdits.SoundCut"/>): once its file is read and written,
    /// for an editable event whose sound can be cut and changed (a one-shot or random set); else null.
    /// </summary>
    public SoundCutEdits.SoundCut? SoundCutOf(TimelineEvent ev)
    {
        if (ev.Magic != "C063" || ev.Access != TimelineAccess.Editable || session.Editor?.Document is not { } doc || TimelineSoundKey.Of(ev) is not { } key ||
            ShownIfRead(doc, key) is not { Model: not null, Error: null, FullSeconds.IsDefaultOrEmpty: false } shown || EditOf(shown) is not { } edit)
            return null;
        var original = OriginalModel(key.Path, shown.Original);
        if (key.Sound < 0 || key.Sound >= original.Sounds.Count || original.Sounds[key.Sound].Type is not (ScdSound.Normal or ScdSound.GroupRandom) ||
            SoundTrim.Problem(original, key.Sound) != null)
            return null;
        return new SoundCutEdits.SoundCut(key, edit, shown.FullSeconds, ev.Pin is { } pin && shown.Ids.IndexOf(pin) is >= 0 and var at ? at : null);
    }

    /// <summary> <paramref name="key"/>'s sound as edited once its file is read; null before, without starting a read. </summary>
    public SoundShown? ShownIfRead(TimelineDocument doc, TimelineSoundKey key) =>
        session.Source is { } loaded && soundReads.TryGetValue(key.Path, out var read) && read.Bytes != null ? ShownSound(doc, key, loaded) : null;

    /// <summary>
    /// What to show for an edit that can't be written: when only its chances are wrong (more than 100%) or it holds more
    /// than the game's 16 sounds, the file with those chances left out, so every row stays to fix them; else the file as it is.
    /// Its dB is left out too: reworking the audio takes longer than a frame, and a failed rework would only fail again here.
    /// </summary>
    internal static SoundShown Unwritable(TimelineSoundEdit? edit, byte[] original, TimelineSoundEdit? initial, ScdModel? model, TimelineSoundKey key, string error,
        Func<string, byte[]?> import)
    {
        if (model == null || initial == null)
            return new SoundShown(edit, original, initial, original, [], null, error);
        // An edit past the game's 16 sounds (kept from before the cap) shows all of them, so the ones past 16 can be removed.
        if (edit != null)
            try
            {
                // Without its cut too, which would rework the audio as well.
                var plain = TimelineSoundEdits.WithoutRework(edit)!;
                var (bytes, ids, written) = TimelineSoundEdits.ApplyModel(original, key.Sound,
                    plain.Custom ? plain : plain with { Alternatives = [.. plain.Alternatives.Select(a => a with { Share = 0 })] },
                    import, byte.MaxValue);
                return new SoundShown(edit, original, initial, bytes, ids, written, error);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
            {
            }
        return new SoundShown(edit, original, initial, original, [.. initial.Alternatives.Select(a => a.Id)], model, error);
    }

    /// <summary> The edit to change for <paramref name="shown"/>: the document's, else the one that changes nothing. </summary>
    public static TimelineSoundEdit? EditOf(SoundShown shown) => shown.Edit ?? shown.Initial;

    /// <summary>
    /// Why the sound changes can't be saved or previewed yet: a file with changes or a pin still being
    /// read, one that couldn't be, or changes that can't be written.
    /// </summary>
    public string? SoundMissing(TimelineDocument document)
    {
        if (session.Source is not { } loaded || document.Events.IsDefault)
            return null;
        foreach (var ev in document.Events)
        {
            if (TimelineSoundKey.Of(ev) is not { } key || !document.SoundEdits.ContainsKey(key) && ev.Pin == null)
                continue;
            var file = Path.GetFileName(key.Path);
            var read = SoundFor(key.Path, loaded);
            if (read.Bytes == null)
                return read.Error != null ? $"Could not read {file}, so its changes can't be applied." : "Reading the sound files.";
            if (ShownSound(document, key, loaded) is not { } shown)
                return "Changing the volume.";
            if (shown.Working || shown.Pending)
                return shown.Cutting ? "Cutting the sound." : "Changing the volume.";
            if (shown.Error is { } error)
                return $"{file}: {error}";
            if (TimelineWindowViews.PinGone(ev.Pin, shown.Ids, file) is { } gone)
                return gone;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="document"/> with its sound changes and pins written into files (see
    /// <see cref="TimelineSoundEdits.Bake"/>): the copies to package and the mod files written over in place.
    /// </summary>
    public TimelineSoundBake WithSounds(TimelineDocument document, Func<TimelineSoundKey, TimelineSoundRoute> route, Func<string, byte[]?>? sound = null) =>
        TimelineSoundEdits.Bake(document, sound ?? SoundBytes, session.ImportBytes, route);

    /// <summary>
    /// How long sound <paramref name="ev"/> plays: its longest alternative. Null while its file is unread,
    /// or when it can't be read; with <paramref name="read"/> a read starts.
    /// </summary>
    private double? AudioSeconds(TimelineDocument doc, TimelineEvent ev, bool read)
    {
        if (ev.Magic != "C063" || TimelineSoundKey.Of(ev) is not { } key)
            return null;
        var shown = read ? session.Source is { } loaded ? ShownSound(doc, key, loaded) : null : ShownIfRead(doc, key);
        return shown is { Seconds.IsEmpty: false } ? shown.Seconds.Max() : null;
    }

    /// <summary>Whether sound <paramref name="ev"/> plays across a cut, once its file is read.</summary>
    public bool CrossesCut(TimelineDocument doc, TimelineEvent ev, bool read) =>
        doc.Cut && AudioSeconds(doc, ev, read) is { } seconds && TimelineSoundCuts.Crosses(doc, ev, seconds);

    /// <summary>Whether sound <paramref name="ev"/> plays across a repeat, once its file is read.</summary>
    public bool CrossesRepeat(TimelineDocument doc, TimelineEvent ev, bool read) =>
        doc.Cut && AudioSeconds(doc, ev, read) is { } seconds && TimelineSoundCuts.CrossesRepeat(doc, ev, seconds);

    /// <summary>
    /// Why saving or previewing waits for the sounds across a cut: one still being read, or ones without
    /// a choice. A sound chosen to be cut waits for its read too: unread, the save would leave it whole.
    /// A sound whose file can't be read plays whole.
    /// </summary>
    public string? SoundCutMissing(TimelineDocument document)
    {
        if (!document.Cut || session.Source is not { } loaded || document.Events.IsDefault)
            return null;
        // Only a sound that starts before the last cut can play across one.
        var cuts = CutEdits.CutsOf(document);
        var last = TimelineSoundCuts.EndTrimmed(cuts) ? document.Length
            : cuts.Joins.Length > 0 ? cuts.PartEnd(cuts.Joins.Length - 1, document.Length) : -1;
        var undecided = 0;
        var repeats = false;
        foreach (var ev in document.Events)
        {
            var chosen = document.SoundCuts.TryGetValue(ev.Key, out var cut);
            if (ev.Magic != "C063" || ev.Start >= last || chosen && !cut || TimelineSoundKey.Of(ev) is not { } key)
                continue;
            var read = SoundFor(key.Path, loaded);
            if (read.Bytes == null)
            {
                if (read.Error == null)
                    return "Reading the sound files.";
                continue;
            }
            if (!chosen && CrossesCut(document, ev, true))
            {
                undecided++;
                repeats |= CrossesRepeat(document, ev, true);
            }
        }
        return undecided == 0 ? null : repeats ? TimelineWindowViews.SoundRepeatsFooter(undecided) : TimelineWindowViews.SoundCutsFooter(undecided);
    }

    /// <summary>
    /// <paramref name="sounds"/> with the sounds chosen to be cut with the motion cut into copies (see
    /// <see cref="TimelineSoundEdits.BakeCuts"/>), their lengths as <paramref name="before"/> plays them.
    /// </summary>
    public TimelineSoundBake WithSoundCuts(TimelineSoundBake sounds, TimelineDocument before, Func<string, byte[]?> sound)
    {
        if (!sounds.Document.SoundCuts.ContainsValue(true))
            return sounds;
        return TimelineSoundEdits.BakeCuts(sounds, sound, session.ScdTemplate(),
            ev => TimelineEdits.Find(before, ev.Key) is { } original ? AudioSeconds(before, original, true) ?? 0 : 0);
    }
}
