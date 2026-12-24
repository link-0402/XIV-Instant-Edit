using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Backups;

/// <summary>One file an operation changed: its contents before (null when it didn't exist) and after (null when it was deleted).</summary>
internal sealed class BackupFile
{
    public string RelPath { get; set; } = string.Empty;
    public string? ShaBefore { get; set; }
    public string? ShaAfter { get; set; }

    /// <summary>Where the operation moved the file, when it moved it.</summary>
    public string? MovedTo { get; set; }

    /// <summary>The operation deleted it, but something held it, so pending clean-up deletes it later: still there with its old contents counts as deleted.</summary>
    public bool Pending { get; set; }
}

/// <summary>One operation on one mod ("Applied 4 fixes", "Compressed 12 textures") and the files it changed.</summary>
internal sealed class BackupEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ModFolder { get; set; } = string.Empty;
    public Guid ModId { get; set; }
    public DateTime At { get; set; }
    public string Label { get; set; } = string.Empty;
    public List<BackupFile> Files { get; set; } = new();

    /// <summary>When it was restored, if it was.</summary>
    public DateTime? RestoredAt { get; set; }

    /// <summary>
    /// The options a removal moved up, on a mod that addresses them by position: old address to new (<see cref="OptionRef.Serialize"/>).
    /// What is set up for them moves back with a restore of meta.json. Null when none moved.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? MovedOptions { get; set; }

    /// <summary>A restore put meta.json back, but the set-ups in the mod folder couldn't follow: the next restore moves them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SetUpsOwed { get; set; }
}

internal sealed class BackupJournal
{
    public int Version { get; set; } = 1;
    public List<BackupEntry> Entries { get; set; } = new();
}

/// <summary>
/// What a restore put back, and the files it left alone because they changed since. <paramref name="SetUpsError"/>: why what is set
/// up for the options it moved back couldn't be saved at their addresses, or null. <paramref name="RecordError"/>: why the journal couldn't
/// be saved after the files went back, or null.
/// </summary>
internal sealed record RestoreResult(int Restored, IReadOnlyList<string> Skipped, string? SetUpsError = null, string? RecordError = null);

/// <summary>
/// Backups of the files clean-up and repairs change, rewrite, move or delete. Each file's contents
/// before the change are copied into the cache folder's mod-backups folder under their SHA-256,
/// so the same contents are kept once; the journal of operations lives in the config folder, since
/// restoring needs it. A restore only puts a file back while it still holds what the operation left,
/// so a later change is never overwritten. Entries are forgotten after <see cref="Retention"/>.
/// What a running operation kept is noted in the cache too (<see cref="OpenOperation"/>), so one a crash
/// cut off is listed at the next start (<see cref="RecoverInterrupted"/>). Dalamud-free.
/// </summary>
internal sealed partial class ModBackupStore
{
    public const string FolderName = "mod-backups";
    public const string JournalName = "ModBackups.json";

    /// <summary>How long the automatic cache clean-up keeps an operation's backups by default (Settings can keep them longer).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly Lock _lock = new();
    private static readonly Lock CopyLock = new();
    // Expire's look at the open operations' files would make a recovery take them for running ones. Taken before _lock, never inside it.
    private readonly Lock _openLock = new();
    private readonly string _journalPath;
    private BackupJournal _journal = new();

    // The cache folder that keeps the copies didn't open: the journal is read, never changed.
    private readonly bool _readOnly;

    // The unreadable journal couldn't be set aside either: this session's operations stay in memory, or a save would overwrite it.
    private bool _memoryOnly;

    public ModBackupStore(string configDirectory, bool readOnly = false)
    {
        _journalPath = Path.Combine(configDirectory, JournalName);
        _readOnly = readOnly;
    }

    /// <summary>The cache folder didn't open: operations and restores are refused.</summary>
    public bool ReadOnly => _readOnly;

    /// <summary>Why the journal couldn't be read, or empty. The unreadable file is set aside, or left as it is when it can't be; never overwritten.</summary>
    public string LoadError { get; private set; } = string.Empty;

    public void Load()
    {
        lock (_lock)
        {
            LoadError = string.Empty;
            _memoryOnly = false;
            _journal = new BackupJournal();
            if (!File.Exists(_journalPath))
                return;
            try
            {
                _journal = JsonSerializer.Deserialize<BackupJournal>(File.ReadAllText(_journalPath), JsonOptions) ?? new BackupJournal();
                _journal.Entries ??= new List<BackupEntry>();
                _journal.Entries.RemoveAll(entry => entry is null);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                var aside = $"{_journalPath}.unreadable-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)}";
                try
                {
                    File.Move(_journalPath, aside);
                    LoadError = $"Could not read the mod backup list ({e.Message}); it was saved as {Path.GetFileName(aside)}. Your backups are still in the cache.";
                }
                catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                {
                    _memoryOnly = true;
                    LoadError = $"Could not read the mod backup list ({e.Message}) or move it aside ({moveError.Message}), so this session's backups won't be saved in it.";
                }
                _journal = new BackupJournal();
            }
        }
    }

    /// <summary>The mod's id from its meta.json on disk (read on the worker, not from the open mod), or empty.</summary>
    public static Guid IdOf(string modFolder)
    {
        try
        {
            return Project.PenumbraModMeta.Load(modFolder).Identifier ?? Guid.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException or InvalidDataException)
        {
            return Guid.Empty;
        }
    }

    /// <summary>Starts an operation on a mod. Nothing is recorded until <see cref="BackupOperation.Commit"/>.</summary>
    public BackupOperation Begin(string modFolder, Guid modId, string label, string cacheRoot) => Begin(modFolder, modId, label, cacheRoot, changes: true);

    private BackupOperation Begin(string modFolder, Guid modId, string label, string cacheRoot, bool changes)
        => _readOnly ? throw new IOException(InstantEdit.Services.CacheFolderRules.UnavailableMessage) : new(this, new BackupEntry { ModFolder = Key(modFolder), ModId = modId, At = DateTime.UtcNow, Label = label }, modFolder, cacheRoot, changes);

    /// <summary>Every operation the journal keeps, as it is now.</summary>
    public IReadOnlyList<BackupEntry> All
    {
        get { lock (_lock) return _journal.Entries.ToArray(); }
    }

    /// <summary>
    /// A mod's operations, newest first. With <paramref name="modId"/>, also those made under a folder
    /// that no longer exists by the mod with that id: Penumbra renamed it. (A folder that still exists
    /// is another install, even when it shares the id.)
    /// </summary>
    public IReadOnlyList<BackupEntry> For(string modFolder, Guid modId = default)
    {
        var key = Key(modFolder);
        BackupEntry[] entries;
        lock (_lock)
            entries = _journal.Entries.ToArray();
        return entries.Where(entry => string.Equals(entry.ModFolder, key, StringComparison.OrdinalIgnoreCase)
                                   || modId != Guid.Empty && entry.ModId == modId && !Directory.Exists(entry.ModFolder))
            .OrderByDescending(entry => entry.At).ToArray();
    }

    /// <summary>
    /// Puts back every file of an operation that still holds what the operation left: rewritten files
    /// get their old contents, deleted ones come back, moved ones go back where they were. Files
    /// changed since are skipped and named. Penumbra reads the mod again when anything was put back.
    /// With <paramref name="overwriteChanged"/> (the save history's undo) a file changed since is put back too, and one already back as
    /// it was counts as put back. <see cref="Restored"/> is raised for the Mod Browser's own restore only, not <paramref name="fromHistory"/>.
    /// </summary>
    public RestoreResult Restore(Guid entryId, string modFolder, string cacheRoot, IModReloader penumbra, bool overwriteChanged = false, bool fromHistory = false)
    {
        if (_readOnly)
            throw new IOException(InstantEdit.Services.CacheFolderRules.UnavailableMessage);
        BackupEntry? entry;
        lock (_lock)
            entry = _journal.Entries.FirstOrDefault(e => e.Id == entryId);
        return entry is null ? new RestoreResult(0, Array.Empty<string>()) : Restore(entry, modFolder, cacheRoot, penumbra, overwriteChanged, fromHistory);
    }

    private RestoreResult Restore(BackupEntry entry, string modFolder, string cacheRoot, IModReloader penumbra, bool overwriteChanged, bool fromHistory)
    {
        var restored = 0;
        var metaBack = false;
        var skipped = new List<string>();
        // meta.json first: a file the operation created is only deleted once meta.json no longer points at it.
        var referenced = new Lazy<HashSet<string>?>(() => ReferencedBy(modFolder));
        foreach (var file in entry.Files.OrderBy(f => IsMeta(f) ? 0 : 1))
        {
            try
            {
                // One file's check and change at a time, so a save of the mod in between isn't written over. Never around
                // MoveSetUpsBack or the reload below: those can wait for a thread that wants the gate.
                lock (Project.ModFiles.Gate)
                {
                    var path = ModPaths.Resolve(modFolder, file.RelPath);
                    var moved = file.MovedTo is { } to ? ModPaths.Resolve(modFolder, to) : null;
                    bool Is(string? sha) => moved is null ? Holds(path, sha) : string.Equals(HashOf(moved), sha, StringComparison.OrdinalIgnoreCase);
                    if (overwriteChanged && (moved is null
                            ? Is(file.ShaBefore)
                            : !File.Exists(moved) && string.Equals(HashOf(path), file.ShaBefore, StringComparison.OrdinalIgnoreCase)))
                    {
                        metaBack |= entry.SetUpsOwed && IsMeta(file);
                        restored++;
                        continue;
                    }
                    var asLeft = overwriteChanged
                              || Is(file.ShaAfter)
                              || file.Pending && Is(file.ShaBefore);
                    if (!asLeft || !overwriteChanged && moved is not null && File.Exists(path))
                    {
                        skipped.Add(file.RelPath);
                        continue;
                    }
                    if (file.ShaBefore is { } before)
                    {
                        // Written from the bytes that were checked: a copy that is gone or damaged leaves the file as it is.
                        var copy = Path.Combine(cacheRoot, FolderName, before);
                        if (!File.Exists(copy) || File.ReadAllBytes(copy) is not { } content || !IsContentOf(content, before))
                        {
                            skipped.Add(file.RelPath);
                            continue;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        var temp = path + ".instant-edit-tmp";
                        File.WriteAllBytes(temp, content);
                        File.Move(temp, path, overwrite: true);
                        metaBack |= IsMeta(file);
                    }
                    else if (File.Exists(path))
                    {
                        // The operation created it; one meta.json still points at (it changed since), or may point at (it can't be read), stays.
                        if (referenced.Value is not { } used || used.Contains(Project.PathNormalizer.RelKey(file.RelPath)))
                        {
                            skipped.Add(file.RelPath);
                            continue;
                        }
                        File.Delete(path);
                    }
                    if (moved is not null && File.Exists(moved))
                        File.Delete(moved);
                    restored++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                skipped.Add(file.RelPath);
            }
        }

        var setUpsError = metaBack ? MoveSetUpsBack(entry, modFolder) : null;
        string? recordError = null;
        if (restored > 0)
        {
            lock (_lock)
            {
                entry.RestoredAt = DateTime.UtcNow;
                // The files are back: Penumbra and the history hear of it whether or not the journal can be saved.
                try { Save(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { recordError = ex.Message; }
            }
            penumbra.Reload(Path.GetFileName(modFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            if (!fromHistory)
                Restored?.Invoke(entry);
        }
        return new RestoreResult(restored, skipped, setUpsError, recordError);

        static bool IsMeta(BackupFile file) => string.Equals(file.RelPath, Project.PenumbraModMeta.FileName, StringComparison.OrdinalIgnoreCase);
    }

    // ── Redo ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Raised after an undo that <see cref="KeepForRedo"/> kept the files of: the operation undone, and what puts it back
    /// (<see cref="Redo"/>). Kept by whoever listens, never in the journal.
    /// </summary>
    public event Action<BackupEntry, BackupEntry>? Undone;

    /// <summary>
    /// Keeps the files of an operation as they are before it is undone, for a redo; null when they can't be kept (the undo goes on
    /// without one). Dispose it uncommitted when the undo fails, or hand it to <see cref="NoteUndone"/>.
    /// </summary>
    public BackupOperation? KeepForRedo(BackupEntry undoing, string modFolder, string cacheRoot)
    {
        try
        {
            var kept = Begin(modFolder, undoing.ModId, undoing.Label, cacheRoot, changes: false);
            foreach (var file in undoing.Files)
            {
                kept.Keep(file.RelPath);
                if (file.MovedTo is { } to)
                    kept.Keep(to);
            }
            // The options go back to their old addresses with the undo, and to the new ones with a restore of what is kept here.
            kept.Entry.MovedOptions = undoing.MovedOptions?.ToDictionary(p => p.Value, p => p.Key);
            return kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void NoteUndone(BackupEntry undone, BackupOperation? kept)
    {
        if (kept?.Seal() is { } redo)
            Undone?.Invoke(undone, redo);
    }

    /// <summary>
    /// Does an undone operation again from what <see cref="KeepForRedo"/> kept, as an operation of its own, so it can be undone again.
    /// Refused as a whole when a file is no longer as the undo left it.
    /// </summary>
    public RestoreResult Redo(BackupEntry redo, string modFolder, string cacheRoot, IModReloader penumbra)
    {
        foreach (var file in redo.Files)
        {
            if (!Holds(ModPaths.Resolve(modFolder, file.RelPath), file.ShaAfter))
                throw new IOException($"{Path.GetFileName(file.RelPath)} changed since, so this can't be redone.");
            if (file.ShaBefore is { } kept && !File.Exists(Path.Combine(cacheRoot, FolderName, kept)))
                throw new IOException($"The copy of {Path.GetFileName(file.RelPath)} is gone, so this can't be redone.");
        }
        using var operation = Begin(modFolder, redo.ModId, redo.Label, cacheRoot);
        foreach (var file in redo.Files)
            operation.Keep(file.RelPath);
        var result = Restore(redo, modFolder, cacheRoot, penumbra, overwriteChanged: false, fromHistory: true);
        operation.Entry.MovedOptions = redo.MovedOptions?.ToDictionary(p => p.Value, p => p.Key);
        if (result.Restored > 0 && operation.CommitDone() is { } unrecorded)
            result = result with { RecordError = unrecorded.Message };
        return result;
    }

    // What each meta.json an operation left holds apart from its time stamp, and the hashes it had, the last one noted last. For this session only.
    private readonly Dictionary<string, List<string>> _metaStates = new(StringComparer.Ordinal);

    internal void NoteMeta(string path, string sha)
    {
        if (MetaState(path) is { } state)
            lock (_lock)
            {
                if (!_metaStates.TryGetValue(state, out var noted))
                    _metaStates[state] = noted = [];
                noted.Remove(sha);
                noted.Add(sha);
            }
    }

    /// <summary>
    /// A file's hash; for a meta.json that says what an operation left it saying, that operation's: set-ups changed and changed back
    /// write it again with another time stamp and order, which is no change to undo over. One still as an operation wrote it keeps its own.
    /// </summary>
    public string? HashAs(string path)
        => HashOf(path) is { } own && NotedHashes(path) is { Length: > 0 } noted && !noted.Contains(own) ? noted[^1] : HashOf(path);

    /// <summary>Whether a file has the hash, or is a meta.json saying what an operation left it saying with that hash (see <see cref="HashAs"/>).</summary>
    private bool Holds(string path, string? sha)
        => string.Equals(HashOf(path), sha, StringComparison.OrdinalIgnoreCase) || sha != null && NotedHashes(path).Contains(sha, StringComparer.OrdinalIgnoreCase);

    private string[] NotedHashes(string path)
    {
        if (string.Equals(Path.GetFileName(path), Project.PenumbraModMeta.FileName, StringComparison.OrdinalIgnoreCase) && MetaState(path) is { } state)
            lock (_lock)
                if (_metaStates.TryGetValue(state, out var noted))
                    return noted.ToArray();
        return [];
    }

    private static string? MetaState(string path)
    {
        try
        {
            var root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
            root.Remove("LastWrite");
            return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Sorted(root).ToString(Newtonsoft.Json.Formatting.None))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            return null;
        }

        static Newtonsoft.Json.Linq.JToken Sorted(Newtonsoft.Json.Linq.JToken token) => token switch
        {
            Newtonsoft.Json.Linq.JObject o => new Newtonsoft.Json.Linq.JObject(o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new Newtonsoft.Json.Linq.JProperty(p.Name, Sorted(p.Value)))),
            Newtonsoft.Json.Linq.JArray a => new Newtonsoft.Json.Linq.JArray(a.Select(Sorted)),
            _ => token,
        };
    }

    /// <summary>
    /// The first file of an operation a restore would need the kept copy of while that copy no longer holds what was put in it, or null.
    /// One that is gone is <see cref="Restore"/>'s to skip.
    /// </summary>
    public static BackupFile? DamagedCopy(BackupEntry entry, string modFolder, string cacheRoot)
    {
        static bool Holds(string path, string sha) => string.Equals(HashOf(path), sha, StringComparison.OrdinalIgnoreCase);
        return entry.Files.FirstOrDefault(file => file.ShaBefore is { } before && Path.Combine(cacheRoot, FolderName, before) is var copy
            && File.Exists(copy) && !Holds(copy, before) && !Holds(ModPaths.Resolve(modFolder, file.RelPath), before));
    }

    /// <summary>
    /// Moves the set-ups of the mod in a folder with its options (old address to new) when an editor has it open, after reading the
    /// restored meta.json: whether one has, and why they couldn't be saved (the editor keeps them then). Set by the host.
    /// </summary>
    public Func<string, IReadOnlyDictionary<OptionRef, OptionRef>, (bool Open, string? Error)>? MoveInOpenMod { get; set; }

    /// <summary>
    /// After meta.json was put back: what is set up for the options the operation moved (<see cref="BackupEntry.MovedOptions"/>) follows
    /// them to their old addresses, in the open editor or in the mod folder. Returns why it couldn't be saved, or null.
    /// </summary>
    private string? MoveSetUpsBack(BackupEntry entry, string modFolder)
    {
        if (entry.MovedOptions is not { Count: > 0 } moved)
            return null;
        var back = moved.ToDictionary(p => OptionRef.Parse(p.Value), p => OptionRef.Parse(p.Key));
        try
        {
            var (open, error) = MoveInOpenMod?.Invoke(modFolder, back) ?? (false, null);
            if (!open)
                StudioProjectStore.Readdress(modFolder, back);
            entry.SetUpsOwed = false;
            return error;
        }
        catch (Exception ex)
        {
            entry.SetUpsOwed = true;
            return ex.Message;
        }
    }

    /// <summary>Raised after the Mod Browser's own restore put back any file of an operation (as it sets RestoredAt), outside the lock.</summary>
    public event Action<BackupEntry>? Restored;

    /// <summary>The files the mod's meta.json points at now, as comparison keys, or null when it can't be read.</summary>
    private static HashSet<string>? ReferencedBy(string modFolder)
    {
        try
        {
            return Project.PenumbraModMeta.Load(modFolder).ReferencedRelKeys();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists the operations a crash or an unload cut off, as "&lt;label&gt; (stopped part-way)", so they are undone as any other: each with
    /// the files that no longer hold what they held before it, dated now so it is kept its full time. One that changed nothing is dropped,
    /// one another client still runs is left alone, and one whose mod folder is gone waits for it as long as <paramref name="retention"/>.
    /// The temporary files of the writes cut off are deleted. Returns what it listed. Call it off the framework thread, before
    /// <see cref="Expire"/> and after <see cref="Recorded"/> has its listeners.
    /// </summary>
    public IReadOnlyList<BackupEntry> RecoverInterrupted(DateTime now, string cacheRoot, TimeSpan? retention = null)
    {
        var recovered = new List<BackupEntry>();
        if (_readOnly || _memoryOnly)
            return recovered;
        // The newest first: what it kept tells what the older ones left behind.
        lock (_openLock)
            foreach (var path in OpenOperation.Files(cacheRoot).Reverse())
            {
                try
                {
                    // Refused while its operation runs, here or in another client.
                    using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        // One that is listed was cut off right after it was saved.
                        if (OpenOperation.Read(held) is { } entry && All.All(listed => listed.Id != entry.Id))
                        {
                            if (!Directory.Exists(entry.ModFolder))
                            {
                                if (now - entry.At <= (retention ?? Retention))
                                    continue;
                            }
                            else if (DropUnchanged(entry))
                            {
                                var operation = new BackupOperation(this, entry, entry.ModFolder, cacheRoot, changes: false);
                                foreach (var file in entry.Files)
                                    if (LaterKept(entry, file.MovedTo ?? file.RelPath) is { } since)
                                        operation.LeftAs(file.RelPath, since.ShaBefore);
                                entry.Label = $"{entry.Label} (stopped part-way)";
                                entry.At = now;
                                now = now.AddTicks(-1);   // the older ones are listed under it
                                if (operation.CommitDone() is not null)
                                    continue;   // not saved in the list: the next start tries again
                                recovered.Add(entry);
                            }
                        }
                        held.SetLength(0);
                    }
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        return recovered;
    }

    /// <summary>The file as the first operation begun after <paramref name="entry"/> found it, or null when none kept it.</summary>
    private BackupFile? LaterKept(BackupEntry entry, string relPath)
        => All.Where(listed => listed.At > entry.At && string.Equals(listed.ModFolder, entry.ModFolder, StringComparison.OrdinalIgnoreCase)).OrderBy(listed => listed.At)
            .Select(listed => listed.Files.FirstOrDefault(file => string.Equals(file.RelPath, relPath, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(file => file is not null);

    /// <summary>
    /// Takes the files an operation cut off didn't get to change out of it, and deletes their half-written temporary files; false when none
    /// is left. A pending one stays: pending clean-up may still delete it.
    /// </summary>
    private bool DropUnchanged(BackupEntry entry)
    {
        // An operation begun later that found a file as this one did: what changed the file since wasn't this one.
        var later = All.Where(listed => listed.At > entry.At && string.Equals(listed.ModFolder, entry.ModFolder, StringComparison.OrdinalIgnoreCase))
            .SelectMany(listed => listed.Files).Select(file => (file.RelPath.ToUpperInvariant(), file.ShaBefore)).ToHashSet();
        entry.Files.RemoveAll(file =>
        {
            try
            {
                var path = ModPaths.Resolve(entry.ModFolder, file.RelPath);
                // A save that runs now writes through the same temporary name.
                lock (Project.ModFiles.Gate)
                {
                    DeleteTemp(path + Project.PenumbraModMeta.TempSuffix);
                    return later.Contains((file.RelPath.ToUpperInvariant(), file.ShaBefore))
                        || !file.Pending && (file.MovedTo is null || !File.Exists(ModPaths.Resolve(entry.ModFolder, file.MovedTo)))
                        && string.Equals(HashOf(path), file.ShaBefore, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (ArgumentException) { return true; }   // never a path of the mod
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }   // can't be told, so it stays listed
        });
        return entry.Files.Count > 0;

        static void DeleteTemp(string temp)
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Forgets operations older than <paramref name="retention"/> (default <see cref="Retention"/>) and deletes
    /// the copies nothing still listed or running needs, when they are older than that too. Nothing is deleted while the
    /// journal couldn't be read.
    /// </summary>
    public void Expire(DateTime now, string cacheRoot, TimeSpan? retention = null)
    {
        var keep = retention ?? Retention;
        IReadOnlyList<string>? running;
        lock (_openLock)
            running = OpenOperation.CopiesNeeded(cacheRoot);
        lock (_lock)
        {
            if (LoadError.Length > 0 || _readOnly)
                return;
            var removed = _journal.Entries.RemoveAll(entry => now - entry.At > keep);
            if (removed > 0)
                Save();

            var needed = _journal.Entries.SelectMany(entry => entry.Files).Select(file => file.ShaBefore).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var folder = Path.Combine(cacheRoot, FolderName);
            if (running is null || !Directory.Exists(folder))
                return;
            needed.UnionWith(running);
            foreach (var copy in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileName(copy);
                if (!Sha256Name().IsMatch(name) || needed.Contains(name))
                    continue;
                try
                {
                    if (now - File.GetLastWriteTimeUtc(copy) > keep)
                        File.Delete(copy);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>What the user is told when a change is in the mod but the journal couldn't be saved (<see cref="BackupOperation.CommitDone"/>).</summary>
    public const string NotSaved = "The backup list couldn't be saved, so this can only be undone in this session.";

    /// <summary>Raised once an operation is saved in the journal (or is in the mod and couldn't be, see <see cref="Record"/>), outside its lock.</summary>
    public event Action<BackupEntry>? Recorded;

    /// <summary>
    /// Lists an operation and saves the journal. With <paramref name="done"/> the change is in the mod whatever happens here: a journal
    /// that can't be saved still leaves it listed for this session and told about, and is returned rather than thrown.
    /// </summary>
    internal Exception? Record(BackupEntry entry, bool done = false)
    {
        Exception? failure = null;
        lock (_lock)
        {
            // A retry after a save that failed finds it listed already.
            if (!_journal.Entries.Contains(entry))
                _journal.Entries.Add(entry);
            try { Save(); }
            catch (Exception ex) when (done && ex is IOException or UnauthorizedAccessException) { failure = ex; }
            if (done && _memoryOnly)
                failure = new IOException(LoadError);
        }
        Recorded?.Invoke(entry);
        return failure;
    }

    private void Save()
    {
        if (_memoryOnly)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        var temp = _journalPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_journal, JsonOptions));
        File.Move(temp, _journalPath, overwrite: true);
    }

    /// <summary>Copies a file's contents into the cache folder's backup folder under their hash; returns the hash.</summary>
    internal static string StoreCopy(string cacheRoot, byte[] content)
    {
        var sha = Convert.ToHexString(SHA256.HashData(content));
        var folder = Path.Combine(cacheRoot, FolderName);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, sha);
        // Operations on two mods can store the same contents at once, and Windows refuses a move over a file being replaced.
        lock (CopyLock)
        {
            // The length first, so only a copy about to be reused is hashed; a damaged one is written again.
            if (File.Exists(path) && new FileInfo(path).Length == content.LongLength && IsContentOf(File.ReadAllBytes(path), sha))
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return sha;
            }
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, content);
            File.Move(temp, path, overwrite: true);
            return sha;
        }
    }

    private static bool IsContentOf(byte[] content, string sha)
        => string.Equals(Convert.ToHexString(SHA256.HashData(content)), sha, StringComparison.OrdinalIgnoreCase);

    internal static string? HashOf(string path)
        => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;

    private static string Key(string folder) => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    [GeneratedRegex("^[0-9A-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Name();
}

/// <summary>
/// One operation's backups being taken: <see cref="Keep"/> each file before changing it, then
/// <see cref="Commit"/> once the change is done. Disposing it uncommitted records nothing. What it keeps is
/// noted in the cache until then (<see cref="OpenOperation"/>), for a crash in between.
/// </summary>
internal sealed class BackupOperation : IDisposable
{
    private readonly ModBackupStore _store;
    private readonly BackupEntry _entry;
    private readonly string _modFolder;
    private readonly string _cacheRoot;
    private readonly Dictionary<string, string> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _leftAs = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _changes;
    private OpenOperation? _open;
    private bool _committed;

    /// <param name="changes">Files are changed while it runs, so a crash would leave some to undo.</param>
    internal BackupOperation(ModBackupStore store, BackupEntry entry, string modFolder, string cacheRoot, bool changes)
    {
        _store     = store;
        _entry     = entry;
        _modFolder = modFolder;
        _cacheRoot = cacheRoot;
        _changes   = changes;
    }

    public BackupEntry Entry => _entry;

    /// <summary>Copies a file's current contents into the backups; throws <see cref="IOException"/> when they can't be stored.</summary>
    public void Keep(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        if (_entry.Files.Any(file => string.Equals(file.RelPath, normalized, StringComparison.OrdinalIgnoreCase)))
            return;
        var path = ModPaths.Resolve(_modFolder, normalized);
        var file = new BackupFile { RelPath = normalized };
        try
        {
            if (File.Exists(path))
                file.ShaBefore = ModBackupStore.StoreCopy(_cacheRoot, File.ReadAllBytes(path));
            if (_changes)
                (_open ??= OpenOperation.Create(_cacheRoot, _entry)).Write(new OpenOperation.Line(file));
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
        _entry.Files.Add(file);
    }

    /// <summary>Notes a change of the file list for a crash. The files may be changed already, so one that can't be written stops nothing.</summary>
    private void Note(OpenOperation.Line line)
    {
        try { _open?.Write(line); }
        catch (IOException) { }
    }

    private void Close()
    {
        _open?.Dispose();
        _open = null;
    }

    /// <summary>Where the copy <see cref="Keep"/> took of a file is; throws when it took none (the file wasn't there).</summary>
    public string KeptPath(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        var file = _entry.Files.FirstOrDefault(f => string.Equals(f.RelPath, normalized, StringComparison.OrdinalIgnoreCase));
        return file?.ShaBefore is { } sha
            ? Path.Combine(_cacheRoot, ModBackupStore.FolderName, sha)
            : throw new InvalidOperationException($"No backup found for {Path.GetFileName(normalized)}.");
    }

    /// <summary>
    /// Keeps meta.json before it is written, and for a mod in Penumbra's old layout its split files and
    /// the names they are set aside under, so a restore brings the old layout back as it was.
    /// </summary>
    public void KeepMeta()
    {
        Keep(Project.PenumbraModMeta.FileName);
        foreach (var file in MetaFiles.LegacyFiles(_modFolder))
        {
            Keep(file);
            Keep(file + Project.PenumbraModMeta.BackupSuffix);
        }
    }

    /// <summary>Takes a kept file back out of the operation: it was left as it was after all.</summary>
    public void Forget(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        if (_entry.Files.RemoveAll(file => string.Equals(file.RelPath, normalized, StringComparison.OrdinalIgnoreCase)) > 0)
            Note(new OpenOperation.Line(null, normalized));
    }

    /// <summary>Notes that a kept file was moved, so a restore moves it back.</summary>
    public void Moved(string fromRel, string toRel)
    {
        Keep(fromRel);
        var file = _entry.Files.First(f => string.Equals(f.RelPath, fromRel.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        file.MovedTo = toRel.Replace('\\', '/');
        Note(new OpenOperation.Line(file));
    }

    /// <summary>Notes the options that changed address with the operation (old address to new), so a restore moves their set-ups back.</summary>
    public void OptionsMoved(IReadOnlyDictionary<OptionRef, OptionRef> moved)
        => _entry.MovedOptions = moved.Count == 0 ? null : moved.ToDictionary(p => p.Key.Serialize(), p => p.Value.Serialize());

    /// <summary>Notes that a kept file was meant to be deleted but is left for pending clean-up.</summary>
    public void Pending(string relPath)
    {
        Keep(relPath);
        var file = _entry.Files.First(f => string.Equals(f.RelPath, relPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        file.Pending = true;
        Note(new OpenOperation.Line(file));
    }

    /// <summary>Notes the hash of what the operation wrote to a file, for <see cref="Commit"/> to record when it can't read the file.</summary>
    public void Wrote(string relPath, string sha) => _written[relPath.Replace('\\', '/')] = sha;

    /// <summary>Notes what the operation left a kept file as (null: gone), where something else changed it since; a restore then leaves it alone.</summary>
    internal void LeftAs(string relPath, string? sha) => _leftAs[relPath] = sha;

    /// <summary>Runs work this operation belongs to; when it fails the operation ends uncommitted, as nobody is left to end it.</summary>
    public T OrEnd<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Notes that the operation put a kept file's old contents back.</summary>
    public void WroteKept(string relPath)
    {
        if (_entry.Files.FirstOrDefault(f => string.Equals(f.RelPath, relPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))?.ShaBefore is { } sha)
            Wrote(relPath, sha);
    }

    /// <summary>
    /// Records what each kept file holds now (a pending one as deleted), and saves the operation in the journal. With
    /// <paramref name="recordHeld"/> a file another program holds is recorded as holding what the operation wrote there
    /// (<see cref="Wrote"/>), or without its contents when it didn't write it: a restore leaves that one alone while it is
    /// there (it may no longer hold what the operation left) and names it, and puts the rest back.
    /// </summary>
    public void Commit(bool recordHeld = false) => Commit(recordHeld, done: false);

    /// <summary>
    /// <see cref="Commit(bool)"/> for a change that is in the mod and stays there: a file another program holds is recorded as recordHeld
    /// does, and a journal that can't be saved still lists the operation for this session and raises <see cref="ModBackupStore.Recorded"/>.
    /// Returns why it couldn't be saved then, for the caller to pass on (<see cref="ModBackupStore.NotSaved"/>), else null.
    /// </summary>
    public Exception? CommitDone() => Commit(recordHeld: true, done: true);

    private Exception? Commit(bool recordHeld, bool done)
    {
        if (_committed)
            return null;
        if (_entry.Files.Count == 0)
        {
            Close();
            return null;
        }
        NoteAfter(recordHeld);
        var failure = _store.Record(_entry, done);
        _committed = true;
        Close();
        return failure;
    }

    /// <summary>Records what each kept file holds now, but lists the operation nowhere: the caller keeps it (a redo). Null when a file can't be read.</summary>
    internal BackupEntry? Seal()
    {
        try
        {
            NoteAfter(recordHeld: false);
            return _entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void NoteAfter(bool recordHeld)
    {
        foreach (var file in _entry.Files)
        {
            if (!file.Pending && _leftAs.TryGetValue(file.RelPath, out var left))
            {
                file.ShaAfter = left;
                continue;
            }
            try
            {
                var path = ModPaths.Resolve(_modFolder, file.MovedTo ?? file.RelPath);
                file.ShaAfter = file.Pending ? null : ModBackupStore.HashOf(path);
                if (file.ShaAfter is { } sha && file.RelPath == Project.PenumbraModMeta.FileName)
                    _store.NoteMeta(path, sha);
            }
            catch (Exception ex) when (recordHeld && ex is IOException or UnauthorizedAccessException)
            {
                file.ShaAfter = file.MovedTo is null ? _written.GetValueOrDefault(file.RelPath) : null;
            }
        }
    }

    public void Dispose() => Close();
}
