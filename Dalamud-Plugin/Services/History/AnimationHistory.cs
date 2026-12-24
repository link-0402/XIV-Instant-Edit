using InstantEdit.Models;

namespace InstantEdit.Services.History;

/// <summary>
/// Keeps the save history in step with the animation journals as they are saved: a completed save adds or updates its entry, an
/// undone one marks it undone (a batch's row once every save of it is). Every other state is passed over, and a history fault never
/// fails the save: it is handed to the warning. Dalamud-free.
/// </summary>
internal static class AnimationHistory
{
    public static void Saved(HistoryLog history, AnimationEditJournal journal, IEnumerable<AnimationEditJournal> journals, bool instantStartup,
        Action<Exception> warn)
    {
        Action<HistoryLog>? change;
        try { change = Change(journal, journals, instantStartup, DateTimeOffset.UtcNow); }
        catch (Exception error)
        {
            warn(error);
            return;
        }
        if (change is not null)
            Apply(history, change, warn);
    }

    /// <summary>
    /// What a journal's save changes in the history, read from the journal and <paramref name="journals"/> now, so it can be applied later
    /// on another thread: the entry a completed save adds or updates at <paramref name="at"/>, or the undo of an undone one. Null for none.
    /// </summary>
    public static Action<HistoryLog>? Change(AnimationEditJournal journal, IEnumerable<AnimationEditJournal> journals, bool instantStartup, DateTimeOffset at)
    {
        var batch = journal.Request?.Batch;
        var (source, record) = batch is { } id ? (HistorySource.AnimationBatch, id.ToString("N")) : (HistorySource.Animation, journal.Id.ToString("N"));
        if (journal.State == "Completed")
        {
            if (journal.Request is null || HistoryEntries.AnimationSaveOf(journal, ModName(journal), instantStartup, at) is not { } save)
                return null;
            return history => history.Upsert(source, record, existing => HistoryEntries.AnimationOf(existing, save));
        }
        if (journal.State is not ("Undone" or "FilesUndone"))
            return null;
        // A save that never completed finds no entry; a batch's row waits for the last of its saves, not for one past "Keep for".
        if (batch is { } of && journals.Any(other => other.Id != journal.Id && !other.LayersOnly && other.Request?.Batch == of && other.State is not ("Undone" or "FilesUndone")))
            return null;
        return history =>
        {
            if (history.Entries.FirstOrDefault(entry => entry.State == HistoryState.Done && entry.Source == source && entry.Record == record) is { } found)
                history.MarkUndone(found.Id, at);
        };
    }

    /// <summary>Applies a <see cref="Change"/>; a fault goes to <paramref name="warn"/>.</summary>
    public static void Apply(HistoryLog history, Action<HistoryLog> change, Action<Exception> warn)
    {
        try { change(history); }
        catch (Exception error) { warn(error); }
    }

    /// <summary>The name of the mod a save wrote: its source's for In place, the new mod's, the library's; else its folder.</summary>
    internal static string ModName(AnimationEditJournal journal)
    {
        var first = journal.Files.FirstOrDefault(file => file.AliasOf == null);
        if (first is not null && journal.Request?.Capture is { Sources.IsDefault: false } capture &&
            capture.Sources.FirstOrDefault(source => source.GamePath == first.GamePath && source.ModDirectory == first.ModDirectory) is { ModName: { Length: > 0 } own })
            return own;
        if (journal.Request?.Destination == AnimationDestination.NewMod && journal.Request.ModName.Length > 0)
            return journal.Request.ModName;
        if (journal.Library is { Name.Length: > 0 } library && first is null)
            return library.Name;
        return first?.ModDirectory is { Length: > 0 } directory ? directory : journal.ModDirectory;
    }
}
