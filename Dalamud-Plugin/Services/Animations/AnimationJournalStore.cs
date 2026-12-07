using System.Text.Json;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations;

internal sealed class AnimationJournalStore
{
    /// <summary>How long edit records are kept unless the store is given the Settings value.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    /// <summary>The record version of an edit whose cuts play frames again: older builds refuse it rather than misread its parts.</summary>
    internal const int RepeatsVersion = 4;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, IncludeFields = true };
    // Records are written unindented: a copy motion layer's tracks hold up to a few million numbers, each on its own line when indented.
    private static readonly JsonSerializerOptions Compact = new() { IncludeFields = true };
    private readonly string root;
    // The Timeline's autosaves: beside the records unless the store is given a folder of their own.
    private readonly string autosaves;
    private readonly Action<string>? warn;
    private readonly Func<TimeSpan>? retention;
    public AnimationJournalStore(string configDirectory, Action<string>? warn = null, Func<TimeSpan>? retention = null, string? autosaveDirectory = null)
    {
        root = Path.Combine(Path.GetFullPath(configDirectory), "AnimationEdits");
        autosaves = autosaveDirectory is null ? root : Path.Combine(Path.GetFullPath(autosaveDirectory), "AnimationEdits");
        this.warn = warn;
        this.retention = retention;
        TextureFiles.EnsureLocalPath(root);
        Directory.CreateDirectory(root);
        TextureFiles.EnsureLocalPath(autosaves);
        Directory.CreateDirectory(autosaves);
        Cleanup();
    }
    /// <summary>Moves recovery records an older version kept under <paramref name="legacyDirectory"/>.</summary>
    public static void ImportLegacy(string legacyDirectory, string configDirectory)
    {
        var legacy = Path.Combine(Path.GetFullPath(legacyDirectory), "AnimationEdits");
        var root = Path.Combine(Path.GetFullPath(configDirectory), "AnimationEdits");
        if (!Directory.Exists(legacy) || PathRules.SamePhysicalPath(legacy, root)) return;
        TextureFiles.EnsureLocalPath(root);
        Directory.CreateDirectory(root);
        foreach (var source in Directory.EnumerateFileSystemEntries(legacy).ToArray())
        {
            var target = Path.Combine(root, Path.GetFileName(source));
            if (File.Exists(target) || Directory.Exists(target)) continue;
            if (!Directory.Exists(source)) { File.Move(source, target); continue; }
            try { Directory.Move(source, target); }
            catch (IOException)
            {
                // Directory.Move cannot cross volumes; job folders hold only files. They are copied
                // beside the target first: a half-copied target would be skipped on every later start.
                var partial = target + ".importing";
                if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
                Directory.CreateDirectory(partial);
                try
                {
                    foreach (var file in Directory.EnumerateFiles(source))
                        File.Copy(file, Path.Combine(partial, Path.GetFileName(file)));
                    Directory.Move(partial, target);
                }
                catch
                {
                    try { Directory.Delete(partial, recursive: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }
                Directory.Delete(source, recursive: true);
            }
        }
    }
    /// <summary>The days set in Settings, or <see cref="Retention"/>.</summary>
    public TimeSpan CurrentRetention => retention?.Invoke() ?? Retention;

    public void Cleanup(DateTime? now = null)
    {
        var cutoff = (now ?? DateTime.UtcNow) - CurrentRetention;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) continue;
            var path = Path.Combine(dir, "journal.json");
            try
            {
                if (!File.Exists(path))
                {
                    // A job that failed or was cancelled before its record was written: staged copies and bake output
                    // nothing refers to. Nothing else removes them, so they go once they are older than any record.
                    if (Directory.GetLastWriteTimeUtc(dir) > cutoff) continue;
                }
                else
                {
                    var record = JsonSerializer.Deserialize<AnimationEditJournal>(File.ReadAllText(path), Json);
                    if (record is null || record.CreatedUtc > cutoff) continue;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
            {
                continue;
            }
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { warn?.Invoke($"Could not delete the expired animation record {Path.GetFileName(dir)}: {e.Message}"); }
        }
    }
    public string DirectoryFor(Guid id)
    {
        if (id == Guid.Empty) throw new InvalidDataException("The animation job has no ID.");
        var path = Path.Combine(root, id.ToString("N")); TextureFiles.EnsureLocalPath(path);
        return path;
    }
    public IReadOnlyList<AnimationEditJournal> Load()
    {
        var result = new List<AnimationEditJournal>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id)) continue;
            var path = Path.Combine(DirectoryFor(id), "journal.json");
            if (!File.Exists(path)) continue;
            try
            {
                TextureFiles.EnsureLocalPath(path);
                if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("An animation recovery record exceeds 16 MiB.");
                var record = JsonSerializer.Deserialize<AnimationEditJournal>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException("Invalid animation recovery record.");
                if (record.Version is not (1 or 2 or 3 or RepeatsVersion) || record.Id != id || record.Request?.Id != id) throw new InvalidDataException("Unsupported animation recovery record.");
                // Staged outputs live in the record's own folder. Records moved out of an older
                // version's cache still name the folder they were written in.
                for (var i = 0; i < record.Files.Count; i++)
                    if (record.Files[i].Staged is { Length: > 0 } staged)
                        record.Files[i] = record.Files[i] with { Staged = Path.Combine(DirectoryFor(id), Path.GetFileName(staged)) };
                // So do the backups of the game prop slot files and face packs a save took out (AnimationCommitService.DroppedBackup).
                foreach (var dropped in new[] { record.DroppedFiles, record.DroppedFacePacks })
                    for (var i = 0; i < dropped.Count; i++)
                        if (dropped[i].Backup is { Length: > 0 } backup)
                            dropped[i] = dropped[i] with { Backup = Path.Combine(DirectoryFor(id), Path.GetFileName(backup)) };
                result.Add(record);
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                // One unreadable record must not take the others, and the Animations panel, down with it.
                warn?.Invoke($"Skipped the animation recovery record {id:N}: {e.Message}");
            }
        }
        return result.OrderByDescending(r => r.CreatedUtc).ToArray();
    }
    /// <summary>Raised after each record is saved, on the saving thread.</summary>
    public event Action<AnimationEditJournal>? Saved;
    public void Save(AnimationEditJournal record)
    {
        var dir = DirectoryFor(record.Id); Directory.CreateDirectory(dir);
        record.Version = record.Request?.Timeline?.Cuts?.HasRepeats == true ? RepeatsVersion : 3;
        WriteAtomic(Path.Combine(dir, "journal.json"), JsonSerializer.SerializeToUtf8Bytes(record, Compact));
        Saved?.Invoke(record);
    }
    /// <summary>A Timeline workspace's kept edits file: yours with no <paramref name="key"/>, a partner's by its preset's Id.</summary>
    internal static string AutosaveName(string? key) => key == null ? "timeline-autosave.json" : $"timeline-autosave-{key}.json";
    private string AutosavePath(string? key) => Path.Combine(autosaves, AutosaveName(key));
    /// <summary>The Timeline workspace's kept unsaved edits (yours with no <paramref name="key"/>); null when there are none.</summary>
    public TimelineAutosave? LoadAutosave(string? key = null)
    {
        var path = AutosavePath(key);
        if (!File.Exists(path)) return null;
        TextureFiles.EnsureLocalPath(path);
        // It may carry a motion from Blender and imported sounds.
        if (new FileInfo(path).Length > 512L * 1024 * 1024) throw new InvalidDataException("The kept timeline edits are over 512 MiB.");
        return JsonSerializer.Deserialize<TimelineAutosave>(File.ReadAllText(path), Json);
    }
    public void SaveAutosave(TimelineAutosave kept, string? key = null) => WriteAtomic(AutosavePath(key), JsonSerializer.SerializeToUtf8Bytes(kept, Json));
    public void ClearAutosave(string? key = null)
    {
        var path = AutosavePath(key);
        TextureFiles.EnsureLocalPath(path);
        if (File.Exists(path)) File.Delete(path);
    }
    /// <summary>The partner presets with kept edits files, by the files' names.</summary>
    public IReadOnlyList<Guid> KeptPartners() =>
        [.. Directory.EnumerateFiles(autosaves, "timeline-autosave-*.json")
            .Select(file => Path.GetFileNameWithoutExtension(file)["timeline-autosave-".Length..])
            .Select(name => Guid.TryParse(name, out var id) ? id : (Guid?)null).OfType<Guid>()];
    // The scene around the kept edits: who was there, where, and what they played. Its clips are the workspaces' own files.
    private string KeptScenePath => Path.Combine(autosaves, "timeline-autosave-scene.json");
    /// <summary>The scene the kept edits were made in; null when none is kept. Throws <see cref="InvalidDataException"/> for an unreadable one.</summary>
    public TimelineSaveState? LoadKeptScene() => File.Exists(KeptScenePath) ? TimelineSaveStateFile.Read(KeptScenePath) : null;
    public void SaveKeptScene(TimelineSaveState scene) => TimelineSaveStateFile.Write(KeptScenePath, scene);
    public void ClearKeptScene()
    {
        TextureFiles.EnsureLocalPath(KeptScenePath);
        if (File.Exists(KeptScenePath)) File.Delete(KeptScenePath);
    }
    internal static void WriteAtomic(string path, byte[] data)
    {
        TextureFiles.EnsureLocalPath(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(data); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
