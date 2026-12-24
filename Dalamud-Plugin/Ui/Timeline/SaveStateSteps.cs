using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Actors;

namespace InstantEdit.Ui.Timeline;

/// <summary>The decisions of a save state's save and load that need no game: what blocks a save, who spawns, when to stop waiting.</summary>
internal static class SaveStateSteps
{
    public static readonly TimeSpan SpawnTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan RestoreTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan SpawnedCheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>What a load does at <paramref name="stage"/>, for its progress line; null while none runs or it waits for an answer.</summary>
    public static string? Progress(SaveStateLoad.Stage stage) => stage switch
    {
        SaveStateLoad.Stage.Checking => "Checking the save state",
        SaveStateLoad.Stage.Spawning => "Spawning Partners",
        SaveStateLoad.Stage.CheckingSpawned => "Checking the Partners' clips",
        SaveStateLoad.Stage.Restoring => "Opening the clips",
        _ => null,
    };

    /// <summary>
    /// What Cancel at <paramref name="stage"/> says; null when the load can't be cancelled there: its clips are being replaced already. The
    /// first check changes nothing, after it Partners came or went and stay so.
    /// </summary>
    public static string? Cancelled(SaveStateLoad.Stage stage) => stage switch
    {
        SaveStateLoad.Stage.Checking => "The load was cancelled.",
        SaveStateLoad.Stage.Spawning or SaveStateLoad.Stage.CheckingSpawned => "The load was cancelled. Partners stay as they are.",
        _ => null,
    };

    /// <summary>Why the load stops waiting for its first check, or null while it may still finish; nothing changed yet.</summary>
    public static string? CheckWait(bool inGPose, TimeSpan waited) =>
        !inGPose ? "Left GPose" : waited > SpawnedCheckTimeout ? "Timed out checking the save state" : null;

    /// <summary>
    /// Why the load stops waiting for the check of the spawned Partners' clips, or null while it may still finish. The Partners stay
    /// as the load left them.
    /// </summary>
    public static string? SpawnedCheckWait(bool inGPose, TimeSpan waited) =>
        !inGPose ? "Left GPose" : waited > SpawnedCheckTimeout ? "Timed out checking the Partners' clips" : null;

    /// <summary>
    /// Why the scene can't be saved now: a clip being read, saved or imported or a Partner still spawning would be left out,
    /// and Edit face holds the timeline's edits aside.
    /// </summary>
    public static string? SaveBlocker(bool clipBusy, IEnumerable<PartnerStage> stages, bool editingFace = false) =>
        editingFace ? "Leave Edit face first"
        : clipBusy || stages.Any(stage => stage != PartnerStage.Ready) ? "Wait for the scene to finish loading" : null;

    /// <summary>Why the load stops waiting for its clips, or null; <paramref name="done"/> once none is still read.</summary>
    public static string? RestoreWait(bool anyRestoring, bool inGPose, TimeSpan waited, out bool done)
    {
        done = false;
        if (!inGPose)
            return "Left GPose";
        if (!anyRestoring)
        {
            done = true;
            return null;
        }
        return waited > RestoreTimeout ? "The clips didn't load." : null;
    }

    /// <summary>The Partners to despawn (present, not saved) and to spawn (saved, not present).</summary>
    public static (ImmutableArray<Guid> Despawn, ImmutableArray<Guid> Spawn) Roster(TimelineSaveState state, IEnumerable<Guid> present)
    {
        var saved = state.Actors.Where(a => a.Preset != null).Select(a => a.Preset!.Value).ToHashSet();
        var here = present.ToHashSet();
        return ([.. here.Where(id => !saved.Contains(id))], [.. saved.Where(id => !here.Contains(id))]);
    }

    /// <summary>Why the load stops waiting for its Partners, or null; <paramref name="ready"/> once every saved Partner is.</summary>
    public static string? SpawnWait(TimelineSaveState state, Func<Guid, PartnerStage?> stage, bool inGPose, TimeSpan waited, out bool ready)
    {
        ready = false;
        if (!inGPose)
            return "Left GPose";
        var waiting = state.Actors.Where(a => a.Preset is { } id && stage(id) != PartnerStage.Ready).ToArray();
        if (waiting.Length == 0)
        {
            ready = true;
            return null;
        }
        return waited > SpawnTimeout ? $"{waiting[0].Name} did not spawn" : null;
    }

    /// <summary>
    /// When the load plays the emote <paramref name="actor"/> had over its base again: an actor without a clip right after its base
    /// (<c>Now</c>), one with a clip once every clip is back (<c>Restored</c>), since opening a clip may stop what its actor plays. 0 for none.
    /// </summary>
    public static (ushort Now, ushort Restored) Overlay(SaveStateActor actor) => actor.Clip == null ? (actor.Overlay, (ushort)0) : ((ushort)0, actor.Overlay);

    /// <summary>
    /// What kept edits bring back, as a save state: the kept <paramref name="scene"/> (null: none was kept, so you alone) with each actor's kept clip,
    /// a Partner with kept edits the scene doesn't list at your spot, and no Partner whose preset is gone (<paramref name="presetName"/> null).
    /// Dated by the newest clip. Null when no clip was kept.
    /// </summary>
    public static TimelineSaveState? Kept(TimelineSaveState? scene, TimelineAutosave? self, IReadOnlyDictionary<Guid, TimelineAutosave> partners,
        Func<Guid, string?> presetName)
    {
        ImmutableArray<SaveStateActor> listed = scene?.Actors ?? [];
        var you = listed.FirstOrDefault(a => a.Preset == null) ?? new SaveStateActor(null, "You", Vector3.Zero, 0, 0, null);
        var actors = new List<SaveStateActor> { you with { Clip = self } };
        foreach (var actor in listed)
            if (actor.Preset is { } id && presetName(id) != null)
                actors.Add(actor with { Clip = partners.GetValueOrDefault(id) });
        foreach (var (id, clip) in partners)
            if (!listed.Any(a => a.Preset == id) && presetName(id) is { } name)
                actors.Add(new SaveStateActor(id, name, Vector3.Zero, 0, 0, clip));
        if (!actors.Any(a => a.Clip != null))
            return null;
        return new TimelineSaveState(TimelineSaveState.CurrentFormat, actors.Where(a => a.Clip != null).Max(a => a.Clip!.SavedUtc),
            scene?.PlayheadSeconds ?? 0, [.. actors]);
    }

    /// <summary>
    /// The scene to keep beside the kept edits: <paramref name="now"/>, plus each Partner the <paramref name="last"/> one kept that is gone since
    /// (GPose ended, or the plugin unloads and despawned it first) while its workspace still has unsaved edits, as it was kept.
    /// </summary>
    public static TimelineSaveState KeepScene(TimelineSaveState now, TimelineSaveState? last, Func<Guid, bool> unsaved) =>
        last == null ? now : now with
        {
            Actors = [.. now.Actors, .. last.Actors.Where(a => a.Preset is { } id && unsaved(id) && !now.Actors.Any(n => n.Preset == id))],
        };

    /// <summary><paramref name="state"/> without the clips of the actors <paramref name="left"/> names (null for you): they come back without them.</summary>
    public static TimelineSaveState WithoutClips(TimelineSaveState state, IEnumerable<Guid?> left)
    {
        var without = left.ToHashSet();
        return state with { Actors = [.. state.Actors.Select(a => without.Contains(a.Preset) ? a with { Clip = null } : a)] };
    }
}
