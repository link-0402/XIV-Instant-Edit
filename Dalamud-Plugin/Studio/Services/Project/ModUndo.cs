using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Services.History;

namespace InstantEdit.Studio.Services.Project;

/// <summary>What a mod window's Undo takes back: the mod's newest change in the save history. Dalamud-free.</summary>
internal static class ModUndo
{
    /// <summary>
    /// The newest change the Mod Browser made to a mod since <paramref name="since"/> and that isn't undone yet, or null.
    /// The mod is known by its folder's name, or by its id once Penumbra renamed the folder.
    /// </summary>
    public static HistoryEntry? Newest(IEnumerable<HistoryEntry> entries, string folderName, Guid? modId, DateTimeOffset since)
        => entries.Where(e => e.Source == HistorySource.ModBrowser && e.State == HistoryState.Done && !e.Imported && e.At >= since && OfMod(e, folderName, modId))
            .MaxBy(e => e.At);

    private static bool OfMod(HistoryEntry entry, string folderName, Guid? modId)
        => string.Equals(entry.ModDirectory, folderName, StringComparison.OrdinalIgnoreCase)
        || modId is { } id && id != Guid.Empty && entry.Files.Any(f => f.ModStableId == id);
}
