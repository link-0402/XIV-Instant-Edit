using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services.Backups;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>A Sound library save: the file each write changed, for its history entry, or why nothing was saved.</summary>
internal sealed record SoundLibraryResult(ImmutableArray<HistoryFile> Files, string? Error);

/// <summary>Writes a Sound library save into its library, checking everything first and taking back what it wrote when it fails. Dalamud-free.</summary>
internal static class SoundLibraryWriter
{
    /// <summary>
    /// Writes <paramref name="plan"/> into <paramref name="library"/>. Nothing is written while the plan has a refusal, the library isn't
    /// installed or isn't FileVersion 4, a file changed since it was read (its bytes, or its path's mappings), a file to delete is mapped
    /// by a path the save keeps, or a new sound's path is taken. Then each file written over or removed is backed up (<paramref name="backup"/> copies the library's file by its relative path
    /// and gives the copy's path), files are written, the new sounds mapped in the default files, removed and unmapped paths' mappings
    /// taken out, removed files deleted. A failure partway puts back what it wrote: files, folders and mappings, naming the sounds it
    /// couldn't put back. Reads and writes files:
    /// off the framework thread.
    /// </summary>
    public static SoundLibraryResult Write(SoundLibraryContents library, SoundLibraryPlan plan, Func<string, string> backup)
    {
        static SoundLibraryResult Refused(string error) => new([], error);
        if (plan.Refusals.Length > 0)
            return Refused(plan.Refusals[0]);
        var name = library.Name;
        string Failed(string message) => $"{name} couldn't be saved. {message}";
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library.Root));

        List<(SoundLibraryWrite Write, string Path)> targets;
        try
        {
            if (Check(root, name, plan, out targets) is { } refusal)
                return Refused(refusal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return Refused(Failed(e.Message));
        }

        var backups = new Dictionary<SoundLibraryWrite, string>(ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var (write, _) in targets.Where(target => target.Write.Kind is SoundLibraryWriteKind.Overwrite or SoundLibraryWriteKind.Remove))
                backups[write] = backup(write.RelativePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Refused(Failed(e.Message));
        }

        var adds = targets.Where(target => target.Write.Kind == SoundLibraryWriteKind.Add)
            .Select(target => (target.Write.GamePath, (string?)null, target.Write.RelativePath)).ToList();
        var drops = targets.Where(target => target.Write.Kind is SoundLibraryWriteKind.Remove or SoundLibraryWriteKind.Unmap)
            .Select(target => (target.Write.GamePath, target.Write.RelativePath)).ToList();
        var written = new List<(SoundLibraryWrite Write, string Path)>();
        var made = new List<string>();
        var deleted = new List<(SoundLibraryWrite Write, string Path)>();
        bool mapped = false, unmapped = false;
        SoundLibraryWrite? inFlight = null;
        try
        {
            foreach (var target in targets.Where(target => target.Write.Kind is SoundLibraryWriteKind.Overwrite or SoundLibraryWriteKind.Add))
            {
                if (target.Write.Kind == SoundLibraryWriteKind.Add)
                    MakeFolders(Path.GetDirectoryName(target.Path)!, made);
                // Listed first: a write that fails leaves the file as it was, which putting it back again doesn't change.
                written.Add(target);
                inFlight = target.Write;
                AnimationJournalStore.WriteAtomic(target.Path, target.Write.Bytes!);
                inFlight = null;
            }
            if (adds.Count > 0)
            {
                ModMetadata.MapLibraryFiles(root, adds);
                mapped = true;
            }
            if (drops.Count > 0)
            {
                ModMetadata.RemoveAnimationResourceMappings(root, drops);
                unmapped = true;
            }
            foreach (var target in targets.Where(target => target.Write.Kind == SoundLibraryWriteKind.Remove))
            {
                File.Delete(target.Path);
                deleted.Add(target);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            // The sounds whose change couldn't be put back, named in the error.
            var stuck = new List<string>();
            void Try(Action undo, IEnumerable<string> names)
            {
                try { undo(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    stuck.AddRange(names);
                }
            }
            static IEnumerable<string> Names(IEnumerable<string> gamePaths) => gamePaths.Select(Path.GetFileNameWithoutExtension).OfType<string>();
            foreach (var (write, path) in Enumerable.Reverse(deleted))
                Try(() => AnimationJournalStore.WriteAtomic(path, File.ReadAllBytes(backups[write])), Names([write.GamePath]));
            if (unmapped)
                Try(() => ModMetadata.MapLibraryFiles(root, [.. drops.Select(drop => (drop.GamePath, (string?)null, drop.RelativePath))]),
                    Names(drops.Select(drop => drop.GamePath)));
            if (mapped)
                Try(() => ModMetadata.UnmapLibraryFiles(root, adds), Names(adds.Select(add => add.GamePath)));
            foreach (var (write, path) in Enumerable.Reverse(written))
                // The write that failed left its file as it was: putting it back failing too changes nothing.
                Try(() =>
                {
                    if (write.Kind == SoundLibraryWriteKind.Overwrite)
                        AnimationJournalStore.WriteAtomic(path, File.ReadAllBytes(backups[write]));
                    else if (File.Exists(path))
                        File.Delete(path);
                }, ReferenceEquals(write, inFlight) ? Enumerable.Empty<string>() : Names([write.GamePath]));
            foreach (var folder in Enumerable.Reverse(made))
                Try(() =>
                {
                    if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder);
                }, []);
            var failure = Failed(e.Message);
            if (stuck.Count > 0)
                failure += $" Some changes couldn't be reverted: {string.Join(", ", stuck.Distinct(StringComparer.OrdinalIgnoreCase))}.";
            return Refused(failure);
        }

        var modRoot = Path.GetDirectoryName(root) ?? string.Empty;
        // Unmapped paths last: the history reads a file's rows newest first, so one whose last path this save removed (deleting it) reads
        // as left as it was by its unmapped paths, then removed.
        return new SoundLibraryResult([.. targets.OrderBy(target => target.Write.Kind == SoundLibraryWriteKind.Unmap ? 1 : 0).Select(target => new HistoryFile
        {
            ModDirectory = library.ModDirectory,
            ModName = name,
            ModRoot = modRoot,
            RelativePath = target.Write.RelativePath,
            GamePath = target.Write.GamePath,
            BeforeHash = target.Write.BeforeHash,
            AfterHash = target.Write.Kind switch
            {
                SoundLibraryWriteKind.Remove => string.Empty,
                SoundLibraryWriteKind.Unmap => target.Write.BeforeHash,
                _ => AnimationPap.Hash(target.Write.Bytes!),
            },
            BackupPath = backups.GetValueOrDefault(target.Write) ?? string.Empty,
        })], null);
    }

    /// <summary>
    /// <see cref="Write"/> with its backups in the Mod Browser's store (an operation it never commits, so the Mod Browser lists nothing:
    /// the copies age out with the store's retention), and the save's history entry when it wrote over, removed or unmapped anything; null
    /// when it didn't, a save of only new sounds included (they stay on undo, so there is nothing to take back). Reads and writes files:
    /// off the framework thread.
    /// </summary>
    public static (SoundLibraryResult Result, HistoryEntry? Entry) Save(SoundLibraryContents library, SoundLibraryPlan plan, ModBackupStore backups,
        string cacheRoot, DateTimeOffset at)
    {
        if (plan.Refusals.Length > 0)
            return (new SoundLibraryResult([], plan.Refusals[0]), null);
        BackupOperation operation;
        try
        {
            operation = backups.Begin(library.Root, ModBackupStore.IdOf(library.Root), "Sound library", cacheRoot);
        }
        catch (IOException e)
        {
            return (new SoundLibraryResult([], $"{library.Name} couldn't be saved. {e.Message}"), null);
        }
        using (operation)
        {
            var result = Write(library, plan, relative =>
            {
                operation.Keep(relative);
                return operation.KeptPath(relative);
            });
            return (result, result.Error is null && result.Files.Any(file => SoundLibraryUndoer.KindOf(file) != SoundLibraryChange.Added)
                ? HistoryEntries.SoundLibrary(library.ModDirectory, library.Name, result.Files, operation.Entry.Id.ToString("N"), at)
                : null);
        }
    }

    /// <summary>Every write's file on disk, or the first reason not to write any.</summary>
    private static string? Check(string root, string name, SoundLibraryPlan plan, out List<(SoundLibraryWrite Write, string Path)> targets)
    {
        targets = [];
        if (!Directory.Exists(root))
            return $"{name} isn't installed.";
        JsonObject meta;
        try
        {
            lock (Studio.Services.Project.ModFiles.Gate)
                meta = ModMetadata.LoadV4ModMetadata(root);
        }
        catch (InvalidDataException)
        {
            return $"Open {name} in Penumbra once to update it.";
        }
        var all = ModMetadata.MappedFilesWhere(root, _ => true);
        var mappings = all.ToLookup(mapping => Key(mapping.GamePath), mapping => mapping.RelativePath, StringComparer.OrdinalIgnoreCase);
        // The paths this save takes out: a removed file may still be mapped by them, never by any other.
        var dropped = plan.Writes.Where(write => write.Kind is SoundLibraryWriteKind.Remove or SoundLibraryWriteKind.Unmap)
            .Select(write => Key(write.GamePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var write in plan.Writes)
        {
            var file = Path.GetFileNameWithoutExtension(write.GamePath);
            var path = Path.GetFullPath(Path.Combine(root, write.RelativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
            if (!PathRules.IsPathWithin(path, root) || PathRules.SamePhysicalPath(path, root))
                return $"{name} couldn't be saved. {file} is outside the mod.";
            TextureFiles.EnsureLocalPath(path);
            var mapped = mappings[Key(write.GamePath)].ToList();
            if (write.Kind == SoundLibraryWriteKind.Add)
            {
                if (mapped.Count > 0 || File.Exists(path) || Directory.Exists(path))
                    return $"{write.GamePath} is already in use.";
            }
            else if (mapped.Count != 1 || ModMetadata.DefaultFileMapping(meta, write.GamePath) is not { } own || !SameRelative(own, write.RelativePath) ||
                     !File.Exists(path) || !string.Equals(AnimationPap.Hash(File.ReadAllBytes(path)), write.BeforeHash, StringComparison.OrdinalIgnoreCase))
                return $"{file} changed in {name}. Revert to reload it.";
            else if (write.Kind == SoundLibraryWriteKind.Remove &&
                     all.Any(mapping => !dropped.Contains(Key(mapping.GamePath)) && SameRelative(mapping.RelativePath, write.RelativePath)))
                return $"{file} is shared with other paths in {name}, so it can't be changed here.";
            targets.Add((write, path));
        }
        return null;
    }

    /// <summary>Makes <paramref name="folder"/> and the folders above it that are missing, listing each, outermost first.</summary>
    private static void MakeFolders(string folder, List<string> made)
    {
        var missing = new Stack<string>();
        for (var current = folder; !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
            missing.Push(current);
        while (missing.Count > 0)
        {
            var next = missing.Pop();
            Directory.CreateDirectory(next);
            made.Add(next);
        }
    }

    private static bool SameRelative(string a, string b) =>
        string.Equals(a.Replace('\\', '/').Trim().TrimStart('/'), b.Replace('\\', '/').Trim().TrimStart('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>A game path as meta.json's lookups compare it, for a lookup that ignores case.</summary>
    private static string Key(string gamePath) => gamePath.Replace('\\', '/');
}
