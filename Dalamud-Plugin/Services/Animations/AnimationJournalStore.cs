using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations;

internal sealed class AnimationJournalStore
{
    /// <summary>How long edit records are kept unless the store is given the Settings value.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    /// <summary>The record version of an edit whose cuts play frames again: older builds refuse it rather than misread its parts.</summary>
    internal const int RepeatsVersion = 4;
    /// <summary>The record version of an edit whose layers go through keys as Flow (<see cref="Motion.MotionFlow"/>), repeats or not: older builds can't read that ease.</summary>
    internal const int FlowVersion = 5;
    /// <summary>The record version of an edit with a natural blend (<see cref="Motion.NaturalFill"/>), whatever else it has: older builds would blend it directly.</summary>
    internal const int NaturalVersion = 6;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, IncludeFields = true };
    // Records are written unindented: a copy motion layer's tracks hold up to a few million numbers, each on its own line when indented.
    private static readonly JsonSerializerOptions Compact = new() { IncludeFields = true };
    // The largest record or autosave read back.
    private const long MaxFileBytes = 512L * 1024 * 1024;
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

    // The records past CurrentRetention, or marked LayersOnly by an earlier start: Load leaves them out, LoadKept says which stay.
    private readonly HashSet<Guid> past = [];

    /// <summary>What <see cref="Cleanup"/> reads of a record: the rest is passed over, not built.</summary>
    private sealed class RecordDate
    {
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public bool LayersOnly { get; set; }
    }

    /// <summary>
    /// Deletes the job folders that never got a record once they are past <see cref="CurrentRetention"/>, and sets the records past it aside for
    /// <see cref="LoadKept"/>: this runs as the plugin starts, and whether a record's layers stay takes reading mod files.
    /// </summary>
    public void Cleanup(DateTime? now = null)
    {
        var cutoff = (now ?? DateTime.UtcNow) - CurrentRetention;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id)) continue;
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
                    using var stream = File.OpenRead(path);
                    if (JsonSerializer.Deserialize<RecordDate>(stream, Json) is { } record && (record.LayersOnly || record.CreatedUtc <= cutoff)) past.Add(id);
                    continue;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                continue;
            }
            Delete(dir);
        }
    }

    private void Delete(string dir)
    {
        try
        {
            // The record first: a deletion cut off part-way leaves a folder without one, never a record without its files.
            File.Delete(Path.Combine(dir, "journal.json"));
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { warn?.Invoke($"Could not delete the expired animation record {Path.GetFileName(dir)}: {e.Message}"); }
    }

    /// <summary>
    /// The records past <see cref="CurrentRetention"/> whose layers can still be edited again (<see cref="KeptLayers"/>), newest first: each is
    /// marked <see cref="AnimationEditJournal.LayersOnly"/> and loses its backups and staged copies. Every other one is deleted, except those
    /// that can't be read. <paramref name="current"/> gives the younger records (<see cref="Load"/>) as they are when asked, with the saves made
    /// meanwhile: a file one of them can still put back holds its record. Reads mod files: never on the game thread.
    /// </summary>
    public IReadOnlyList<AnimationEditJournal> LoadKept(Func<IReadOnlyList<AnimationEditJournal>> current, CancellationToken token)
    {
        var kept = new List<AnimationEditJournal>();
        if (past.Count == 0) return kept;
        bool ComesBack(AnimationFileChange file) => KeptLayers.ComesBack(file, current());
        var covered = current().Where(record => KeptLayers.Reopens(record, DirectoryFor(record.Id)))
            .SelectMany(record => KeptLayers.CoversYoung(record, ComesBack)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var record in Load(past.Contains))
        {
            token.ThrowIfCancellationRequested();
            var dir = DirectoryFor(record.Id);
            try
            {
                if (KeptLayers.Unchanged(record, dir, covered, ComesBack) is not { } files)
                {
                    Delete(dir);
                    continue;
                }
                covered.UnionWith(KeptLayers.Covers(record));
                // In memory first: whatever happens to the file, nothing offers to undo it.
                var marked = record.LayersOnly;
                record.LayersOnly = true;
                kept.Add(record);
                // The mark is on disk before anything is deleted, so a record cut off part-way never looks whole.
                if (!marked || !files.SequenceEqual(record.KeptFiles)) Mark(dir, files);
                record.KeptFiles = files;
                var needed = KeptLayers.FilesNeeded(record);
                foreach (var file in Directory.EnumerateFiles(dir))
                    if (!needed.Contains(Path.GetFileName(file))) File.Delete(file);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Left as it is: the next start tries again.
                warn?.Invoke($"Could not trim the expired animation record {record.Id:N}: {e.Message}");
            }
        }
        return kept;
    }

    /// <summary>
    /// Marks the record in <paramref name="dir"/> <see cref="AnimationEditJournal.LayersOnly"/> in its own JSON, so nothing else in it changes, its
    /// version included. Not a <see cref="Save"/>: the save history isn't told.
    /// </summary>
    private static void Mark(string dir, List<KeptFile> files)
    {
        var path = Path.Combine(dir, "journal.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json[nameof(AnimationEditJournal.LayersOnly)] = true;
        json[nameof(AnimationEditJournal.KeptFiles)] = JsonSerializer.SerializeToNode(files, Compact);
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(json, Compact));
    }
    public string DirectoryFor(Guid id)
    {
        if (id == Guid.Empty) throw new InvalidDataException("The animation job has no ID.");
        var path = Path.Combine(root, id.ToString("N")); TextureFiles.EnsureLocalPath(path);
        return path;
    }
    /// <summary>Every record that isn't past <see cref="CurrentRetention"/>, newest first; the others are <see cref="LoadKept"/>'s.</summary>
    public IReadOnlyList<AnimationEditJournal> Load() => Load(id => !past.Contains(id));
    private IReadOnlyList<AnimationEditJournal> Load(Func<Guid, bool> wanted)
    {
        var result = new List<AnimationEditJournal>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id) || !wanted(id)) continue;
            // Checked once: DirectoryFor looks at every folder above it, and a record can name dozens of files.
            var folder = DirectoryFor(id);
            var path = Path.Combine(folder, "journal.json");
            if (!File.Exists(path)) continue;
            try
            {
                TextureFiles.EnsureLocalPath(path);
                // It may carry a copied motion's tracks (see Compact).
                if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("An animation recovery record is over 512 MiB.");
                var record = JsonSerializer.Deserialize<AnimationEditJournal>(WithoutMark(File.ReadAllBytes(path)), Json)
                    ?? throw new InvalidDataException("Invalid animation recovery record.");
                if (record.Version is not (1 or 2 or 3 or RepeatsVersion or FlowVersion or NaturalVersion) || record.Id != id || record.Request?.Id != id) throw new InvalidDataException("Unsupported animation recovery record.");
                // Staged outputs live in the record's own folder. Records moved out of an older
                // version's cache still name the folder they were written in.
                for (var i = 0; i < record.Files.Count; i++)
                    if (record.Files[i].Staged is { Length: > 0 } staged)
                        record.Files[i] = record.Files[i] with { Staged = Path.Combine(folder, Path.GetFileName(staged)) };
                // So do the backups of the game prop slot files and face packs a save took out (AnimationCommitService.DroppedBackup).
                foreach (var dropped in new[] { record.DroppedFiles, record.DroppedFacePacks })
                    for (var i = 0; i < dropped.Count; i++)
                        if (dropped[i].Backup is { Length: > 0 } backup)
                            dropped[i] = dropped[i] with { Backup = Path.Combine(folder, Path.GetFileName(backup)) };
                // And the staged copies of the library files, with the backup of a library sound written over.
                foreach (var edit in record.RaceLibraries.Prepend(record.Library))
                    if (edit?.File is { Staged.Length: > 0 } file)
                        edit.File = file with { Staged = Path.Combine(folder, Path.GetFileName(file.Staged)) };
                for (var i = 0; i < record.LibraryFiles.Count; i++)
                    if (record.LibraryFiles[i] is { Staged.Length: > 0 } file)
                        record.LibraryFiles[i] = file with
                        {
                            Staged = Path.Combine(folder, Path.GetFileName(file.Staged)),
                            Backup = file.Backup is { Length: > 0 } backup ? Path.Combine(folder, Path.GetFileName(backup)) : file.Backup,
                        };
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
    // The JSON reader refuses the byte order mark an editor may have added.
    private static ReadOnlySpan<byte> WithoutMark(ReadOnlySpan<byte> json) => json.StartsWith("\uFEFF"u8) ? json[3..] : json;
    /// <summary>Raised after each record is saved, on the saving thread.</summary>
    public event Action<AnimationEditJournal>? Saved;
    public void Save(AnimationEditJournal record)
    {
        var dir = DirectoryFor(record.Id); Directory.CreateDirectory(dir);
        var edit = record.Request?.Timeline;
        record.Version = edit?.Cuts?.BlendsNaturally == true ? NaturalVersion
            : edit != null && Motion.MotionFlow.Used(edit.Motion.Concat(edit.PropMotion?.Values.SelectMany(prop => prop.Layers) ?? [])) ? FlowVersion
            : edit?.Cuts?.HasRepeats == true ? RepeatsVersion : 3;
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
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("The kept timeline edits are over 512 MiB.");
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
