using System.Security.Cryptography;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Services.Backups;

namespace InstantEdit.Services.History;

/// <summary>
/// Fills the save history once, at the first start that has it, from the stores that kept saves before it: animation journals, Mod Browser
/// operations, the compression list, live texture sessions and the main backup store. Only reads them. Dalamud-free.
/// </summary>
internal static partial class HistoryImport
{
    /// <summary>The file types the main backup store keeps.</summary>
    private static readonly string[] StoreExtensions = [".mdl", ".tex", ".mtrl", ".pap", ".tmb", ".scd"];

    /// <summary>
    /// Builds the history from <paramref name="journals"/> and the other stores, every row marked imported. <paramref name="now"/> is when the
    /// import began: a save older than <paramref name="retention"/> then is left out, and a main-store backup made since (a live save's) only
    /// gives the one before it its after-hash. A save <paramref name="existing"/> (the log's entries) already lists, by source and record, is
    /// left out, except a texture session's, which <see cref="Merge"/> joins to its live row; a main-store backup a row, a journal, a session
    /// or an existing entry names isn't listed again. <paramref name="mainStore"/>'s sources carry each backup's hash; <paramref name="hashOf"/>
    /// hashes a file by its full path, "" when it is gone. A record that can't be read is handed to <paramref name="skipped"/> and left out.
    /// </summary>
    public static IReadOnlyList<HistoryEntry> Build(IReadOnlyList<AnimationEditJournal> journals, IReadOnlyList<BackupEntry> modBrowser,
        TextureBackupJournal compression, IReadOnlyList<TextureEditSession> sessions, IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)> mainStore,
        Func<string, string> hashOf, DateTimeOffset now, TimeSpan retention, IReadOnlyList<HistoryEntry> existing, Action<Exception>? skipped = null)
    {
        // One kept only for its layers can't be undone: it has expired as far as the history goes.
        journals = [.. journals.Where(journal => journal is not { LayersOnly: true })];
        var rows = new List<HistoryEntry>();
        var known = existing.Select(entry => (entry.Source, entry.Record)).ToHashSet();
        void Keep(HistoryEntry? row, HistoryState state = HistoryState.Done, DateTimeOffset? undoneAt = null, bool listedOnce = true)
        {
            if (row is null || now - row.LastAt > retention || listedOnce && known.Contains((row.Source, row.Record)))
                return;
            row.Imported = true;
            row.State = state;
            row.UndoneAt = state == HistoryState.Undone ? undoneAt : null;
            rows.Add(row);
        }
        void Each<T>(IEnumerable<T> records, Action<T> import)
        {
            foreach (var record in records)
            {
                try { import(record); }
                catch (Exception error) { skipped?.Invoke(error); }
            }
        }

        // Animation saves, as the live path lists them: one row a save, one a Save every actor batch; a save that didn't finish is left to the
        // "did not finish" banner.
        static bool Undone(AnimationEditJournal journal) => journal.State is "Undone" or "FilesUndone";
        var finished = journals.Where(journal => journal?.Request is not null && (journal.State == "Completed" || Undone(journal)))
            .OrderBy(journal => journal.CreatedUtc).ToList();
        Each(finished.Where(journal => journal.Request.Batch is null), journal =>
        {
            var row = HistoryEntries.AnimationOf(null, journal, AnimationHistory.ModName(journal));
            if (row is null)
                return;
            row.At = row.LastAt = Utc(journal.CreatedUtc);
            Keep(row, Undone(journal) ? HistoryState.Undone : HistoryState.Done);
        });
        Each(finished.Where(journal => journal.Request.Batch is not null).GroupBy(journal => journal.Request.Batch!.Value), batch =>
        {
            HistoryEntry? row = null;
            foreach (var journal in batch)
            {
                var saves = row?.Saves.Count ?? 0;
                row = HistoryEntries.AnimationOf(row, journal, AnimationHistory.ModName(journal)) ?? row;
                if (row is null || row.Saves.Count == saves)
                    continue;
                var at = Utc(journal.CreatedUtc);
                row.Saves[^1] = row.Saves[^1] with { At = at };
                if (saves == 0)
                    row.At = at;
                row.LastAt = at;
            }
            Keep(row, batch.All(Undone) ? HistoryState.Undone : HistoryState.Done);
        });

        Each(modBrowser.Where(entry => entry?.Files is { Count: > 0 }), entry =>
            Keep(HistoryEntries.ModBrowser(entry), entry.RestoredAt is null ? HistoryState.Done : HistoryState.Undone,
                entry.RestoredAt is { } restoredAt ? Utc(restoredAt) : null));

        // Compression: records from before runs had ids, grouped as the backups of one apply are; a run's records the log doesn't list
        // (it stopped before its entry was written) as one row. A row whose files were all restored is undone; one where only some were
        // lists the others.
        var restored = compression.Restored.Select(Full).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void KeepCompression(Guid run, List<CompressedTexture> textures)
        {
            var left = textures.Where(texture => !restored.Contains(Full(texture.File))).ToList();
            var listed = left.Count == 0 ? textures : left;
            var row = HistoryEntries.Compression(run, listed, listed[0].Compressed);
            row.LastAt = listed.Max(texture => texture.Compressed);
            Keep(row, left.Count == 0 ? HistoryState.Undone : HistoryState.Done, listedOnce: run != Guid.Empty);
        }
        var groups = new List<List<CompressedTexture>>();
        foreach (var texture in compression.Compressed.Where(texture => texture is not null && texture.Run == Guid.Empty).OrderBy(texture => texture.Compressed))
        {
            if (groups.Count == 0 || texture.Compressed - groups[^1][0].Compressed > PreviewBackups.Window)
                groups.Add([]);
            groups[^1].Add(texture);
        }
        Each(groups, group => KeepCompression(Guid.Empty, group));
        Each(compression.Compressed.Where(texture => texture is not null && texture.Run != Guid.Empty).GroupBy(texture => texture.Run),
            run => KeepCompression(run.Key, run.OrderBy(texture => texture.Compressed).ToList()));
        Each(compression.Refits, refit => Keep(HistoryEntries.Refit(refit, refit.ModDirectory, refit.ModName)));

        // A live texture session: its saves oldest first, each the backup a commit took, from its versions (or its only save's backup).
        // Its first save's backup (the captured original) and any versions it no longer keeps are the main store's backups of its file
        // made since the session opened and before its oldest kept version. A save whose backup is gone is left out: an empty
        // before-hash would read as a file the save created.
        var byTarget = mainStore.GroupBy(item => item.Backup.TargetId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(target => target.Key, target => target.OrderBy(item => item.Backup.Created).ToList(), StringComparer.OrdinalIgnoreCase);
        var describer = ModelBackupStore.Unavailable("Only describes targets.");
        Each(sessions, session =>
        {
            var kept = session.Versions.AsEnumerable().Reverse().Select(version => (version.Backup, At: version.Replaced)).ToList();
            if (kept.Count == 0 && session.LastBackup.Length > 0)
                kept.Add((session.LastBackup, session.LastSaved ?? now));
            var saves = kept.Where(save => save.Backup.Length > 0).Select(save => (Backup: BackupOf(save.Backup), save.At, Hash: hashOf(save.Backup)))
                .Where(save => save.Hash.Length > 0).ToList();
            if (saves.Count > 0 && session.Versions.Count > 0 && SessionOpened(session) is { } opened &&
                TargetOf(describer, session) is { } target && byTarget.TryGetValue(target, out var store))
            {
                var names = saves.Select(save => save.Backup.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                saves.InsertRange(0, store.Where(item => item.Backup.Created >= opened && item.Backup.Created < saves[0].At &&
                                                         !names.Contains(item.Backup.Name) && item.Source.Sha256.Length > 0)
                    .Select(item => (Backup: (item.Backup.TargetId, item.Backup.Name), At: item.Backup.Created, Hash: item.Source.Sha256)));
            }
            HistoryEntry? row = null;
            for (var i = 0; i < saves.Count; i++)
            {
                var after = i + 1 < saves.Count ? saves[i + 1].Hash : session.LastCommittedHash;
                var backup = saves[i].Backup;
                row = HistoryEntries.TextureSave(row, session, new TextureCommit(after, Path.Combine(backup.TargetId, backup.Name), string.Empty), saves[i].Hash,
                    false, saves[i].At, BackupOf);
            }
            Keep(row, listedOnce: false);
        });

        // The main store's other backups, grouped per mod as the backups of one apply are. A backup's after-hash is what the next one
        // of its file kept, or for the newest the file as it is now.
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Name(string? backup)
        {
            if (!string.IsNullOrEmpty(backup))
                named.Add(Key(BackupOf(backup)));
        }
        Each(journals.Where(journal => journal is not null), journal =>
        {
            foreach (var change in (journal.Files ?? []).Concat(journal.LibraryFiles ?? []).Concat(journal.DroppedTwins ?? [])
                         .Append(journal.Library?.File).Concat((journal.RaceLibraries ?? []).Select(race => race?.File)).OfType<AnimationFileChange>())
                Name(change.Backup);
        });
        Each(sessions, session =>
        {
            foreach (var backup in session.Versions.Select(version => version.Backup).Append(session.LastBackup).Append(session.Replacement?.Backup ?? string.Empty))
                Name(backup);
        });
        foreach (var entry in existing.Concat(rows))
        {
            foreach (var file in entry.Files.Concat(entry.Kept).Where(file => file.BackupName.Length > 0))
                named.Add(Key((file.BackupTargetId, file.BackupName)));
            foreach (var save in entry.Saves.Where(save => save.BackupName.Length > 0))
                named.Add(Key((save.BackupTargetId, save.BackupName)));
        }
        var listedBackups = new List<(PreviewSource Source, ManagedBackup Backup, string After)>();
        foreach (var ordered in byTarget.Values)
            for (var i = 0; i < ordered.Count; i++)
                if (ordered[i].Backup.Created < now && !named.Contains(Key((ordered[i].Backup.TargetId, ordered[i].Backup.Name))))
                    listedBackups.Add((ordered[i].Source, ordered[i].Backup,
                        i + 1 < ordered.Count ? ordered[i + 1].Source.Sha256 : hashOf(ordered[i].Source.ActualPath)));
        var afters = listedBackups.ToDictionary(item => Key((item.Backup.TargetId, item.Backup.Name)), item => item.After, StringComparer.OrdinalIgnoreCase);
        Each(listedBackups.GroupBy(item => item.Source.ModDirectory, StringComparer.OrdinalIgnoreCase)
            .SelectMany(mod => PreviewBackups.Group(mod.Select(item => new PreviewBackupFile(item.Source, item.Backup)))), together =>
        {
            var row = HistoryEntries.Preview(new HistoryNote(HistorySource.ImportedBackup, "Saved file"),
                together.Files.Select(file => StoreFile(file.Source, file.Backup, afters[Key((file.Backup.TargetId, file.Backup.Name))])).ToList(),
                together.Created);
            row.LastAt = together.Files.Max(file => file.Backup.Created);
            Keep(row, listedOnce: false);
        });
        return rows;
    }

    /// <summary>
    /// An imported row joined to the live row the log already has for it (<paramref name="current"/>), or null to leave the live row as it
    /// is: a texture session's imported saves from before its first live one go first, the row's file taking the oldest save's before-hash
    /// and backup.
    /// </summary>
    public static HistoryEntry? Merge(HistoryEntry imported, HistoryEntry current)
    {
        if (imported.Source != HistorySource.TextureSession || current.Source != HistorySource.TextureSession || current.Files.Count == 0)
            return null;
        var firstLive = current.Saves.Count > 0 ? current.Saves.Min(save => save.At) : current.At;
        var live = current.Saves.Select(save => Key((save.BackupTargetId, save.BackupName))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var earlier = imported.Saves.Where(save => save.At < firstLive && !live.Contains(Key((save.BackupTargetId, save.BackupName)))).ToList();
        if (earlier.Count == 0)
            return null;
        var merged = current.Copy();
        merged.Saves = [.. earlier, .. current.Saves];
        merged.At = earlier[0].At < current.At ? earlier[0].At : current.At;
        merged.Files[0] = merged.Files[0] with { BeforeHash = earlier[0].BeforeHash, BackupTargetId = earlier[0].BackupTargetId, BackupName = earlier[0].BackupName };
        return merged;
    }

    /// <inheritdoc cref="MapTargets(string, IReadOnlySet{string}, out int)"/>
    public static IReadOnlyDictionary<string, (string ModDirectory, string RelativePath)>? MapTargets(string penumbraModRoot, IReadOnlySet<string> targetIds)
        => MapTargets(penumbraModRoot, targetIds, out _);

    /// <summary>
    /// The mod file each of <paramref name="targetIds"/> backs up, found by walking Penumbra's mod folder once: the store names a target by
    /// a hash of its mod and path, which can't be read back. A target whose file is gone (deleted, its mod renamed) is left out. Mod folders
    /// that are links aren't followed: <paramref name="links"/> counts them. Null when the mod folder isn't there.
    /// </summary>
    public static IReadOnlyDictionary<string, (string ModDirectory, string RelativePath)>? MapTargets(string penumbraModRoot, IReadOnlySet<string> targetIds,
        out int links)
    {
        links = 0;
        if (!Directory.Exists(penumbraModRoot))
            return null;
        var found = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        if (targetIds.Count == 0)
            return found;
        var describer = ModelBackupStore.Unavailable("Only describes targets.");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        foreach (var modFolder in Directory.EnumerateDirectories(penumbraModRoot, "*",
                     new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
        {
            var mod = Path.GetFileName(modFolder);
            try
            {
                if ((File.GetAttributes(modFolder) & FileAttributes.ReparsePoint) != 0)
                {
                    links++;
                    continue;
                }
                foreach (var file in Directory.EnumerateFiles(modFolder, "*", options))
                {
                    if (!StoreExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                        continue;
                    var relative = Path.GetRelativePath(modFolder, file).Replace('\\', '/');
                    string id;
                    try { id = describer.Describe(mod, relative).Id; }
                    catch (ArgumentException) { continue; }
                    if (targetIds.Contains(id))
                        found.TryAdd(id, (mod, relative));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A mod folder that can't be read leaves its targets unnamed.
            }
            if (found.Count == targetIds.Count)
                break;
        }
        return found;
    }

    /// <summary>The targets of the main store in <paramref name="backupsFolder"/> (its "Backups" folder): its folders named by a target id.</summary>
    public static IReadOnlySet<string> TargetIds(string backupsFolder)
    {
        if (!Directory.Exists(backupsFolder))
            return new HashSet<string>();
        return Directory.EnumerateDirectories(backupsFolder).Select(Path.GetFileName).OfType<string>().Where(name => TargetIdRegex().IsMatch(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The main store's backups of the files <paramref name="targets"/> names, as <see cref="Build"/> takes them: each source carries the
    /// backup's hash. A restore's own backup (marked by its .restored.json) is left out; one that can't be read is left out and counted in
    /// <paramref name="skipped"/>, as is each backup of a target whose folder can't be read.
    /// </summary>
    public static IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)> MainStore(ModelBackupStore store, string penumbraModRoot,
        IReadOnlyDictionary<string, (string ModDirectory, string RelativePath)> targets, Func<string, string> hashOf, out int skipped)
    {
        skipped = 0;
        var result = new List<(PreviewSource, ManagedBackup)>();
        foreach (var (mod, relative) in targets.Values)
        {
            IReadOnlyList<ManagedBackup> backups;
            try { backups = store.List(mod, relative); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                skipped++;
                continue;
            }
            foreach (var backup in backups)
            {
                try
                {
                    var path = store.Resolve(backup.TargetId, backup.Name);
                    if (store.ReadRestoredFrom(path) is not null)
                        continue;
                    if (hashOf(path) is not { Length: > 0 } hash)
                    {
                        skipped++;
                        continue;
                    }
                    var modFolder = Path.Combine(penumbraModRoot, mod);
                    result.Add((new PreviewSource
                    {
                        GamePath = string.Empty, ActualPath = Path.Combine(modFolder, relative.Replace('/', Path.DirectorySeparatorChar)),
                        State = ResourceSourceState.LoadedMod, ModName = mod, ModDirectory = mod, ModRootPath = modFolder, RelativePath = relative, Sha256 = hash,
                    }, backup));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    skipped++;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Runs the import unless it already ran: the rows <paramref name="build"/> returns are added (a texture session's joined to its live row
    /// by <see cref="Merge"/>) and the import marked done in one save. A build that throws is handed to <paramref name="warn"/> and leaves the
    /// import to the next start, as does <paramref name="stop"/> (the plugin unloading) before the build or before the rows are added.
    /// Returns how many rows were built, or null when nothing was added.
    /// </summary>
    public static int? RunOnce(HistoryLog log, Func<IReadOnlyList<HistoryEntry>> build, Action<Exception> warn, CancellationToken stop = default)
    {
        if (log.ImportedOldStores || !log.Available || stop.IsCancellationRequested)
            return null;
        try
        {
            var rows = build();
            if (stop.IsCancellationRequested)
                return null;
            return log.AddImported(rows, Merge) ? rows.Count : null;
        }
        catch (Exception error)
        {
            warn(error);
            return null;
        }
    }

    /// <summary>A file's SHA-256, uppercase hex; "" when it is gone or can't be read.</summary>
    public static string HashFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return string.Empty;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    /// <summary>The main store's target of a texture session's file; null when it isn't one the store backs up.</summary>
    private static string? TargetOf(ModelBackupStore describer, TextureEditSession session)
    {
        try { return describer.Describe(session.ModDirectory, session.RelativePath).Id; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>When a texture session opened: its folder's creation time; null when the folder is gone.</summary>
    private static DateTimeOffset? SessionOpened(TextureEditSession session)
    {
        try
        {
            return session.CacheRoot.Length > 0 && Directory.Exists(session.Directory)
                ? new DateTimeOffset(DateTime.SpecifyKind(Directory.GetCreationTimeUtc(session.Directory), DateTimeKind.Utc))
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static HistoryFile StoreFile(PreviewSource source, ManagedBackup backup, string after) => new()
    {
        ModDirectory = source.ModDirectory,
        ModName = source.ModName.Length > 0 ? source.ModName : source.ModDirectory,
        ModRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.ModRootPath))) ?? string.Empty,
        RelativePath = source.RelativePath,
        GamePath = source.GamePath,
        ModStableId = source.ModStableId,
        BeforeHash = source.Sha256,
        AfterHash = after,
        BackupTargetId = backup.TargetId,
        BackupName = backup.Name,
    };

    /// <summary>A model backup store's file, from its full path: its target's folder and its name.</summary>
    private static (string TargetId, string Name) BackupOf(string backup) => (Path.GetFileName(Path.GetDirectoryName(backup)) ?? string.Empty, Path.GetFileName(backup));

    private static string Key((string TargetId, string Name) backup) => backup.TargetId + "/" + backup.Name;

    private static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Utc));

    private static string Full(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetIdRegex();
}
