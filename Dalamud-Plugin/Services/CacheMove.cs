using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace InstantEdit.Services;

/// <summary>
/// How many files a cache move moved (or found already at the target), and each file it left in place as
/// "&lt;relative path&gt;: &lt;reason&gt;". <paramref name="KeptFromOldCache"/>: how many of the old cache's a later run may still
/// move (held open, unreadable, not deletable); a link or a different file at the target stays for good and isn't counted.
/// <paramref name="OldCacheFirst"/> and <paramref name="OldCacheCount"/>: where the old cache's lines sit in <paramref name="Kept"/>.
/// </summary>
internal sealed record CacheMoveResult(int Moved, IReadOnlyList<string> Kept, int KeptFromOldCache = 0, int OldCacheFirst = 0, int OldCacheCount = 0)
{
    /// <summary> What the old cache kept, relative to it. </summary>
    public IEnumerable<string> FromOldCache => Kept.Skip(OldCacheFirst).Take(OldCacheCount);

    /// <summary> What the config folder kept, relative to it (the lines before the old cache's). </summary>
    public IEnumerable<string> FromConfig => Kept.Take(OldCacheFirst);

    /// <summary> The saved files whose paths couldn't be rewritten (the lines after the old cache's). </summary>
    public IEnumerable<string> FromPathFiles => Kept.Skip(OldCacheFirst + OldCacheCount);
}

/// <summary>
/// The one-time move into a newly chosen cache folder: the backups and animation records the config folder
/// kept, then the old cache's own entries, merge into it file by file. A file never replaces another: one
/// whose target already holds the same bytes is deleted, one whose target differs stays where it is, as does
/// one that can't be moved (held open by Blender or an image editor). A backup and its side files, and an
/// animation record's folder, move together or not at all; a texture's saved layers stay while a project file of theirs does. Across volumes a file is copied to a temporary
/// name, checked against the original and only then renamed, so a cut-off copy never takes the real name.
/// Links are never followed. Then the saved files that name absolute cache paths are pointed at the new
/// folder. Running it again changes nothing. Dalamud-free.
/// </summary>
internal static partial class CacheMove
{
    private const string Different = "a different file is already at the target";
    private const string Link = "a link, left as it is";
    private const string WithTheRest = "kept with its related files";
    private const string ConfigRecord = "the config folder's record of this edit was moved instead";
    /// <summary> The name a copy has until it is checked. Keep in the owned temporary names (TextureFiles, cache.py). </summary>
    private static readonly Regex Temporary = new(@"^\.cache-move\.[0-9a-f]{32}\.tmp$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Job folders their own cleanup empties; what runs in them keeps the paths it was given.
    private static readonly HashSet<string> Scratch = new(StringComparer.OrdinalIgnoreCase)
    {
        "imports", "exports", "game-exports", "animation-preview", "physics-preview", "item-effect-preview",
        "material-preview", "head-tracking-preview",
    };
    private static readonly string[] Journals = ["ModBackups.json", "CompressedTextures.json", "History.json"];
    // Saved lists whose entries no move merges: two of them both hold live entries.
    private static readonly HashSet<string> Lists = new(StringComparer.OrdinalIgnoreCase)
    {
        "ModBackups.json", "CompressedTextures.json", "TextureSessions.json", "History.json",
    };
    private const string SecondList = "a second list, not merged";
    // ModelBackupStore's side files: it deletes one whose .bak isn't beside it.
    private static readonly string[] BackupSideFiles = [".est.json", ".race.json", ".hairskel.json", ".restored.json"];
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private sealed class Outcome(bool alwaysCopy)
    {
        public readonly bool AlwaysCopy = alwaysCopy;
        public readonly List<string> Kept = [];
        // Of those, the ones a later run may move: held open, unreadable, not deletable; not links or different files.
        public int Transient;
        public int Moved;

        public void Keep(string line, bool transient)
        {
            Kept.Add(line);
            if (transient)
                Transient++;
        }
    }

    /// <param name="fromRoot">The old cache root (...\XIV Instant Edit); missing is fine.</param>
    /// <param name="toRoot">The new cache root, already through <see cref="TextureFiles.EnsureCacheRoot"/>.</param>
    /// <param name="pathFiles">
    /// The saved JSON files whose absolute cache paths are rewritten, at the place they sit after the move
    /// (a missing one is skipped). Other saved files recompute their paths: animation records rebase their
    /// staged files and resolve backups by file name, the export contexts, Painter's job.json and the
    /// skeleton, face and library-scan indexes name mod files, relative paths or scratch folders that
    /// stay behind, and the preview records name their scratch session folders, which also stay. The Mod
    /// Browser's import folders (package-imports moves with the cache) are named in the plugin configuration:
    /// the caller points those at the new folder with <see cref="RebasePath"/>. Each import folder's
    /// blender-exports.json is rewritten here.
    /// </param>
    public static CacheMoveResult Run(string fromRoot, string toRoot, string configDirectory, IReadOnlyList<string> pathFiles)
        => Run(fromRoot, toRoot, configDirectory, pathFiles, alwaysCopy: false);

    /// <param name="alwaysCopy">Tests: move every file the way it moves across volumes.</param>
    internal static CacheMoveResult Run(string fromRoot, string toRoot, string configDirectory, IReadOnlyList<string> pathFiles, bool alwaysCopy)
    {
        fromRoot = Normalize(fromRoot);
        toRoot = Normalize(toRoot);
        var config = Normalize(configDirectory);
        var outcome = new Outcome(alwaysCopy);
        Sweep(toRoot);

        // The config folder first: its records and backups are the live ones.
        Merge(Path.Combine(config, "Backups"), Path.Combine(toRoot, "backups"), config, outcome);
        Merge(Path.Combine(config, "history-kept"), Path.Combine(toRoot, "history-kept"), config, outcome);
        var configRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var edits = Path.Combine(config, "AnimationEdits");
        if (Directory.Exists(edits))
        {
            // Only the records' folders: the Timeline autosaves beside them stay in the config folder.
            foreach (var folder in List(edits, config, outcome))
                if (IsRecordFolder(folder))
                {
                    configRecords.Add(Path.GetFileName(folder));
                    MergeRecord(folder, Path.Combine(toRoot, "AnimationEdits", Path.GetFileName(folder)), config, outcome);
                }
        }
        foreach (var journal in Journals)
            Merge(Path.Combine(config, journal), Path.Combine(toRoot, journal), config, outcome);

        var keptBeforeOld = outcome.Kept.Count;
        var transientBeforeOld = outcome.Transient;
        if (Directory.Exists(fromRoot) && !PathRules.SamePhysicalPath(fromRoot, toRoot))
        {
            foreach (var entry in List(fromRoot, fromRoot, outcome))
            {
                var name = Path.GetFileName(entry);
                try
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    {
                        outcome.Keep($"{name}: {Link}", transient: false);
                        continue;
                    }
                    if (!TextureFiles.IsOwnedRootEntry(entry) || Scratch.Contains(name))
                        continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { outcome.Keep($"{name}: {e.Message}", transient: true); continue; }
                if (name.Equals("AnimationEdits", StringComparison.OrdinalIgnoreCase))
                    MergeOldRecords(entry, Path.Combine(toRoot, name), fromRoot, configRecords, outcome);
                else if (name.Equals(TextureEditor.TextureProjectStore.FolderName, StringComparison.OrdinalIgnoreCase) && Directory.Exists(entry))
                    MergeProjects(entry, Path.Combine(toRoot, name), fromRoot, outcome);
                else
                    Merge(entry, Path.Combine(toRoot, name), fromRoot, outcome);
            }
        }

        var keptFromOld = outcome.Kept.Count - keptBeforeOld;
        var transientFromOld = outcome.Transient - transientBeforeOld;
        foreach (var file in pathFiles)
            Rebase(file, fromRoot, toRoot, outcome.Kept);
        // Blender's list of the models it saved into an import folder names their sources by full path.
        if (!PathRules.SamePhysicalPath(fromRoot, toRoot))
            foreach (var list in ImportLists(toRoot))
                Rebase(list, fromRoot, toRoot, outcome.Kept);
        return new CacheMoveResult(outcome.Moved, outcome.Kept, transientFromOld, keptBeforeOld, keptFromOld);
    }

    /// <summary> Each import folder's blender-exports.json (Studio's BlenderExports, stash.py). </summary>
    private static string[] ImportLists(string toRoot)
    {
        try
        {
            var imports = Path.Combine(toRoot, "package-imports");
            return Directory.Exists(imports)
                ? Directory.GetDirectories(imports).Select(folder => Path.Combine(folder, "blender-exports.json")).ToArray()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary> A saved path under <paramref name="fromRoot"/> at its place under <paramref name="toRoot"/>; any other path, or one that can't be read as a path, as it is. </summary>
    public static string RebasePath(string path, string fromRoot, string toRoot)
    {
        try { return Rebased(path, Normalize(fromRoot), Normalize(toRoot)) ?? path; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsRecordFolder(string path)
        => Guid.TryParseExact(Path.GetFileName(path), "N", out _) && Directory.Exists(path);

    /// <summary>
    /// An older version's records: one the config folder also had stays (that one is live), and the
    /// Timeline autosaves an older version kept here stay too.
    /// </summary>
    private static void MergeOldRecords(string source, string target, string sourceRoot, HashSet<string> configRecords, Outcome outcome)
    {
        foreach (var folder in List(source, sourceRoot, outcome))
        {
            if (!IsRecordFolder(folder))
                continue;
            if (configRecords.Contains(Path.GetFileName(folder)))
                outcome.Keep($"{Path.GetRelativePath(sourceRoot, folder)}: {ConfigRecord}", transient: false);
            else
                MergeRecord(folder, Path.Combine(target, Path.GetFileName(folder)), sourceRoot, outcome);
        }
        DeleteIfEmpty(source);
    }

    /// <summary> Lists a folder's entries, reporting links (left alone) and splitting files from folders. </summary>
    private static (List<string> Files, List<string> Folders) Entries(string folder, string sourceRoot, Outcome outcome)
    {
        var files = new List<string>();
        var folders = new List<string>();
        foreach (var entry in List(folder, sourceRoot, outcome))
        {
            try
            {
                var attributes = File.GetAttributes(entry);
                // A link may lead anywhere, into the user's mods too.
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    outcome.Keep($"{Path.GetRelativePath(sourceRoot, entry)}: {Link}", transient: false);
                else if ((attributes & FileAttributes.Directory) != 0)
                    folders.Add(entry);
                else
                    files.Add(entry);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                outcome.Keep($"{Path.GetRelativePath(sourceRoot, entry)}: {e.Message}", transient: true);
            }
        }
        return (files, folders);
    }

    private static void Merge(string source, string target, string sourceRoot, Outcome outcome)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(source); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            outcome.Keep($"{Path.GetRelativePath(sourceRoot, source)}: {e.Message}", transient: true);
            return;
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            outcome.Keep($"{Path.GetRelativePath(sourceRoot, source)}: {Link}", transient: false);
            return;
        }
        if ((attributes & FileAttributes.Directory) == 0)
        {
            MergeUnit([source], Path.GetDirectoryName(target)!, sourceRoot, outcome);
            return;
        }
        // The same folder, or one holding the new cache, is never merged into itself.
        if (PathRules.SamePhysicalPath(source, target) || PathRules.IsPathWithin(target, source))
            return;
        Sweep(target);
        var (files, folders) = Entries(source, sourceRoot, outcome);
        foreach (var unit in BackupUnits(files))
            MergeUnit(unit, target, sourceRoot, outcome);
        foreach (var folder in folders)
            Merge(folder, Path.Combine(target, Path.GetFileName(folder)), sourceRoot, outcome);
        DeleteIfEmpty(source);
    }

    /// <summary> An animation record's folder: its files move together, journal.json last. </summary>
    private static void MergeRecord(string source, string target, string sourceRoot, Outcome outcome)
    {
        try
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            {
                outcome.Keep($"{Path.GetRelativePath(sourceRoot, source)}: {Link}", transient: false);
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            outcome.Keep($"{Path.GetRelativePath(sourceRoot, source)}: {e.Message}", transient: true);
            return;
        }
        if (PathRules.SamePhysicalPath(source, target) || PathRules.IsPathWithin(target, source))
            return;
        Sweep(target);
        var (files, folders) = Entries(source, sourceRoot, outcome);
        MergeUnit(files.OrderBy(file => Path.GetFileName(file).Equals("journal.json", StringComparison.OrdinalIgnoreCase)).ToList(),
            target, sourceRoot, outcome);
        foreach (var folder in folders)
            Merge(folder, Path.Combine(target, Path.GetFileName(folder)), sourceRoot, outcome);
        DeleteIfEmpty(source);
    }

    /// <summary>
    /// The Texture Editor's layers, a folder per texture. Its project files go first, together: the clean-up deletes originals and
    /// tiles no project beside them names, so while a project file stays the rest of its folder does too.
    /// </summary>
    private static void MergeProjects(string source, string target, string sourceRoot, Outcome outcome)
    {
        if (PathRules.SamePhysicalPath(source, target) || PathRules.IsPathWithin(target, source))
            return;
        var (loose, textures) = Entries(source, sourceRoot, outcome);
        foreach (var file in loose)
            MergeUnit([file], target, sourceRoot, outcome);
        foreach (var texture in textures)
        {
            var folder = Path.Combine(target, Path.GetFileName(texture));
            Sweep(folder);
            var transient = outcome.Transient;
            var (files, folders) = Entries(texture, sourceRoot, outcome);
            var state = files.FirstOrDefault(file => Path.GetFileName(file).Equals(TextureEditor.TextureProjectStore.StateName, StringComparison.OrdinalIgnoreCase));
            var projects = files.Where(file => file != state && Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase)).ToList();
            var rest = files.Where(file => file != state).Except(projects).ToList();
            // An entry that couldn't be looked at may be a project file.
            if (outcome.Transient > transient || !MergeUnit(projects, folder, sourceRoot, outcome))
            {
                foreach (var file in rest)
                    outcome.Keep($"{Path.GetRelativePath(sourceRoot, file)}: {WithTheRest}", outcome.Transient > transient);
                continue;
            }
            foreach (var file in rest)
                MergeUnit([file], folder, sourceRoot, outcome);
            foreach (var inner in folders)
                Merge(inner, Path.Combine(folder, Path.GetFileName(inner)), sourceRoot, outcome);
            // The clean-up of the new cache notes its own.
            try
            {
                if (state is not null)
                    DeleteSource(state);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                outcome.Keep($"{Path.GetRelativePath(sourceRoot, state!)}: {e.Message}", transient: true);
            }
            DeleteIfEmpty(texture);
        }
        DeleteIfEmpty(source);
    }

    /// <summary> Each backup with its side files, side files first; every other file on its own. </summary>
    private static IEnumerable<List<string>> BackupUnits(List<string> files)
    {
        string Key(string file)
        {
            var name = Path.GetFileName(file);
            foreach (var suffix in BackupSideFiles)
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name[..^suffix.Length].EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                    return name[..^suffix.Length];
            return name;
        }
        return files.GroupBy(Key, StringComparer.OrdinalIgnoreCase)
            .Select(unit => unit.OrderBy(file => Path.GetFileName(file).Equals(unit.Key, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private enum Plan { Move, Same, Different }

    /// <summary>
    /// Moves files that belong together into <paramref name="targetFolder"/>, in order, or none of them: when one
    /// can't go, the copies already made are dropped, and every file of the unit is kept and listed. False when they stayed.
    /// </summary>
    private static bool MergeUnit(List<string> sources, string targetFolder, string sourceRoot, Outcome outcome)
    {
        if (sources.Count == 0)
            return true;
        string Relative(string source) => Path.GetRelativePath(sourceRoot, source);
        string Target(string source) => Path.Combine(targetFolder, Path.GetFileName(source));
        void KeepAll(string failed, string reason, bool transient)
        {
            foreach (var source in sources)
                outcome.Keep($"{Relative(source)}: {(source == failed ? reason : WithTheRest)}", transient);
        }

        var plans = new Plan[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var target = Target(sources[i]);
            try
            {
                if (PathRules.SamePhysicalPath(sources[i], target))
                    return false;
                plans[i] = !File.Exists(target) && !Directory.Exists(target) ? Plan.Move
                    : File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0 && SameBytes(sources[i], target) ? Plan.Same
                    : Plan.Different;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { KeepAll(sources[i], e.Message, transient: true); return false; }
        }
        if (Array.IndexOf(plans, Plan.Different) is var different and >= 0)
        {
            // Two backup lists or session catalogs both hold live entries; nothing merges them, so the old one stays remembered.
            if (IsList(sources[different], sourceRoot))
                KeepAll(sources[different], SecondList, transient: true);
            else
                KeepAll(sources[different], Different, transient: false);
            return false;
        }

        // The files before the last one are copied, and their originals go only once the last one (the .bak or
        // journal.json) has landed: a failure or a cut-off run leaves an extra copy, never a lone side file.
        var last = Array.LastIndexOf(plans, Plan.Move);
        var copied = new List<string>();
        for (var i = 0; i < sources.Count; i++)
        {
            if (plans[i] != Plan.Move)
                continue;
            try
            {
                if (i == last)
                {
                    if (Transfer(sources[i], Target(sources[i]), outcome.AlwaysCopy) is { } leftBehind)
                        outcome.Keep($"{Relative(sources[i])}: copied, but the original couldn't be deleted: {leftBehind}", transient: true);
                    else
                        outcome.Moved++;
                }
                else
                {
                    Directory.CreateDirectory(targetFolder);
                    CopyChecked(sources[i], Target(sources[i]));
                    copied.Add(sources[i]);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                foreach (var source in copied)
                {
                    try { File.Delete(Target(source)); }
                    catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                    {
                        outcome.Keep($"{Relative(source)}: an extra copy was left at the target: {back.Message}", transient: true);
                    }
                }
                KeepAll(sources[i], e.Message, transient: true);
                return false;
            }
        }
        foreach (var source in copied)
        {
            try
            {
                DeleteSource(source);
                outcome.Moved++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                outcome.Keep($"{Relative(source)}: copied, but the original couldn't be deleted: {e.Message}", transient: true);
            }
        }

        for (var i = 0; i < sources.Count; i++)
        {
            if (plans[i] != Plan.Same)
                continue;
            try
            {
                // The target stays open without delete sharing while the source is deleted: when both names
                // are one file (a junction or a substituted drive above a root), the delete fails instead.
                using var copy = new FileStream(Target(sources[i]), FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!SameBytes(sources[i], copy))
                {
                    var list = IsList(sources[i], sourceRoot);
                    outcome.Keep($"{Relative(sources[i])}: {(list ? SecondList : Different)}", transient: list);
                    continue;
                }
                try { DeleteSource(sources[i]); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    outcome.Keep($"{Relative(sources[i])}: the target already has the same file, but the original couldn't be deleted: {e.Message}", transient: true);
                    continue;
                }
                outcome.Moved++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                outcome.Keep($"{Relative(sources[i])}: {e.Message}", transient: true);
            }
        }
        return true;
    }

    /// <summary>
    /// Moves a file to a name that doesn't exist yet. Returns why the original is still there when it was copied
    /// but couldn't be deleted, else null; throws when the target didn't get the file.
    /// </summary>
    private static string? Transfer(string source, string target, bool alwaysCopy)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (!alwaysCopy && Rename(source, target))
            return null;
        CopyChecked(source, target);
        try
        {
            DeleteSource(source);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// Deletes a source whose copy is already checked at the target (or whose target holds the same bytes); a read-only
    /// one is made writable first, so it isn't kept for good. A link was never followed this far.
    /// </summary>
    private static void DeleteSource(string source)
    {
        var attributes = File.GetAttributes(source);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(source, attributes & ~FileAttributes.ReadOnly);
        File.Delete(source);
    }

    /// <summary> A backup list or session catalog at the top of its folder: each copy holds live entries. </summary>
    private static bool IsList(string source, string sourceRoot)
        => Lists.Contains(Path.GetFileName(source)) && string.Equals(Path.GetDirectoryName(source), sourceRoot, StringComparison.OrdinalIgnoreCase);

    /// <summary> A rename that never copies and never replaces; false when the two are on different volumes. </summary>
    private static bool Rename(string source, string target)
    {
        if (MoveFileEx(Extended(source), Extended(target), 0))
            return true;
        var error = Marshal.GetLastPInvokeError();
        const int notSameDevice = 17;
        if (error == notSameDevice)
            return false;
        throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
    }

    private static string Extended(string path)
        => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existing, string replacement, uint flags);

    /// <summary> Copies under a temporary name beside the target, flushes and compares it, then renames it. </summary>
    private static void CopyChecked(string source, string target)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".cache-move.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            File.SetLastWriteTimeUtc(temporary, File.GetLastWriteTimeUtc(source));
            using (var copy = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read))
                if (!SameBytes(source, copy))
                    throw new IOException("The copy didn't match the original.");
            if (!Rename(temporary, target))
                throw new IOException("The copy couldn't be renamed.");
        }
        catch
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary> Removes copies an interrupted move left in <paramref name="folder"/>. </summary>
    private static void Sweep(string folder)
    {
        try
        {
            if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                return;
            foreach (var file in Directory.EnumerateFiles(folder, ".cache-move.*.tmp"))
                if (Temporary.IsMatch(Path.GetFileName(file)))
                    File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void DeleteIfEmpty(string folder)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary> The folder's entries, or none with the reason kept when it can't be listed. </summary>
    private static string[] List(string folder, string sourceRoot, Outcome outcome)
    {
        try { return Directory.EnumerateFileSystemEntries(folder).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            outcome.Keep($"{Path.GetRelativePath(sourceRoot, folder)}: {e.Message}", transient: true);
            return [];
        }
    }

    private static bool SameBytes(string source, string target)
    {
        using var copy = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SameBytes(source, copy);
    }

    private static bool SameBytes(string source, FileStream b)
    {
        using var a = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (a.Length != b.Length)
            return false;
        var bufferA = new byte[81920];
        var bufferB = new byte[81920];
        while (true)
        {
            var read = a.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false);
            if (read == 0)
                return true;
            if (b.ReadAtLeast(bufferB, read, throwOnEndOfStream: false) != read ||
                !bufferA.AsSpan(0, read).SequenceEqual(bufferB.AsSpan(0, read)))
                return false;
        }
    }

    /// <summary> Points every string in <paramref name="file"/> that names a path under the old root at the new one. </summary>
    private static void Rebase(string file, string fromRoot, string toRoot, List<string> kept)
    {
        try
        {
            if (!File.Exists(file))
                return;
            var changed = false;
            var root = Rebase(JsonNode.Parse(File.ReadAllBytes(file)), fromRoot, toRoot, ref changed);
            if (!changed)
                return;
            var temporary = file + ".tmp";
            DurableFile.WriteAllText(temporary, root?.ToJsonString(Indented) ?? "null");
            File.Move(temporary, file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            kept.Add($"{Path.GetFileName(file)}: {e.Message}");
        }
    }

    private static JsonNode? Rebase(JsonNode? node, string fromRoot, string toRoot, ref bool changed)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var (key, value) in members.ToArray())
                    if (Rebase(value, fromRoot, toRoot, ref changed) is var rebased && !ReferenceEquals(rebased, value))
                        members[key] = rebased;
                return members;
            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                    if (Rebase(items[i], fromRoot, toRoot, ref changed) is var rebased && !ReferenceEquals(rebased, items[i]))
                        items[i] = rebased;
                return items;
            case JsonValue value when value.TryGetValue<string>(out var text) && Rebased(text, fromRoot, toRoot) is { } path:
                changed = true;
                return JsonValue.Create(path);
            default:
                return node;
        }
    }

    // A path already under the new root is left alone, so a new root inside the old one isn't rebased twice.
    private static string? Rebased(string text, string fromRoot, string toRoot)
        => Under(text, fromRoot) && !Under(text, toRoot) ? toRoot + text[fromRoot.Length..] : null;

    // Painter reports its project with forward slashes, so either separator matches.
    private static bool Under(string text, string root)
        => text.Length >= root.Length
           && string.Compare(text[..root.Length].Replace('/', '\\'), root.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) == 0
           && (text.Length == root.Length || text[root.Length] is '\\' or '/');
}
