using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services;

public sealed record ManagedBackupTarget(string Id, string Directory);

/// <summary> One kept backup of a mod file: its target, its file name in the store, and when it was made. </summary>
public sealed record ManagedBackup(string TargetId, string Name, DateTimeOffset Created);

/// <summary>Plugin-owned backup history, isolated from Penumbra mod folders.</summary>
public sealed partial class ModelBackupStore
{
    /// <summary>How long backups are kept unless the store is given the Settings value.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private readonly string _root;
    private readonly Func<TimeSpan>? _retention;
    // Why backups are refused; null for a store that has a folder.
    private readonly string? _unavailable;
    // A clean-up walks every target's folder, so making a backup runs one at most this often.
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    // When the next one is due (Environment.TickCount64); backups are made on several threads.
    private long _nextCleanup;

    public ModelBackupStore(string configDirectory, Func<TimeSpan>? retention = null)
    {
        _retention = retention;
        _root = Path.Combine(Path.GetFullPath(configDirectory), "Backups");
        Directory.CreateDirectory(_root);
        Cleanup();
    }

    private ModelBackupStore(string reason)
    {
        _root = string.Empty;
        _unavailable = reason;
    }

    /// <summary>
    /// A store with no folder, for when the cache folder doesn't open: backups and restores throw
    /// <see cref="IOException"/> with <paramref name="reason"/>, as does clearing, nothing is listed, and targets are still described
    /// (with no folder).
    /// </summary>
    public static ModelBackupStore Unavailable(string reason) => new(reason);

    /// <summary>Why backups are refused; null for a store that has a folder.</summary>
    public string? UnavailableReason => _unavailable;

    /// <summary>How long backups are kept: the days set in Settings, or <see cref="Retention"/>.</summary>
    public TimeSpan CurrentRetention => _retention?.Invoke() ?? Retention;

    public int RetentionDays => (int)Math.Round(CurrentRetention.TotalDays);

    public ManagedBackupTarget Describe(string modDirectory, string targetRelativePath)
    {
        // An expression's timeline (.tmb) is backed up when it is edited in place, and so is a mod's
        // sound (.scd) a timeline save writes over.
        if (!ModPaths.IsSafeModName(modDirectory) ||
            !(ModPaths.IsSafeRelativeModelPath(targetRelativePath) ||
              ModPaths.IsSafeGameResourcePath(targetRelativePath, ".tex", ".mtrl", ".pap", ".tmb", ".scd")))
            throw new ArgumentException("The backup target is invalid.");
        var key = $"{modDirectory.Trim().ToLowerInvariant()}\n{targetRelativePath.Replace('\\', '/').Trim().ToLowerInvariant()}";
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return new ManagedBackupTarget(id, _unavailable is null ? Path.Combine(_root, id) : string.Empty);
    }

    public string Create(string targetFile, string modDirectory, string targetRelativePath)
    {
        if (_unavailable is not null)
            throw new IOException(_unavailable);
        var target = Describe(modDirectory, targetRelativePath);
        targetFile = Path.GetFullPath(targetFile);
        if (!File.Exists(targetFile))
            throw new FileNotFoundException("The file to back up no longer exists.", targetFile);
        Directory.CreateDirectory(target.Directory);
        var original = Path.GetFileName(targetFile);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{original}.{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss.ffffff'Z'}.bak");
            var path = Path.Combine(target.Directory, name);
            try
            {
                File.Copy(targetFile, path, false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Retry if two backups landed on the same timestamp.
                continue;
            }
            CleanupIfDue();
            return path;
        }
        throw new IOException("Could not create a unique backup file name.");
    }

    /// <summary>
    /// The hair EST entries that belong with a model backup, kept beside it as
    /// <c>&lt;backup&gt;.est.json</c>. Restoring the backup puts them back.
    /// </summary>
    public void WriteEstState(string backupPath, System.Text.Json.Nodes.JsonObject state)
        => WriteSidecar(SidecarPath(backupPath, EstStateSuffix), state);

    public System.Text.Json.Nodes.JsonObject? ReadEstState(string backupPath)
        => ReadSidecar(SidecarPath(backupPath, EstStateSuffix));

    /// <summary>
    /// What a race export changed in its mod's options, kept beside the backup taken of the imported
    /// model before it as <c>&lt;backup&gt;.race.json</c>. Restoring the backup undoes those changes too.
    /// </summary>
    public void WriteRaceState(string backupPath, System.Text.Json.Nodes.JsonObject state)
        => WriteSidecar(SidecarPath(backupPath, RaceStateSuffix), state);

    public System.Text.Json.Nodes.JsonObject? ReadRaceState(string backupPath)
        => ReadSidecar(SidecarPath(backupPath, RaceStateSuffix));

    /// <summary>
    /// The hair skeleton keys and files that belong with a model backup, kept beside it as
    /// <c>&lt;backup&gt;.hairskel.json</c>. Restoring the backup puts them back.
    /// </summary>
    public void WriteHairSkeletonState(string backupPath, System.Text.Json.Nodes.JsonObject state)
        => WriteSidecar(SidecarPath(backupPath, HairSkeletonStateSuffix), state);

    public System.Text.Json.Nodes.JsonObject? ReadHairSkeletonState(string backupPath)
        => ReadSidecar(SidecarPath(backupPath, HairSkeletonStateSuffix));

    /// <summary>
    /// When the backups a restore put back were made, kept beside the backup the restore took of the file it replaced as
    /// <c>&lt;backup&gt;.restored.json</c>, so the next undo goes on to the save before them.
    /// </summary>
    public void WriteRestoredFrom(string backupPath, DateTimeOffset restored)
        => WriteSidecar(SidecarPath(backupPath, RestoredFromSuffix), new System.Text.Json.Nodes.JsonObject { ["restored"] = restored.ToString("O", CultureInfo.InvariantCulture) });

    public DateTimeOffset? ReadRestoredFrom(string backupPath)
        => ReadSidecar(SidecarPath(backupPath, RestoredFromSuffix))?["restored"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text)
           && DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var restored)
            ? restored
            : null;

    private static void WriteSidecar(string path, System.Text.Json.Nodes.JsonObject state)
    {
        var temporary = path + ".tmp";
        try
        {
            DurableFile.WriteAllText(temporary, state.ToJsonString());
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static System.Text.Json.Nodes.JsonObject? ReadSidecar(string path)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return null;
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private string SidecarPath(string backupPath, string suffix)
    {
        if (_unavailable is not null)
            throw new IOException(_unavailable);
        var full = Path.GetFullPath(backupPath);
        if (!PathRules.IsPathWithin(full, _root) || !BackupNameRegex().IsMatch(Path.GetFileName(full)))
            throw new ArgumentException("The backup path is invalid.");
        return full + suffix;
    }

    private const string EstStateSuffix = ".est.json";
    private const string RaceStateSuffix = ".race.json";
    private const string HairSkeletonStateSuffix = ".hairskel.json";
    private const string RestoredFromSuffix = ".restored.json";
    private static readonly string[] SidecarSuffixes = [EstStateSuffix, RaceStateSuffix, HairSkeletonStateSuffix, RestoredFromSuffix];

    // A backup's EST, race, hair skeleton and restore states go with it: once the .bak is gone (expired, cleared, or removed by the add-on) so are they.
    private static void DeleteOrphanedEstStates(string directory)
    {
        foreach (var suffix in SidecarSuffixes)
            foreach (var path in Directory.EnumerateFiles(directory, "*" + suffix, SearchOption.TopDirectoryOnly))
            {
                var backup = path[..^suffix.Length];
                if (BackupNameRegex().IsMatch(Path.GetFileName(backup)) && !File.Exists(backup))
                    TryDelete(() => File.Delete(path));
            }
    }

    // A locked (indexer, antivirus) or read-only file is left for a later cleanup instead of failing the save or the plugin's load.
    private static void TryDelete(Action delete)
    {
        try { delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary> The backups kept of a mod file, newest first; none when the target isn't one the store backs up. </summary>
    public IReadOnlyList<ManagedBackup> List(string modDirectory, string targetRelativePath)
    {
        ManagedBackupTarget target;
        try { target = Describe(modDirectory, targetRelativePath); }
        catch (ArgumentException) { return []; }
        if (_unavailable is not null || !Directory.Exists(target.Directory) || (File.GetAttributes(target.Directory) & FileAttributes.ReparsePoint) != 0)
            return [];
        var backups = new List<ManagedBackup>();
        foreach (var path in Directory.EnumerateFiles(target.Directory, "*.bak", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            var match = BackupNameRegex().Match(name);
            if (match.Success && DateTimeOffset.TryParseExact(match.Groups["stamp"].Value, "yyyyMMdd'T'HHmmss.ffffff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var created))
                backups.Add(new ManagedBackup(target.Id, name, created));
        }
        return backups.OrderByDescending(b => b.Created).ToList();
    }

    public string Resolve(string targetId, string backupName)
    {
        if (!TargetIdRegex().IsMatch(targetId) || !BackupNameRegex().IsMatch(backupName) ||
            !string.Equals(Path.GetFileName(backupName), backupName, StringComparison.Ordinal))
            throw new ArgumentException("The backup ID or file name is invalid.");
        // A FileNotFoundException, as for a backup that is gone, so callers that skip a missing backup skip this too.
        if (_unavailable is not null)
            throw new FileNotFoundException(_unavailable, backupName);
        var directory = Path.Combine(_root, targetId);
        var path = Path.GetFullPath(Path.Combine(directory, backupName));
        if (!PathRules.IsPathWithin(path, directory) || !File.Exists(path))
            throw new FileNotFoundException("The backup no longer exists.", backupName);
        return path;
    }

    /// <summary>
    /// The names a mod's backups are kept under: its folder's, and before it the one it was imported under when Penumbra renamed the folder
    /// since, unless another folder has that name by now.
    /// </summary>
    internal static IReadOnlyList<string> NamesOf(string importedAs, string directory, string modFolder)
    {
        if (string.Equals(importedAs.Trim(), directory.Trim(), StringComparison.OrdinalIgnoreCase))
            return [directory];
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder))) ?? string.Empty;
        return Directory.Exists(Path.Combine(parent, importedAs)) ? [directory] : [importedAs, directory];
    }

    /// <summary>
    /// Gives each of a mod's <paramref name="names"/> (see <see cref="NamesOf"/>) the backups of a file that only another one has, with what
    /// belongs to them: an import from before the folder was renamed lists the ones under the old name, everything newer the new one's. A
    /// backup that can't be copied is left for the next time.
    /// </summary>
    public void Share(IReadOnlyList<string> names, string targetRelativePath)
    {
        if (_unavailable is not null || names.Count < 2)
            return;
        try
        {
            var directories = names.Select(name => Describe(name, targetRelativePath).Directory).ToList();
            foreach (var from in directories)
                foreach (var to in directories.Where(to => to != from))
                    CopyMissing(from, to);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { }
    }

    private static void CopyMissing(string from, string to)
    {
        if (!Directory.Exists(from) || (File.GetAttributes(from) & FileAttributes.ReparsePoint) != 0 ||
            (Directory.Exists(to) && (File.GetAttributes(to) & FileAttributes.ReparsePoint) != 0))
            return;
        foreach (var path in Directory.EnumerateFiles(from, "*.bak", SearchOption.TopDirectoryOnly))
        {
            var target = Path.Combine(to, Path.GetFileName(path));
            if (!BackupNameRegex().IsMatch(Path.GetFileName(path)) || File.Exists(target))
                continue;
            Directory.CreateDirectory(to);
            // The .bak last, and whole at once: a listed one always has its states.
            foreach (var suffix in SidecarSuffixes)
                if (File.Exists(path + suffix))
                    File.Copy(path + suffix, target + suffix, true);
            var temporary = target + ".tmp";
            try
            {
                File.Copy(path, temporary, true);
                File.Move(temporary, target);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }

    /// <summary>Whether a backup still holds what it held when <paramref name="sha256"/> was recorded; without one, it is taken as it is.</summary>
    internal static bool IsWhole(string backupPath, string? sha256)
        => string.IsNullOrEmpty(sha256) ||
           string.Equals(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(backupPath))), sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>The refusal for a backup that isn't whole.</summary>
    internal static string Damaged(string relativePath) => $"The backup of {Path.GetFileName(relativePath)} is damaged.";

    public void Clear(string targetId)
    {
        if (!TargetIdRegex().IsMatch(targetId))
            throw new ArgumentException("The backup target is invalid.");
        if (_unavailable is not null)
            throw new IOException(_unavailable);
        var directory = Path.Combine(_root, targetId);
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.bak", SearchOption.TopDirectoryOnly))
            if (BackupNameRegex().IsMatch(Path.GetFileName(path)))
                File.Delete(path);
        DeleteOrphanedEstStates(directory);
        if (!Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private void CleanupIfDue()
    {
        if (Environment.TickCount64 >= Interlocked.Read(ref _nextCleanup))
            Cleanup();
    }

    /// <summary>For the suites: the next backup runs a clean-up.</summary>
    internal void MakeCleanupDue() => Interlocked.Exchange(ref _nextCleanup, Environment.TickCount64);

    /// <summary>Removes the backups past <see cref="CurrentRetention"/>, now.</summary>
    public void Cleanup(DateTimeOffset? now = null)
    {
        if (_unavailable is not null || !Directory.Exists(_root))
            return;
        Interlocked.Exchange(ref _nextCleanup, Environment.TickCount64 + (long)CleanupInterval.TotalMilliseconds);
        var cutoff = (now ?? DateTimeOffset.UtcNow) - CurrentRetention;
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            if (!TargetIdRegex().IsMatch(Path.GetFileName(directory)) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*.bak", SearchOption.TopDirectoryOnly))
            {
                var match = BackupNameRegex().Match(Path.GetFileName(path));
                if (match.Success && DateTimeOffset.TryParseExact(match.Groups["stamp"].Value,
                        "yyyyMMdd'T'HHmmss.ffffff'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var created) && created < cutoff)
                    TryDelete(() => File.Delete(path));
            }
            DeleteOrphanedEstStates(directory);
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                TryDelete(() => Directory.Delete(directory));
        }
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetIdRegex();

    [GeneratedRegex("^[^\\\\/:*?\"<>|]+\\.(?:mdl|fbx|tex|pap|mtrl|tmb|scd)\\.(?<stamp>\\d{8}T\\d{6}\\.\\d{6}Z)\\.bak$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BackupNameRegex();
}
