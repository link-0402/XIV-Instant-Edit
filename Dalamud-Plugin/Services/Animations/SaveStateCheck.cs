using InstantEdit.Models;
using InstantEdit.Services.Actors;

namespace InstantEdit.Services.Animations;

/// <summary>
/// What a save state load checks before it changes anything: every Partner preset still exists, and every open clip still
/// resolves, through its actor's collection, to the file it was saved with.
/// </summary>
internal static class SaveStateCheck
{
    /// <summary>The collection <paramref name="actor"/>'s clip resolves through: yours, its preset's, or the one it was saved with.</summary>
    public static Guid CollectionFor(SaveStateActor actor, PartnerPreset? preset, Guid ownCollection) =>
        actor.Preset == null ? ownCollection : preset?.Collection?.Id ?? actor.Clip!.Capture.CollectionId;

    /// <summary>
    /// The clip's own file: an expression's TMB, else the source among its capture's sources with its hash, else the one at
    /// its game path.
    /// </summary>
    public static AnimationResource? ClipSource(TimelineAutosave clip)
    {
        if (Expression(clip) is { } timeline)
            return timeline;
        var gamePath = GamePath(clip);
        return clip.Capture.Sources.FirstOrDefault(s => s.Hash == clip.FileHash) ??
               clip.Capture.Sources.FirstOrDefault(s => string.Equals(s.GamePath, gamePath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether <paramref name="clip"/>'s motion replaced the file's own (Blender, a still pose, an import): its edits need no
    /// particular file under them. Never an expression's.
    /// </summary>
    public static bool MotionReplaced(TimelineAutosave clip) =>
        clip.Document.Replacement != null && Expression(clip) == null && clip.FaceHash == null;

    /// <summary>
    /// Null when <paramref name="state"/> can load; otherwise the first problem, as shown. Missing presets come before clips.
    /// <paramref name="read"/> resolves a game path through a collection and reads the file there; <paramref name="clips"/>
    /// picks the actors whose clips are checked (all when null): Penumbra resolves only through a collection some actor uses.
    /// </summary>
    public static async Task<string?> FirstProblemAsync(TimelineSaveState state, Func<Guid, PartnerPreset?> preset, Guid ownCollection,
        Func<Guid, string, Task<AnimationResource>> read, Func<SaveStateActor, bool>? clips = null)
    {
        foreach (var actor in state.Actors)
            if (actor.Preset is { } id && preset(id) == null)
                return $"Partner preset {actor.Name} is missing";
        return (await ClipProblemsAsync(state, preset, ownCollection, read, clips, firstOnly: true)).FirstOrDefault().Problem;
    }

    /// <summary>
    /// Each actor whose clip no longer resolves to the file it was saved with, and why, in the state's order: what kept edits
    /// restored like a save state leave out. <paramref name="firstOnly"/> stops at the first.
    /// </summary>
    public static async Task<IReadOnlyList<(SaveStateActor Actor, string Problem)>> ClipProblemsAsync(TimelineSaveState state,
        Func<Guid, PartnerPreset?> preset, Guid ownCollection, Func<Guid, string, Task<AnimationResource>> read, Func<SaveStateActor, bool>? clips = null,
        bool firstOnly = false)
    {
        var problems = new List<(SaveStateActor, string)>();
        foreach (var actor in state.Actors)
        {
            if (actor.Clip is not { } clip || clips?.Invoke(actor) == false || MotionReplaced(clip))
                continue;
            if (await ClipProblem(actor, clip, preset, ownCollection, read) is not { } problem)
                continue;
            problems.Add((actor, problem));
            if (firstOnly)
                break;
        }
        return problems;
    }

    private static async Task<string?> ClipProblem(SaveStateActor actor, TimelineAutosave clip, Func<Guid, PartnerPreset?> preset, Guid ownCollection,
        Func<Guid, string, Task<AnimationResource>> read)
    {
        if (ClipSource(clip) is not { } saved)
            return "Not a save state";
        var who = actor.Preset == null ? "You" : actor.Name;
        var collection = CollectionFor(actor, actor.Preset is { } id ? preset(id) : null, ownCollection);
        if (await Changed(saved, clip.FileHash, collection, who, read) is { } problem)
            return problem;
        // An expression's face plays from the capture's clip, the face PAP.
        if (Expression(clip) != null && clip.FaceHash is { } faceHash &&
            (clip.Capture.Sources.FirstOrDefault(s => s.Hash == faceHash) ?? FaceSource(clip)) is { } face &&
            await Changed(face, faceHash, collection, who, read) is { } faceProblem)
            return faceProblem;
        return null;
    }

    /// <summary>Why <paramref name="saved"/> no longer resolves to a file with <paramref name="hash"/>, or null.</summary>
    private static async Task<string?> Changed(AnimationResource saved, string hash, Guid collection, string who,
        Func<Guid, string, Task<AnimationResource>> read)
    {
        var mod = saved.ModName ?? saved.ModDirectory;
        AnimationResource current;
        try { current = await read(collection, saved.GamePath); }
        catch (IOException) { return mod != null ? $"Missing mod: {mod} ({who})" : $"{saved.GamePath} changed since this save"; }
        catch (Exception) { return "Could not check the save state"; }
        if (mod != null && !string.Equals(current.ModDirectory, saved.ModDirectory, StringComparison.OrdinalIgnoreCase))
            return $"Missing mod: {mod} ({who})";
        return current.Hash != hash ? (mod != null ? $"{mod} changed since this save" : $"{saved.GamePath} changed since this save") : null;
    }

    /// <summary>The TMB of an expression clip; null for a body clip or a startup.</summary>
    private static AnimationResource? Expression(TimelineAutosave clip) => clip.Startup ? null : clip.Capture.ExpressionTimeline;

    private static AnimationResource? FaceSource(TimelineAutosave clip) =>
        clip.Capture.Sources.FirstOrDefault(s => string.Equals(s.GamePath, clip.Capture.Clip.GamePath, StringComparison.OrdinalIgnoreCase));

    private static string GamePath(TimelineAutosave clip) =>
        clip.Startup && clip.Capture.Startup is { } startup ? startup.GamePath : clip.Capture.Clip.GamePath;
}
