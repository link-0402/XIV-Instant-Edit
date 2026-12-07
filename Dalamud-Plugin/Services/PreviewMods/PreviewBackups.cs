namespace InstantEdit.Services.PreviewMods;

/// <summary> A kept backup of one file a preview can write: the file's source and the backup. <paramref name="Restored"/>: for the backup
/// a restore took of the file it replaced, when the backups it put back were made. </summary>
internal sealed record PreviewBackupFile(PreviewSource Source, ManagedBackup Backup, DateTimeOffset? Restored = null);

/// <summary> Backups made together, such as by one apply: restoring them puts every file back as it was before that moment. </summary>
internal sealed record PreviewBackupGroup(DateTimeOffset Created, IReadOnlyList<PreviewBackupFile> Files)
{
    /// <summary> Made by a restore: when the backups it put back were made. </summary>
    public DateTimeOffset? Restored => Files.Select(f => f.Restored).FirstOrDefault(r => r != null);
}

/// <summary>
/// Groups the kept backups of files a Quick Action reads by when they were made. An apply backs up
/// all the files it writes within a second or two, so backups less than
/// <see cref="Window"/> apart belong together. A file backed up again starts a new group: its second
/// backup holds what the first write left, as when a restore right after an apply backs up the
/// applied files, and folding it into the earlier group would leave no way back to that state.
/// </summary>
internal static class PreviewBackups
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    /// <summary> The groups, newest first, each file in it once. </summary>
    public static IReadOnlyList<PreviewBackupGroup> Group(IEnumerable<PreviewBackupFile> files)
    {
        var groups = new List<List<PreviewBackupFile>>();
        foreach (var file in files.OrderBy(f => f.Backup.Created))
        {
            if (groups.Count == 0 || file.Backup.Created - groups[^1][0].Backup.Created > Window || groups[^1].Any(f => SameFile(f.Source, file.Source)))
                groups.Add([]);
            groups[^1].Add(file);
        }
        return groups.Select(g => new PreviewBackupGroup(g[0].Backup.Created, g)).Reverse().ToList();
    }

    /// <summary> The groups of <paramref name="groups"/> that back up <paramref name="file"/>: a save of it, not another tool's backup of a file beside it. </summary>
    public static IReadOnlyList<PreviewBackupGroup> Holding(IEnumerable<PreviewBackupGroup> groups, PreviewSource file)
        => groups.Where(group => group.Files.Any(f => SameFile(f.Source, file))).ToList();

    /// <summary> What Undo last save puts back, from <paramref name="groups"/> newest first: the newest save older than every save that a
    /// newer restore put back, so undoing again goes further back instead of undoing the undo. Null when there is none. </summary>
    public static PreviewBackupGroup? UndoTarget(IReadOnlyList<PreviewBackupGroup> groups)
    {
        DateTimeOffset? before = null;
        foreach (var group in groups)
        {
            if (group.Restored is { } restored)
                before = before is { } limit && limit < restored ? limit : restored;
            else if (before is not { } limit || group.Created < limit)
                return group;
        }
        return null;
    }

    private static bool SameFile(PreviewSource a, PreviewSource b)
        => string.Equals(a.ModDirectory, b.ModDirectory, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(a.RelativePath.Replace('\\', '/'), b.RelativePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
}
