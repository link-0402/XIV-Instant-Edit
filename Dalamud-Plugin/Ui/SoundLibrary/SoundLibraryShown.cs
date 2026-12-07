using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui.SoundLibrary;

/// <summary>
/// Each sound of the Sound library window as its pending edit leaves it, for the shared <see cref="SoundFilePanel"/>, made the way the
/// Timeline's <see cref="SoundFiles"/> makes it: written again when the edit, the file or an import changes, in the frame for most
/// edits (a control held down changes the edit every frame) and on a task for a dB change, a cut or new audio under one, which takes
/// longer than a frame; meanwhile the sound as it was shows with <see cref="SoundFiles.SoundShown.Working"/>. Dalamud-free.
/// </summary>
internal sealed class SoundLibraryShown
{
    private readonly Dictionary<TimelineSoundKey, SoundFiles.SoundShown> shown = new();
    private readonly Dictionary<string, (byte[] Bytes, ScdModel Model)> models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TimelineSoundKey, (TimelineSoundEdit? Edit, byte[] Original, Task<(byte[] Bytes, ImmutableArray<string> Ids, ScdModel Model)> Task)> gainWrites = new();

    /// <summary>Bumps whenever a sound is made again or forgotten, for the list's cache: its facts come from <see cref="Last"/>.</summary>
    public int Version { get; private set; }

    /// <summary>Forgets every sound, for another library or the same one read again.</summary>
    public void Forget()
    {
        shown.Clear();
        models.Clear();
        gainWrites.Clear();
        Version++;
    }

    /// <summary>The last sound made for <paramref name="key"/>, without making it again; null when none was.</summary>
    public SoundFiles.SoundShown? Last(TimelineSoundKey key) => shown.GetValueOrDefault(key);

    /// <summary>The model of a file as read, kept while those bytes are the file's.</summary>
    public ScdModel OriginalModel(string path, byte[] original)
    {
        if (models.TryGetValue(path, out var kept) && ReferenceEquals(kept.Bytes, original))
            return kept.Model;
        var model = ScdModel.Read(original);
        models[path] = (original, model);
        return model;
    }

    /// <summary>
    /// <paramref name="key"/>'s sound of <paramref name="original"/> with <paramref name="edit"/> written in, <paramref name="import"/>
    /// giving the audio the edit's added alternatives play; null while a first dB change or cut is written.
    /// </summary>
    public SoundFiles.SoundShown? Shown(TimelineSoundKey key, byte[] original, TimelineSoundEdit? edit, Func<string, byte[]?> import)
    {
        if (shown.TryGetValue(key, out var last) && ReferenceEquals(last.Edit, edit) && ReferenceEquals(last.Original, original))
            return last;
        var before = last != null && ReferenceEquals(last.Original, original) ? last : null;
        ScdModel? model = null;
        TimelineSoundEdit? initial = null;
        SoundFiles.SoundShown made;
        try
        {
            model = OriginalModel(key.Path, original);
            if (key.Sound < 0 || key.Sound >= model.Sounds.Count)
                throw new InvalidDataException("The file has no sound at this entry.");
            initial = TimelineSoundEdits.Initial(model, key.Sound);
            if (SoundFiles.Reworks(edit, before))
            {
                if (GainWritten(key, edit, original, import) is not { } result)
                    return before == null ? null : SoundFiles.Waiting(before, edit, initial, false);
                made = new SoundFiles.SoundShown(edit, original, initial, result.Bytes, result.Ids, result.Model, null);
            }
            else
            {
                var (bytes, ids, written) = TimelineSoundEdits.ApplyModel(original, key.Sound, edit ?? initial, import);
                made = new SoundFiles.SoundShown(edit, original, initial, bytes, ids, written, null);
            }
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
        {
            made = SoundFiles.Unwritable(edit, original, initial, model, key, e.Message, import);
        }
        made = SoundFiles.Measured(made, key.Sound) with
        {
            OriginalVolume = model != null && key.Sound >= 0 && key.Sound < model.Sounds.Count ? model.Sounds[key.Sound].Volume : 0,
        };
        made = SoundFiles.WithFull(made, before, key.Sound, import);
        shown[key] = made;
        Version++;
        return made;
    }

    /// <summary><paramref name="edit"/> written into <paramref name="original"/> on a task: the result once done, null while it runs; a failed write throws.</summary>
    private (byte[] Bytes, ImmutableArray<string> Ids, ScdModel Model)? GainWritten(TimelineSoundKey key, TimelineSoundEdit? edit, byte[] original,
        Func<string, byte[]?> import)
    {
        if (!gainWrites.TryGetValue(key, out var pending) || !ReferenceEquals(pending.Edit, edit) || !ReferenceEquals(pending.Original, original))
        {
            var written = edit ?? TimelineSoundEdits.Initial(OriginalModel(key.Path, original), key.Sound);
            // The imports are read here; the task only uses these bytes.
            var imports = written.Alternatives.IsDefault ? [] : written.Alternatives.Where(a => a.Import != null).Select(a => a.Import!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, import, StringComparer.OrdinalIgnoreCase);
            pending = (edit, original, Task.Run(() => TimelineSoundEdits.ApplyModel(original, key.Sound, written, p => imports.GetValueOrDefault(p))));
            gainWrites[key] = pending;
        }
        if (!pending.Task.IsCompleted)
            return null;
        gainWrites.Remove(key);
        return pending.Task.IsCompletedSuccessfully ? pending.Task.Result
            : throw pending.Task.Exception?.InnerException ?? new InvalidOperationException("Could not change the volume.");
    }
}
