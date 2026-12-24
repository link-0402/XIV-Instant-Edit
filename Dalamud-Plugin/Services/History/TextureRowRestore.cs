namespace InstantEdit.Services.History;

/// <summary>How a Restore this version ended: an error text (null when the version is back), and whether it stopped for a file changed outside.</summary>
internal sealed record TextureRestoreResult(string? Error, bool ChangedOutside = false);

/// <summary>
/// One line of a texture row's version list: the file save <see cref="Save"/> wrote, or (<see cref="FileBefore"/>) the file a later
/// save found there instead. <see cref="At"/> is the time the line shows.
/// </summary>
internal sealed record TextureVersionLine(int Save, DateTimeOffset At, bool FileBefore, bool Current);

/// <summary>
/// Restore this version on a texture row of the History tab: a version the row lists is written back as a new save, so the newer saves stay.
/// A live session restores through itself and the row gets that save here; one whose file changed outside it is treated as discarded once the
/// overwrite is confirmed. A discarded one (no session) has its mod file put back through
/// the preview writer's restore (which keeps the file as it is in the backup store, reloads the mod and redraws the player), and the row
/// gets the new save. Dalamud-free: each seam is the plugin's own service.
/// </summary>
/// <param name="isLive">Whether a texture session with this id is open.</param>
/// <param name="liveOriginal">The captured original (original.tex) of an open session, for a preview; null without one.</param>
/// <param name="restoreLive">The open session's restore: its id and the backup's name in the main store, "" for the captured original.</param>
/// <param name="liveSave">What the open session's last commit left: the file's hash and the backup it took (target, name).</param>
/// <param name="resolve">A backup's full path from its target and name; throws <see cref="FileNotFoundException"/> when it is gone.</param>
/// <param name="files">The preview writer's restore of a file from its backup.</param>
/// <param name="newestBackup">The newest backup in the main store of the row's file: what the restore took of the file it replaced.</param>
/// <param name="editBlock">Why the texture may not be written (a shared game texture); empty when it may.</param>
/// <param name="liveBlock">Why the open session can't restore (it conflicts or needs its mod); null when it can. Asked before its restore pauses it.</param>
internal sealed class TextureRowRestore(HistoryLog log, Func<Guid, bool> isLive, Func<Guid, string?> liveOriginal, Func<Guid, string, Task> restoreLive,
    Func<Guid, (string Hash, string TargetId, string Name)> liveSave, Func<string, string, string> resolve, PreviewUndoer files,
    Func<HistoryFile, (string TargetId, string Name)?> newestBackup, Func<string, string> hashOf, Func<HistoryFile, string> editBlock, Func<DateTimeOffset> now,
    Func<Guid, string?>? liveBlock = null)
{
    /// <summary>
    /// The version lines of a row, newest first, one per backup. Save i's line is the file save i wrote, whose bytes are save i+1's backup
    /// (the newest is the file as it is, current). When the file changed between the two (the next save's before-hash isn't this save's
    /// after-hash, such as after a reconnect) the line is the file the next save found, "Mod file before".
    /// </summary>
    public static IReadOnlyList<TextureVersionLine> Lines(HistoryEntry row)
    {
        var lines = new List<TextureVersionLine>();
        for (var i = row.Saves.Count - 1; i >= 0; i--)
        {
            var current = i == row.Saves.Count - 1;
            var next = current ? null : row.Saves[i + 1];
            var broken = next is not null && next.BeforeHash.Length > 0 && row.Saves[i].AfterHash.Length > 0 &&
                         !string.Equals(next.BeforeHash, row.Saves[i].AfterHash, StringComparison.OrdinalIgnoreCase);
            lines.Add(new TextureVersionLine(i, broken ? next!.At : row.Saves[i].At, broken, current));
        }
        return lines;
    }

    /// <summary>
    /// The backup that holds a version the tab lists, as its target and name (an empty name: the version is the session's captured original).
    /// Save <paramref name="save"/>'s file is the backup the next save took; null for the original is save 0's backup.
    /// Null as the result: no such version, or the file as it is now.
    /// </summary>
    public static (string TargetId, string Name)? BackupOf(HistoryEntry row, int? save)
    {
        if (save is null)
            return row.Saves.Count == 0 ? null : (row.Saves[0].BackupTargetId, row.Saves[0].BackupName);
        var index = save.Value;
        if (index < 0 || index >= row.Saves.Count - 1)
            return null;
        var next = row.Saves[index + 1];
        return (next.BackupTargetId, next.BackupName);
    }

    /// <summary>The texture file a version's picture is drawn from, or null for the file as it is now or one that isn't there.</summary>
    public string? PreviewFile(HistoryEntry row, int? save)
    {
        try
        {
            if (BackupOf(row, save) is not { } found)
                return null;
            var (target, name) = found;
            if (name.Length > 0)
                return resolve(target, name);
            return Guid.TryParseExact(row.Record, "N", out var id) ? liveOriginal(id) : null;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the version back. <paramref name="save"/> is its index in <see cref="HistoryEntry.Saves"/> (null: the original). Without
    /// <paramref name="overwrite"/>, a mod file that changed since the row's last save stops the restore and says so (<see cref="TextureRestoreResult.ChangedOutside"/>).
    /// </summary>
    public async Task<TextureRestoreResult> RestoreAsync(HistoryEntry row, int? save, bool overwrite)
    {
        try
        {
            return await RestoreCoreAsync(row, save, overwrite).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return new TextureRestoreResult(error.Message);
        }
    }

    /// <summary>Whether the log still has the row as the tab saw it: Done, with the same saves.</summary>
    private bool Unchanged(HistoryEntry row)
        => log.Entries.FirstOrDefault(entry => entry.Id == row.Id) is { State: HistoryState.Done } now && now.Saves.Count == row.Saves.Count;

    private async Task<TextureRestoreResult> RestoreCoreAsync(HistoryEntry row, int? save, bool overwrite)
    {
        if (row.State != HistoryState.Done)
            return new TextureRestoreResult("This save was undone.");
        if (row.Files.Count == 0 || !Guid.TryParseExact(row.Record, "N", out var session))
            return new TextureRestoreResult("The history entry is damaged.");
        if (BackupOf(row, save) is not { } found)
            return new TextureRestoreResult("That is already the current version.");
        var (target, name) = found;
        if (!Unchanged(row))
            return new TextureRestoreResult("The history has changed.");

        var file = row.Files[0];
        var path = file.FullPath;
        if (isLive(session))
        {
            // Refused before the session's restore, which pauses the session first.
            if (liveBlock?.Invoke(session) is { } refused)
                return new TextureRestoreResult(refused);
            var before = hashOf(path);
            var committed = liveSave(session).Hash;
            if (string.IsNullOrEmpty(committed) || string.Equals(before, committed, StringComparison.OrdinalIgnoreCase))
            {
                await restoreLive(session, name).ConfigureAwait(false);
                // The session's restore commits without a save of its own: the row gets it here.
                var (hash, backupTarget, backupName) = liveSave(session);
                Append(row, before, hash, backupTarget, backupName);
                return new TextureRestoreResult(null);
            }
            // The file changed outside the session: asked first, and a yes puts the backup back as for a discarded session. The row gets
            // that save, so a session whose file only the plugin's own features changed takes the restored file as its last save; after
            // any other change it conflicts on its next save. Its captured original lives only in the session, which must be reconnected first.
            if (name.Length == 0)
                return new TextureRestoreResult(ReconnectFirst);
            if (!overwrite)
                return ChangedOutside(file);
        }

        if (editBlock(file) is { Length: > 0 } blocked)
            return new TextureRestoreResult(blocked);
        if (name.Length == 0)
            return new TextureRestoreResult("The original version isn't available.");
        try
        {
            _ = resolve(target, name);
        }
        catch (FileNotFoundException)
        {
            return new TextureRestoreResult("The backup for that version is missing.");
        }

        var current = hashOf(path);
        if (!overwrite && !string.Equals(current, file.AfterHash, StringComparison.OrdinalIgnoreCase))
            return ChangedOutside(file);

        // The file as it is now is kept in the store, the mod reloads and the player redraws, all by the preview writer's restore.
        var before0 = newestBackup(file);
        var warnings = new List<string>();
        // The hash of that backup, not of the row's first one: the restore checks it.
        var wanted = row.Saves.FirstOrDefault(saved => saved.BackupTargetId == target && saved.BackupName == name)?.BeforeHash ?? string.Empty;
        await files.RestoreFilesAsync([file with { BeforeHash = wanted, BackupTargetId = target, BackupName = name }], now(), warnings).ConfigureAwait(false);
        var kept = newestBackup(file) is { } after && after != before0 ? after : (TargetId: string.Empty, Name: string.Empty);
        Append(row, current, hashOf(path), kept.TargetId, kept.Name);
        // The file is written either way; a mod that didn't reload or a player who didn't redraw still shows the old version.
        return new TextureRestoreResult(warnings.Count == 0 ? null : $"Version restored. {string.Join(" ", warnings)}");
    }

    /// <summary>Why a live session's version can't be restored until the session is reconnected.</summary>
    public const string ReconnectFirst = "Reconnect the session first.";

    private static TextureRestoreResult ChangedOutside(HistoryFile file)
        => new($"{Path.GetFileName(file.RelativePath)} was changed outside Instant Edit.", ChangedOutside: true);

    /// <summary>Adds the save to the row's log entry, and its file's hash.</summary>
    private void Append(HistoryEntry row, string before, string after, string backupTarget, string backupName)
    {
        var at = now();
        log.Upsert(HistorySource.TextureSession, row.Record, existing =>
        {
            var entry = existing ?? throw new InvalidOperationException("This save is no longer in the history.");
            entry.Files[0] = entry.Files[0] with { AfterHash = after };
            entry.Saves.Add(new HistorySave { At = at, BeforeHash = before, AfterHash = after, BackupTargetId = backupTarget, BackupName = backupName });
            entry.LastAt = at;
            return entry;
        });
    }
}
