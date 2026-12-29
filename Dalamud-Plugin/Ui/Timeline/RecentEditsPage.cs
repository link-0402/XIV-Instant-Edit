using InstantEdit.Models;
using InstantEdit.Services.Animations;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The rules for undoing an animation edit with clips open: what blocks it, which workspaces read their clip again, and a batch's
/// undo for the save row. The History tab lists the edits.
/// </summary>
/// <param name="workspaces">Every workspace, this one too: an undo reads again each open clip it wrote.</param>
/// <param name="actorName">A workspace's actor by its preset, as <see cref="ITimelineHost.ActorName"/> names it.</param>
internal sealed class RecentEditsPage(TimelineSession session, Func<IEnumerable<TimelineWorkspace>> workspaces, Func<Guid?, string?> actorName)
{
    // A save that was refused, or failed and was rolled back, left no files to put back.
    internal static bool NeedsAttention(AnimationEditJournal journal) => journal.State is not ("Completed" or "Undone" or "FilesUndone");

    /// <summary>How many recorded edits did not finish and need an undo; none while an edit is still running.</summary>
    public static int RecoveryAttention(AnimationEditService service)
    {
        if (service.Busy)
            return 0;
        var attention = 0;
        foreach (var journal in service.Recovery)
            if (NeedsAttention(journal))
                attention++;
        return attention;
    }

    /// <summary>
    /// The mod the edit saved into: the new mod's name or the name of the mod a new option went into, else the name of the mod the
    /// edited file came from, else the mod folder the edit wrote.
    /// </summary>
    internal static string ModLabel(AnimationEditJournal journal)
    {
        var request = journal.Request;
        if (request.Destination is AnimationDestination.NewMod or AnimationDestination.NewOption && request.ModName.Length > 0)
            return request.ModName;
        if (request.Destination == AnimationDestination.Library && journal.Library is { Name.Length: > 0 } library)
            return library.Name;
        var clip = request.Timeline?.Startup == true && request.Capture.Startup is { } startup ? startup : request.Capture.Clip;
        if (request.Capture.Sources.FirstOrDefault(s => s.GamePath == clip.GamePath)?.ModName is { Length: > 0 } name)
            return name;
        return journal.ModDirectory.Length > 0 ? Path.GetFileName(journal.ModDirectory.TrimEnd('/', '\\')) : "Unknown mod";
    }

    /// <summary>Where the edit went, with the option a New mod or New option save put it in.</summary>
    internal static string DestinationLabel(AnimationBakeRequest request) => request.Destination switch
    {
        AnimationDestination.NewMod => "new mod",
        AnimationDestination.NewOption => request.Option is { Existing: true } ? "option" : "new option",
        AnimationDestination.Library => "library",
        _ => "in place",
    } + (request.Option is { } option ? ": " + option.Option : "");

    /// <summary>
    /// Whether <paramref name="journal"/>'s edit wrote the file the open timeline lives in: an edited file, or an All races copy; a mod's file
    /// edited as that file (<see cref="AnimationFileChange.EveryMapping"/>) at any game path.
    /// </summary>
    internal static bool EditsFile(AnimationEditJournal journal, AnimationTimelineSource open) =>
        journal.Request.Capture.CollectionId == open.Capture.CollectionId &&
        journal.Files.Any(f => (f.AddedFor == null && !f.Twin || f.RaceCopy) && (string.Equals(f.GamePath, open.Resource.GamePath, StringComparison.Ordinal) ||
            f.EveryMapping && string.Equals(f.Target, open.Resource.ResolvedPath, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The wind-up Undo last save takes back for the open timeline, made for its loop or written over its startup: the newest save of the clip
    /// that stands in <paramref name="journals"/>, when that is a wind-up and newer than the window's own last save
    /// (<paramref name="lastSaveUtc"/>, null without one). Null otherwise.
    /// </summary>
    internal static AnimationEditJournal? WindUpToUndo(IEnumerable<AnimationEditJournal> journals, AnimationTimelineSource open, DateTime? lastSaveUtc) =>
        journals.Where(journal => journal is { State: "Completed", LayersOnly: false } &&
                (EditsFile(journal, open) || journal.WindUp && journal.Request.Capture.CollectionId == open.Capture.CollectionId &&
                    string.Equals(journal.Request.Capture.Clip.GamePath, open.Resource.GamePath, StringComparison.Ordinal)))
            .MaxBy(journal => journal.CreatedUtc) is { WindUp: true } windUp && (lastSaveUtc is not { } last || windUp.CreatedUtc > last) ? windUp : null;

    /// <summary>
    /// Why <paramref name="journal"/> can't be undone now, or null: <paramref name="open"/> are the workspaces showing a clip it wrote (each
    /// session with its actor's preset), whose unsaved changes the undo's read would lose, and whose save running it would race.
    /// <paramref name="own"/> is this page's session.
    /// </summary>
    internal static string? UndoBlock(AnimationEditJournal journal, IReadOnlyList<(TimelineSession Session, Guid? Preset)> open, TimelineSession own,
        Func<Guid?, string?> actorName) =>
        journal.State == "Undone" ? "Already undone"
        : open.FirstOrDefault(workspace => workspace.Session.Editor is { Dirty: true }) is { Session: not null } dirty
            ? ReferenceEquals(dirty.Session, own) ? "Save or undo your changes to this timeline first."
            : $"Save or undo {actorName(dirty.Preset) ?? "the other actor"}'s changes to this animation first."
        : open.Any(workspace => workspace.Session.Busy) ? "Wait for the save to finish."
        : null;

    /// <summary>
    /// The save of a batch's <paramref name="saves"/> (newest first) that a workspace showing <paramref name="open"/> reads again after the undo: of
    /// those that wrote its clip (<see cref="EditsFile"/>), its own actor's (the capture's <see cref="AnimationCapture.ActorIndex"/>), else the newest.
    /// Two actors in one collection on one clip each read their own save back. Null when none wrote it.
    /// </summary>
    internal static AnimationEditJournal? BatchJournalFor(IReadOnlyList<AnimationEditJournal> saves, AnimationTimelineSource open)
    {
        var wrote = saves.Where(save => EditsFile(save, open)).ToList();
        return wrote.FirstOrDefault(save => save.Request.Capture.ActorIndex == open.Capture.ActorIndex) ?? wrote.FirstOrDefault();
    }

    /// <summary>
    /// What a workspace showing <paramref name="open"/> takes from the undo of a batch's <paramref name="saves"/>: the save it reads again, and
    /// whether that save's layers come back with it. Only its footer's own save (<paramref name="ownSave"/>, the one Undo last save knows) carries
    /// layers; a save found by <see cref="BatchJournalFor"/> is only read again, as its layers may be another actor's. Null when none wrote the clip.
    /// </summary>
    internal static (AnimationEditJournal Journal, bool Carry)? BatchUndoFor(IReadOnlyList<AnimationEditJournal> saves, AnimationTimelineSource open, Guid? ownSave)
    {
        if (ownSave is { } id && saves.FirstOrDefault(save => save.Id == id && EditsFile(save, open)) is { } own)
            return (own, true);
        return BatchJournalFor(saves, open) is { } read ? (read, false) : null;
    }

    /// <summary>The workspaces showing a clip a save of <paramref name="saves"/> wrote, each with the save it reads again (<see cref="BatchUndoFor"/>).</summary>
    private List<(TimelineWorkspace Workspace, AnimationEditJournal Journal, bool Carry)> OpenFor(IReadOnlyList<AnimationEditJournal> saves) =>
        OpenFor(workspaces(), saves);

    /// <summary><see cref="OpenFor(IReadOnlyList{AnimationEditJournal})"/> over any <paramref name="all"/> workspaces: the History tab's undo asks it for the Timeline's.</summary>
    internal static List<(TimelineWorkspace Workspace, AnimationEditJournal Journal, bool Carry)> OpenFor(IEnumerable<TimelineWorkspace> all, IReadOnlyList<AnimationEditJournal> saves) =>
    [
        .. all.Select(workspace => (workspace, undo: workspace.Session.Source is { } shown ? BatchUndoFor(saves, shown, workspace.Footer.LastSaveId) : null))
            .Where(pair => pair.undo != null).Select(pair => (pair.workspace, pair.undo!.Value.Journal, pair.undo!.Value.Carry)),
    ];

    /// <summary>
    /// Why the saves of Save every actor's <paramref name="batch"/> can't be undone now, or null: as <see cref="UndoBlock"/> says for any
    /// workspace showing a clip one of them wrote.
    /// </summary>
    internal string? BatchUndoBlock(Guid batch)
    {
        if (session.Animations is not { } service)
            return null;
        var saves = AnimationEditService.BatchJournals(service.Recovery, batch);
        return saves.Count == 0 ? "Already undone"
            : UndoBlock(saves[0], [.. OpenFor(saves).Select(open => (open.Workspace.Session, open.Workspace.Key.Preset))], session, actorName);
    }

    /// <summary>
    /// Undoes every save of <paramref name="batch"/> (<see cref="AnimationEditService.UndoBatch"/>); each workspace showing a clip one of them
    /// wrote reads it again once the undo ends, with its layers when the save was its own (<see cref="BatchUndoFor"/>), but this page's own
    /// with <paramref name="skipOwn"/>, which its save row sees to.
    /// </summary>
    internal void UndoBatch(Guid batch, bool skipOwn)
    {
        if (session.Animations is not { } service)
            return;
        foreach (var (workspace, journal, carry) in OpenFor(AnimationEditService.BatchJournals(service.Recovery, batch)))
            if (!skipOwn || !ReferenceEquals(workspace.Session, session))
                workspace.UndoingOpenClip(journal, carryLayers: carry);
        service.UndoBatch(batch);
    }
}
