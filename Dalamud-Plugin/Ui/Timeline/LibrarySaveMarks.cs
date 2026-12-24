using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The library saves that counted the open face's edits as saved, oldest first: undone, in whichever order, the face is unsaved
/// again once no library holds it.
/// </summary>
internal sealed class LibrarySaveMarks
{
    // Each save with the saved document before it and the one it made that.
    private readonly List<(Guid Save, TimelineDocument Before, TimelineDocument Marked)> marks = [];

    /// <summary>The saves an undo would take back.</summary>
    public IReadOnlyList<Guid> Saves => [.. marks.Select(mark => mark.Save)];

    /// <summary>Another clip, or a save elsewhere, holds the edits now.</summary>
    public void Clear() => marks.Clear();

    /// <summary>
    /// A library holds the face: its edits count as saved. <paramref name="save"/> is null when the library had the face already and
    /// nothing was written: undoing the save before it takes this one back too.
    /// </summary>
    public void Saved(TimelineHistory history, Guid? save)
    {
        var before = history.Saved;
        history.MarkSaved();
        // Something else set the saved document since.
        if (marks.Count > 0 && !ReferenceEquals(marks[^1].Marked, before))
            marks.Clear();
        if (save is { } wrote)
            marks.Add((wrote, before, history.Saved));
        else if (marks.Count > 0)
            marks[^1] = marks[^1] with { Marked = history.Saved };
    }

    /// <summary>A library save was undone: the last one gives back the saved document before it, an earlier one hands that on to the save after it.</summary>
    public void Undone(TimelineHistory? history, Guid save)
    {
        var at = marks.FindIndex(mark => mark.Save == save);
        if (at < 0)
            return;
        var undone = marks[at];
        marks.RemoveAt(at);
        if (at < marks.Count)
            marks[at] = marks[at] with { Before = undone.Before };
        else
            history?.UnmarkSaved(undone.Marked, undone.Before);
    }
}
