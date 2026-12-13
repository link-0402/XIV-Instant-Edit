using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using InstantEdit.Studio.Services.Check;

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
}

internal sealed class BackupJournal
{
    public int Version { get; set; } = 1;
    public List<BackupEntry> Entries { get; set; } = new();
}

/// <summary>What a restore put back, and the files it left alone because they changed since.</summary>
internal sealed record RestoreResult(int Restored, IReadOnlyList<string> Skipped);

/// <summary>
/// Backups of the files clean-up and repairs change, rewrite, move or delete. Each file's contents
/// before the change are copied into the cache folder's mod-backups folder under their SHA-256,
/// so the same contents are kept once; the journal of operations lives in the config folder, since
/// restoring needs it. A restore only puts a file back while it still holds what the operation left,
/// so a later change is never overwritten. Entries are forgotten after <see cref="Retention"/>.
/// Dalamud-free.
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
    private readonly string _journalPath;
    private BackupJournal _journal = new();

    // The cache folder that keeps the copies didn't open: the journal is read, never changed.
    private readonly bool _readOnly;

    public ModBackupStore(string configDirectory, bool readOnly = false)
    {
        _journalPath = Path.Combine(configDirectory, JournalName);
        _readOnly = readOnly;
    }

    /// <summary>The cache folder didn't open: operations and restores are refused.</summary>
    public bool ReadOnly => _readOnly;

    /// <summary>Why the journal couldn't be read, or empty. The unreadable file is set aside, not overwritten.</summary>
    public string LoadError { get; private set; } = string.Empty;

    public void Load()
    {
        lock (_lock)
        {
            LoadError = string.Empty;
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
                try { File.Move(_journalPath, aside); }
                catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException) { aside = _journalPath; }
                LoadError = $"Could not read the mod backup list ({e.Message}); it was saved as {Path.GetFileName(aside)}. Your backups are still in the cache.";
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
    public BackupOperation Begin(string modFolder, Guid modId, string label, string cacheRoot)
        => _readOnly ? throw new IOException(InstantEdit.Services.CacheFolderRules.UnavailableMessage) : new(this, new BackupEntry { ModFolder = Key(modFolder), ModId = modId, At = DateTime.UtcNow, Label = label }, modFolder, cacheRoot);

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
        if (entry is null)
            return new RestoreResult(0, Array.Empty<string>());

        var restored = 0;
        var skipped = new List<string>();
        // meta.json first: a file the operation created is only deleted once meta.json no longer points at it.
        HashSet<string>? referenced = null;
        foreach (var file in entry.Files.OrderBy(f => string.Equals(f.RelPath, Project.PenumbraModMeta.FileName, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            try
            {
                var path = ModPaths.Resolve(modFolder, file.RelPath);
                var moved = file.MovedTo is { } to ? ModPaths.Resolve(modFolder, to) : null;
                var current = moved is null ? HashOf(path) : HashOf(moved);
                if (overwriteChanged && (moved is null
                        ? string.Equals(current, file.ShaBefore, StringComparison.OrdinalIgnoreCase)
                        : !File.Exists(moved) && string.Equals(HashOf(path), file.ShaBefore, StringComparison.OrdinalIgnoreCase)))
                {
                    restored++;
                    continue;
                }
                var asLeft = overwriteChanged
                          || string.Equals(current, file.ShaAfter, StringComparison.OrdinalIgnoreCase)
                          || file.Pending && string.Equals(current, file.ShaBefore, StringComparison.OrdinalIgnoreCase);
                if (!asLeft || !overwriteChanged && moved is not null && File.Exists(path))
                {
                    skipped.Add(file.RelPath);
                    continue;
                }
                if (file.ShaBefore is { } before)
                {
                    var copy = Path.Combine(cacheRoot, FolderName, before);
                    if (!File.Exists(copy))
                    {
                        skipped.Add(file.RelPath);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temp = path + ".instant-edit-tmp";
                    File.Copy(copy, temp, overwrite: true);
                    File.Move(temp, path, overwrite: true);
                }
                else if (File.Exists(path))
                {
                    // The operation created it; one meta.json still points at (it changed since) stays.
                    referenced ??= ReferencedBy(modFolder);
                    if (referenced.Contains(Project.PathNormalizer.RelKey(file.RelPath)))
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                skipped.Add(file.RelPath);
            }
        }

        if (restored > 0)
        {
            lock (_lock)
            {
                entry.RestoredAt = DateTime.UtcNow;
                Save();
            }
            penumbra.Reload(Path.GetFileName(modFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            if (!fromHistory)
                Restored?.Invoke(entry);
        }
        return new RestoreResult(restored, skipped);
    }

    /// <summary>Raised after the Mod Browser's own restore put back any file of an operation (as it sets RestoredAt), outside the lock.</summary>
    public event Action<BackupEntry>? Restored;

    /// <summary>The files the mod's meta.json points at now, as comparison keys; none when it can't be read.</summary>
    private static HashSet<string> ReferencedBy(string modFolder)
    {
        try
        {
            return Project.PenumbraModMeta.Load(modFolder).ReferencedRelKeys();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException or InvalidDataException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Forgets operations older than <paramref name="retention"/> (default <see cref="Retention"/>) and deletes
    /// the copies nothing still listed needs, when they are older than that too. Nothing is deleted while the
    /// journal couldn't be read.
    /// </summary>
    public void Expire(DateTime now, string cacheRoot, TimeSpan? retention = null)
    {
        var keep = retention ?? Retention;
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
            if (!Directory.Exists(folder))
                return;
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

    /// <summary>Raised once an operation is saved in the journal, outside its lock.</summary>
    public event Action<BackupEntry>? Recorded;

    internal void Record(BackupEntry entry)
    {
        lock (_lock)
        {
            // A retry after a save that failed finds it listed already.
            if (!_journal.Entries.Contains(entry))
                _journal.Entries.Add(entry);
            Save();
        }
        Recorded?.Invoke(entry);
    }

    private void Save()
    {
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
            if (File.Exists(path) && new FileInfo(path).Length == content.LongLength)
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

    internal static string? HashOf(string path)
        => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;

    private static string Key(string folder) => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    [GeneratedRegex("^[0-9A-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Name();
}

/// <summary>
/// One operation's backups being taken: <see cref="Keep"/> each file before changing it, then
/// <see cref="Commit"/> once the change is done. Disposing it uncommitted records nothing.
/// </summary>
internal sealed class BackupOperation : IDisposable
{
    private readonly ModBackupStore _store;
    private readonly BackupEntry _entry;
    private readonly string _modFolder;
    private readonly string _cacheRoot;
    private readonly Dictionary<string, string> _written = new(StringComparer.OrdinalIgnoreCase);
    private bool _committed;

    internal BackupOperation(ModBackupStore store, BackupEntry entry, string modFolder, string cacheRoot)
    {
        _store     = store;
        _entry     = entry;
        _modFolder = modFolder;
        _cacheRoot = cacheRoot;
    }

    public BackupEntry Entry => _entry;

    /// <summary>Copies a file's current contents into the backups; throws <see cref="IOException"/> when they can't be stored.</summary>
    public void Keep(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        if (_entry.Files.Any(file => string.Equals(file.RelPath, normalized, StringComparison.OrdinalIgnoreCase)))
            return;
        var path = ModPaths.Resolve(_modFolder, normalized);
        string? sha = null;
        if (File.Exists(path))
        {
            try
            {
                sha = ModBackupStore.StoreCopy(_cacheRoot, File.ReadAllBytes(path));
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(ex.Message, ex);
            }
        }
        _entry.Files.Add(new BackupFile { RelPath = normalized, ShaBefore = sha });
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
        => _entry.Files.RemoveAll(file => string.Equals(file.RelPath, relPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>Notes that a kept file was moved, so a restore moves it back.</summary>
    public void Moved(string fromRel, string toRel)
    {
        Keep(fromRel);
        var file = _entry.Files.First(f => string.Equals(f.RelPath, fromRel.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        file.MovedTo = toRel.Replace('\\', '/');
    }

    /// <summary>Notes that a kept file was meant to be deleted but is left for pending clean-up.</summary>
    public void Pending(string relPath)
    {
        Keep(relPath);
        _entry.Files.First(f => string.Equals(f.RelPath, relPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)).Pending = true;
    }

    /// <summary>Notes the hash of what the operation wrote to a file, for <see cref="Commit"/> to record when it can't read the file.</summary>
    public void Wrote(string relPath, string sha) => _written[relPath.Replace('\\', '/')] = sha;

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
    public void Commit(bool recordHeld = false)
    {
        if (_committed || _entry.Files.Count == 0)
            return;
        foreach (var file in _entry.Files)
        {
            try
            {
                file.ShaAfter = file.Pending ? null : ModBackupStore.HashOf(ModPaths.Resolve(_modFolder, file.MovedTo ?? file.RelPath));
            }
            catch (Exception ex) when (recordHeld && ex is IOException or UnauthorizedAccessException)
            {
                file.ShaAfter = file.MovedTo is null ? _written.GetValueOrDefault(file.RelPath) : null;
            }
        }
        _store.Record(_entry);
        _committed = true;
    }

    public void Dispose() { }
}
