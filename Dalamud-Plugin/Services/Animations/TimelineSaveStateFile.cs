using System.Text.Json;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations;

/// <summary>Reads and writes Timeline save states, the files you pick in the Timeline dock.</summary>
internal static class TimelineSaveStateFile
{
    public const string Extension = ".iestate";
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    public static void Write(string path, TimelineSaveState state)
    {
        var flows = state.Actors.Any(actor => actor.Clip?.Document is { } doc && Motion.MotionFlow.Used(doc.Motion.Concat(doc.PropMotion.Values.SelectMany(prop => prop.Layers))));
        var natural = state.Actors.Any(actor => actor.Clip?.Document?.Cuts?.BlendsNaturally == true);
        AnimationJournalStore.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(
            state with { Format = natural ? TimelineSaveState.NaturalFormat : flows ? TimelineSaveState.FlowFormat : TimelineSaveState.CurrentFormat }, Json));
    }

    /// <summary>The save state in <paramref name="path"/>; throws <see cref="InvalidDataException"/> for any other file.</summary>
    public static TimelineSaveState Read(string path)
    {
        TextureFiles.EnsureLocalPath(path);
        // Clips may carry a motion from Blender and imported sounds, as the autosave does.
        if (new FileInfo(path).Length > 512L * 1024 * 1024) throw new InvalidDataException("Not a save state");
        TimelineSaveState? state;
        try { state = JsonSerializer.Deserialize<TimelineSaveState>(File.ReadAllText(path), Json); }
        catch (JsonException) { throw new InvalidDataException("Not a save state"); }
        if (state == null || state.Format <= 0 || state.Actors.IsDefault || state.Actors.Any(a => a == null || a.Name == null ||
                a.Clip is { } clip && (clip.Capture == null || clip.Document == null || clip.Imports.IsDefault || clip.SoundEdits.IsDefault)))
            throw new InvalidDataException("Not a save state");
        if (state.Format > TimelineSaveState.NaturalFormat)
            throw new InvalidDataException("Made by a newer version");
        return state;
    }
}
