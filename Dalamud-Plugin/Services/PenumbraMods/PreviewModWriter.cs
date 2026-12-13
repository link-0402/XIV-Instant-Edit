using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.PreviewMods;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using static InstantEdit.Services.PenumbraMods.FrameworkThread;
using static InstantEdit.Services.PenumbraMods.ModFiles;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Preview mods: new mods holding a preview's files at a high priority, and applying a preview's
/// files to the source mods they came from, with managed backups to restore.
/// </summary>
internal sealed class PreviewModWriter
{
    private readonly PenumbraIpc _ipc;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IObjectTable _objects;
    private readonly ModelBackupStore _backups;
    private readonly SemaphoreSlim _exportGate;
    private readonly SourceMods _sources;
    private readonly ModActivation _activation;
    private readonly RedrawObject _redrawObject;

    public PreviewModWriter(PenumbraIpc ipc, IFramework framework, IPluginLog log, IObjectTable objects,
        ModelBackupStore backups, SemaphoreSlim exportGate, SourceMods sources, ModActivation activation)
    {
        _ipc = ipc;
        _framework = framework;
        _log = log;
        _objects = objects;
        _backups = backups;
        _exportGate = exportGate;
        _sources = sources;
        _activation = activation;
        _redrawObject = ipc.RedrawObject;
    }

    /// <summary> How many days the backups of written mod files are kept (Settings > Cache). </summary>
    public int BackupDays => _backups.RetentionDays;

    /// <summary> The save history the callers of the writes add their entries to. </summary>
    internal HistoryLog? History { get; set; }

    /// <summary>
    /// Creates a new Penumbra mod holding <paramref name="files"/> in its default option, enables it
    /// one above the highest enabled mod in the actor's collection, so it wins over the mods it patches, and redraws the actor. The name gets a " (2)",
    /// " (3)" … suffix when a mod of that name exists; <paramref name="fallbackName"/> replaces a name
    /// a folder can't hold.
    /// </summary>
    /// <param name="removeIfInactive">Whether a mod Penumbra won't add or enable is removed again and the call fails, as for a fix mod the mod writes depend on.</param>
    internal async Task<PreviewModResult> CreatePreviewModAsync(string name, string description,
        IReadOnlyList<PreviewModEntry> files, int objectIndex, string fallbackName, CancellationToken token, bool removeIfInactive = false)
    {
        if (files.Count == 0)
            throw new InvalidOperationException("There are no files to put in the mod.");
        foreach (var file in files)
        {
            if (!IsSafeRelativeResourcePath(file.RelativePath) || file.Bytes.Length == 0 || file.GamePaths.Count == 0)
                throw new InvalidDataException($"The mod file {file.RelativePath} is invalid.");
            foreach (var gamePath in file.GamePaths)
                if (!IsSafeGameResourcePath(NormalizeGamePath(gamePath), ".mdl", ".mtrl", ".tex"))
                    throw new InvalidDataException($"The mod file {gamePath} is invalid.");
        }
        var collection = await _ipc.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
            ?? throw new IOException("The character's Penumbra collection is unavailable. Refresh and try again.");

        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        string modName;
        string folder;
        try
        {
            var root = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
            await LeaveFrameworkThread();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new IOException("Penumbra's mod folder is unavailable.");
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Penumbra's mod folder can't be a linked folder.");
            var modList = await _framework.RunOnFrameworkThread(() => _ipc.TryGetModList(out var mods) ? mods : null).ConfigureAwait(false)
                ?? throw new IOException("Could not retrieve the Penumbra mod list.");
            await LeaveFrameworkThread();

            modName = UniqueModName(name, candidate =>
                modList.Keys.Any(key => string.Equals(key, candidate, StringComparison.OrdinalIgnoreCase)) ||
                modList.Values.Any(value => string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase)) ||
                Directory.Exists(Path.Combine(root, candidate)) || File.Exists(Path.Combine(root, candidate)), fallbackName);
            folder = Path.GetFullPath(Path.Combine(root, modName));
            if (!IsPathWithin(folder, root))
                throw new IOException("The new mod folder is outside Penumbra's mod folder.");

            var staging = Path.Combine(root, $".instant-edit-preview-{Guid.NewGuid():N}.tmp");
            try
            {
                Directory.CreateDirectory(staging);
                var mappings = new JsonObject();
                foreach (var file in files)
                {
                    WriteBytesAtomic(staging, file.RelativePath, file.Bytes);
                    foreach (var gamePath in file.GamePaths)
                        mappings[NormalizeGamePath(gamePath)] = file.RelativePath;
                }
                WriteJsonAtomic(Path.Combine(staging, "meta.json"), CreateV4ModMetadata(modName, "XIV Instant Edit", description, "",
                    new JsonObject { ["Files"] = mappings, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() }));
                token.ThrowIfCancellationRequested();
                Directory.Move(staging, folder);
            }
            finally
            {
                if (Directory.Exists(staging))
                    TryDeleteMashupNamespace(root, staging);
            }
        }
        finally
        {
            _exportGate.Release();
        }

        var identifier = ReadModStableIdentifier(folder) ?? Guid.Empty;
        var warnings = await ActivateNewModAsync(folder, identifier, removeIfInactive,
            () => _activation.AddNewModAsync(modName),
            () => _activation.ConfigureModForCollectionAsync(modName, collection.Id, collection.Name, redraw: false),
            () => _framework.RunOnFrameworkThread(() => _ipc.DeleteMod(modName))).ConfigureAwait(false);
        if (await RedrawPreviewActorAsync(objectIndex).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
        return new PreviewModResult(modName, identifier, collection.Id, collection.Name, warnings);
    }

    /// <summary>
    /// Adds a mod just written to Penumbra and enables it in the collection. A step Penumbra refuses is a warning; with
    /// <paramref name="removeIfInactive"/> it is a failure: the mod is taken out again (its folder deleted when Penumbra
    /// never listed it) and the failure is thrown.
    /// </summary>
    internal static async Task<List<string>> ActivateNewModAsync(string folder, Guid identifier, bool removeIfInactive,
        Func<Task<ExportResult?>> add, Func<Task<ExportResult>> configure, Func<Task<PenumbraApiEc>> delete)
    {
        var warnings = new List<string>();
        string? failure = null;
        var added = await add().ConfigureAwait(false);
        if (added is not null)
            failure = added.Message;
        else
        {
            var configured = await configure().ConfigureAwait(false);
            if (!configured.Success)
                failure = configured.Message;
            warnings.AddRange(configured.WarningList);
        }
        if (failure is null)
            return warnings;
        if (!removeIfInactive)
        {
            warnings.Insert(0, failure);
            return warnings;
        }

        var name = Path.GetFileName(folder);
        try
        {
            var deleted = await delete().ConfigureAwait(false);
            // Penumbra never listed a mod it didn't add, so its folder goes from here.
            if (deleted == PenumbraApiEc.ModMissing && Directory.Exists(folder) && identifier != Guid.Empty &&
                ReadModStableIdentifier(folder) == identifier)
                Directory.Delete(folder, true);
        }
        catch (Exception) { }
        throw new IOException(Directory.Exists(folder)
            ? $"{failure} The mod {name} couldn't be removed; delete it in Penumbra."
            : $"{failure} The mod {name} was removed.");
    }

    internal static string UniqueModName(string name, Func<string, bool> taken, string fallbackName = "XIV Instant Edit Mod")
    {
        var baseName = string.Concat(PathRules.PlainDashes(name).Where(c => !char.IsControl(c) && Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0)).Trim().TrimEnd('.');
        if (baseName.Length > 100)
            baseName = baseName[..100].TrimEnd();
        if (!IsSafeNewModName(baseName))
            baseName = fallbackName;
        for (var attempt = 1; attempt < 1000; attempt++)
        {
            var candidate = attempt == 1 ? baseName : $"{baseName} ({attempt})";
            if (IsSafeNewModName(candidate) && !taken(candidate))
                return candidate;
        }
        throw new IOException("Could not find a free mod name.");
    }

    internal Task<string?> PreviewModRootAsync() => _framework.RunOnFrameworkThread(_ipc.GetModDirectory);

    /// <summary>
    /// Deletes a mod a preview created, after checking its identifier still matches. Removed is true
    /// when the mod is gone afterwards or the folder now holds something else (so the preview no
    /// longer exists); false only when Penumbra refused.
    /// </summary>
    internal async Task<(bool Removed, string? Warning)> DeletePreviewModAsync(string modDirectory, Guid identifier, int objectIndex)
    {
        if (!IsSafeModName(modDirectory))
            return (true, "The preview mod's folder name is invalid.");
        var root = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
        await LeaveFrameworkThread();
        if (string.IsNullOrWhiteSpace(root))
            return (false, "Penumbra's mod folder is unavailable.");
        var folder = Path.Combine(root, modDirectory);
        if (Directory.Exists(folder))
        {
            if (identifier == Guid.Empty || ReadModStableIdentifier(folder) != identifier)
                return (true, $"The mod folder {modDirectory} no longer holds the preview mod, so it was left alone.");
            var result = await _framework.RunOnFrameworkThread(() => _ipc.DeleteMod(modDirectory)).ConfigureAwait(false);
            if (result is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged or PenumbraApiEc.ModMissing))
                return (false, $"Penumbra could not delete the preview mod ({result}); delete {modDirectory} in Penumbra.");
        }
        return (true, await RedrawPreviewActorAsync(objectIndex).ConfigureAwait(false));
    }

    /// <summary>
    /// Writes a preview's files over their files in the source mods, and adds its new files to the
    /// mods of the files they are added beside (see <see cref="PlanFileAdditions"/>). Every destination is
    /// checked before anything is written: the mod must still be registered, a file must still sit at
    /// its relative path and must still hash as it did when it was read, and no option may map a new
    /// file's game path to something else. Each replaced file is backed up in the managed backup store;
    /// the mods are reloaded afterwards.
    /// </summary>
    /// <param name="recheck">What to do after a conflict, such as "Measure the seam again".</param>
    /// <param name="additions">New files at their game paths, each with the source of the file it is added beside (a material, or for a face the model or material).</param>
    /// <param name="changed">Gets each mod file the write replaced or added, for the history; a file put back again is taken off.</param>
    internal async Task<IReadOnlyList<string>> WritePreviewSourcesAsync(IReadOnlyList<(PreviewSource Source, byte[] Bytes)> writes, int objectIndex,
        string recheck, IReadOnlyList<(PreviewSource Material, string GamePath, byte[] Bytes)>? additions = null, PreviewWriteUndo? undo = null,
        ICollection<HistoryFile>? changed = null)
    {
        additions ??= [];
        undo ??= new PreviewWriteUndo();
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            async Task<(string File, string Root)> Locate(PreviewSource source)
            {
                if (!source.IsModFile || !IsSafeModName(source.ModDirectory) || !IsSafeRelativeResourcePath(source.RelativePath))
                    throw new IOException($"{source.Label} is not a writable mod file.");
                var scan = await _sources.ResolveModScanAsync(source.ModDirectory, source.ModStableId).ConfigureAwait(false)
                    ?? throw new TextureConflictException($"The mod {source.ModName} is no longer registered in Penumbra.");
                var file = Path.GetFullPath(source.ActualPath);
                var root = scan.CandidateRoots.FirstOrDefault(candidate =>
                    string.Equals(Path.GetFullPath(Path.Combine(candidate, source.RelativePath.Replace('/', Path.DirectorySeparatorChar))), file,
                        StringComparison.OrdinalIgnoreCase));
                if (root is null || !IsSafeModResourceFile(root, file) || !File.Exists(file))
                    throw new TextureConflictException($"{source.Label} moved or is no longer part of its mod. {recheck}.");
                return (file, root);
            }

            var targets = new List<(string File, PreviewSource Source, byte[] Bytes)>();
            foreach (var (source, bytes) in writes)
            {
                var (file, _) = await Locate(source).ConfigureAwait(false);
                if (!string.Equals(PreviewSource.Hash(await File.ReadAllBytesAsync(file).ConfigureAwait(false)), source.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new TextureConflictException($"{source.Label} changed since it was read. {recheck}.");
                targets.Add((file, source, bytes));
            }
            var plans = new List<FileAdditionPlan>();
            foreach (var group in additions.GroupBy(a => (a.Material.ModDirectory.ToLowerInvariant(), a.Material.RelativePath.Replace('\\', '/').ToLowerInvariant())))
            {
                var material = group.First().Material;
                var (file, root) = await Locate(material).ConfigureAwait(false);
                // A candidate root can be the mod's Files folder; the metadata sits next to it.
                var modRoot = File.Exists(Path.Combine(root, "meta.json")) || Directory.GetParent(root) is not { } parent ||
                              !File.Exists(Path.Combine(parent.FullName, "meta.json"))
                    ? root
                    : parent.FullName;
                plans.Add(PlanFileAdditions(modRoot, material.ModDirectory, file, material.GamePath, group.Select(a => (a.GamePath, a.Bytes)).ToList(), recheck));
            }

            WriteInPlace(plans, [.. targets.Select(target => (target.File, target.Source.ModDirectory, target.Source.RelativePath, target.Bytes))],
                _backups, undo, changed, changed is null ? null : DescribeWritten(writes, additions));
        }
        finally
        {
            _exportGate.Release();
        }

        var mods = writes.Select(w => w.Source.ModDirectory).Concat(additions.Select(a => a.Material.ModDirectory)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        async Task ReloadAsync()
        {
            foreach (var mod in mods)
                await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(mod)).ConfigureAwait(false);
        }
        // A failure here leaves the files written but the game not told: put them back rather than leave a model half done.
        return await RollbackOnFailureAsync(undo,
            () => ReloadAndRedrawAsync(mods, mod => _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(mod)),
                () => RedrawActorAsync(objectIndex)),
            async () =>
            {
                await ReloadAsync().ConfigureAwait(false);
                await RedrawPreviewActorAsync(objectIndex).ConfigureAwait(false);
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// The step after a write: reloads the written mods, then redraws the character. A reload Penumbra refuses or a failed
    /// redraw of the character throws, so the write is put back; an owned object that wasn't redrawn is only a warning.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ReloadAndRedrawAsync(IReadOnlyList<string> mods, Func<string, Task<ExportResult?>> reload,
        Func<Task<(string? Failure, string? Warning)>> redraw)
    {
        foreach (var mod in mods)
            if (await reload(mod).ConfigureAwait(false) is { } failed)
                throw new IOException(failed.Message);
        var (failure, warning) = await redraw().ConfigureAwait(false);
        if (failure is not null)
            throw new IOException(failure);
        return warning is null ? [] : [warning];
    }

    /// <summary>
    /// Fills in what the history keeps of a written file that only its source knows: the mod's name and id, and for a file written
    /// in place its game path (an added file has its own).
    /// </summary>
    internal static Func<HistoryFile, HistoryFile> DescribeWritten(IReadOnlyList<(PreviewSource Source, byte[] Bytes)> writes,
        IReadOnlyList<(PreviewSource Material, string GamePath, byte[] Bytes)> additions)
        => file =>
        {
            static bool Same(string first, string second) => string.Equals(first.Replace('\\', '/'), second.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
            if (writes.Select(write => write.Source).FirstOrDefault(source =>
                    Same(source.ModDirectory, file.ModDirectory) && Same(source.RelativePath, file.RelativePath)) is { } written)
                return file with { ModName = written.ModName, GamePath = written.GamePath, ModStableId = written.ModStableId };
            if (additions.Select(addition => addition.Material).FirstOrDefault(material => Same(material.ModDirectory, file.ModDirectory)) is { } beside)
                return file with { ModName = beside.ModName, ModStableId = beside.ModStableId };
            return file;
        };

    /// <summary> A mod file a write replaced, as the history keeps it; <paramref name="modFolder"/> is the mod's own folder. </summary>
    private static HistoryFile ReplacedFile(string modFolder, string modDirectory, string relative, string gamePath, string beforeHash, string afterHash,
        string? backup) => new()
    {
        ModDirectory = modDirectory,
        ModRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder))) ?? string.Empty,
        RelativePath = relative.Replace('\\', '/'),
        GamePath = gamePath,
        BeforeHash = beforeHash,
        AfterHash = afterHash,
        BackupTargetId = backup is null ? string.Empty : Path.GetFileName(Path.GetDirectoryName(backup)) ?? string.Empty,
        BackupName = backup is null ? string.Empty : Path.GetFileName(backup),
    };

    /// <summary> The mod's folder of a file at <paramref name="relative"/> in it. </summary>
    private static string ModFolderOf(string file, string relative)
    {
        var full = Path.GetFullPath(file);
        var tail = Path.DirectorySeparatorChar + relative.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        return full.EndsWith(tail, StringComparison.OrdinalIgnoreCase) ? full[..^tail.Length] : Path.GetDirectoryName(full) ?? full;
    }

    /// <summary>
    /// Runs <paramref name="after"/>, the step that follows a write; when it throws, puts back everything <paramref name="undo"/>
    /// remembers (files, meta.json and the folders the write created), runs <paramref name="afterRestore"/> without letting it
    /// throw, and throws the failure, naming any file that couldn't be put back.
    /// </summary>
    internal static async Task<T> RollbackOnFailureAsync<T>(PreviewWriteUndo undo, Func<Task<T>> after, Func<Task>? afterRestore = null)
    {
        try
        {
            return await after().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            IReadOnlyList<string> left;
            lock (Studio.Services.Project.ModFiles.Gate)
                left = undo.Restore();
            if (afterRestore is not null)
            {
                try { await afterRestore().ConfigureAwait(false); }
                catch (Exception) { }
            }
            if (left.Count > 0)
                throw new IOException($"{error.Message} {string.Join(", ", left)} couldn't be restored. Restore them from backups.", error);
            throw;
        }
    }

    /// <summary>
    /// New files for one mod, checked and placed: each file's relative path and full path, and the metadata
    /// entries that map the anchor; with what it was planned from, so the commit can plan it again.
    /// </summary>
    internal sealed record FileAdditionPlan(string ModRoot, string ModDirectory, JsonObject Meta, IReadOnlyList<JsonObject> Entries,
        IReadOnlyList<(string GamePath, string RelativePath, string File, byte[] Bytes)> Files,
        string AnchorFile = "", string AnchorGamePath = "", string Recheck = "");

    /// <summary>
    /// Places new files (textures, materials or models) beside an anchor file in its mod, such as the
    /// material that reads them, or for a face the model or material: each goes where the mod keeps its game
    /// path (the anchor's relative path shows the layout, such as a Files folder or an option folder, or
    /// else next to the anchor), and will be mapped by every default, option or container entry that
    /// maps the anchor, so they always load together. Nothing is written; throws when the metadata
    /// isn't Penumbra 1.7's, when no entry maps the anchor, or when an entry maps a new game path to
    /// another file.
    /// </summary>
    internal static FileAdditionPlan PlanFileAdditions(string modRoot, string modDirectory, string anchorFile, string anchorGamePath,
        IReadOnlyList<(string GamePath, byte[] Bytes)> files, string recheck)
    {
        var meta = LoadV4ModMetadata(modRoot);
        var anchorRelative = Path.GetRelativePath(modRoot, Path.GetFullPath(anchorFile)).Replace('\\', '/');
        var anchor = NormalizeGamePath(anchorGamePath);
        var prefix = anchorRelative.EndsWith(anchor, StringComparison.OrdinalIgnoreCase) &&
                     (anchorRelative.Length == anchor.Length || anchorRelative[^(anchor.Length + 1)] == '/')
            ? anchorRelative[..^anchor.Length]
            : null;
        var folder = anchorRelative.Contains('/') ? anchorRelative[..(anchorRelative.LastIndexOf('/') + 1)] : "";

        bool MapsTo(JsonNode? value, string relative) => ModPathKeys(JsonString(value) ?? "").Any(key => string.Equals(key, relative, StringComparison.OrdinalIgnoreCase));
        var entries = new List<JsonObject>();
        void Visit(JsonNode? node)
        {
            if (node is JsonObject entry && entry["Files"] is JsonObject map && map.Any(pair => MapsTo(pair.Value, anchorRelative)))
                entries.Add(entry);
        }
        Visit(meta["DefaultData"]);
        if (meta["Groups"] is JsonArray groups)
            foreach (var group in groups.OfType<JsonObject>())
                foreach (var key in new[] { "Options", "Containers" })
                    if (group[key] is JsonArray list)
                        foreach (var entry in list)
                            Visit(entry);
        if (entries.Count == 0)
            throw new TextureConflictException($"{modDirectory} no longer maps {anchorRelative}. {recheck}.");

        var planned = new List<(string, string, string, byte[])>();
        foreach (var (gamePath, bytes) in files)
        {
            var path = NormalizeGamePath(gamePath);
            var relative = prefix is not null ? prefix + path : folder + path[(path.LastIndexOf('/') + 1)..];
            if (!IsSafeGameResourcePath(path, ".mdl", ".mtrl", ".tex") || !IsSafeRelativeResourcePath(relative) || bytes.Length == 0)
                throw new InvalidDataException($"The new file {path} can't be added to {modDirectory}.");
            var target = Path.GetFullPath(Path.Combine(modRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathWithin(target, modRoot) || HasReparsePointInPath(modRoot, Path.GetDirectoryName(target)!) ||
                File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The new file {relative} is outside {modDirectory}'s folder.");
            foreach (var entry in entries)
                foreach (var (key, value) in (JsonObject)entry["Files"]!)
                    if (SameGamePath(key, path) && !MapsTo(value, relative))
                        throw new TextureConflictException($"{modDirectory} already maps {path} to another file, so the new file can't be added. {recheck}.");
            planned.Add((path, relative, target, bytes));
        }
        return new FileAdditionPlan(modRoot, modDirectory, meta, entries, planned, anchorFile, anchorGamePath, recheck);
    }

    /// <summary>
    /// Writes a plan's files and maps them. A file already there (an earlier match's) is backed up and
    /// replaced; files this call created are removed again when the metadata can't be written. The plan is
    /// made again from meta.json as it is now, under the gate every writer of a mod's meta.json takes, so a
    /// change since (another material's new files, a variant saved meanwhile) is kept.
    /// </summary>
    /// <param name="replaced">Gets each file already there that the plan replaced, and each file it added (no before-hash, no backup).</param>
    internal static void CommitFileAdditions(FileAdditionPlan plan, ModelBackupStore? backups, ICollection<HistoryFile>? replaced = null)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            if (plan.AnchorFile.Length > 0)
                plan = PlanFileAdditions(plan.ModRoot, plan.ModDirectory, plan.AnchorFile, plan.AnchorGamePath,
                    plan.Files.Select(file => (file.GamePath, file.Bytes)).ToList(), plan.Recheck);
            CommitPlanned(plan, backups, replaced);
        }
    }

    /// <summary>
    /// Writes several plans: under the gate, each is planned again before any is written, so a conflict found
    /// since leaves every mod as it was. Each is then committed as above, from meta.json as the one before left it.
    /// </summary>
    internal static void CommitFileAdditions(IReadOnlyList<FileAdditionPlan> plans, ModelBackupStore? backups, ICollection<HistoryFile>? replaced = null)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            foreach (var plan in plans)
                if (plan.AnchorFile.Length > 0)
                    PlanFileAdditions(plan.ModRoot, plan.ModDirectory, plan.AnchorFile, plan.AnchorGamePath,
                        plan.Files.Select(file => (file.GamePath, file.Bytes)).ToList(), plan.Recheck);
            foreach (var plan in plans)
                CommitFileAdditions(plan, backups, replaced);
        }
    }

    private static void CommitPlanned(FileAdditionPlan plan, ModelBackupStore? backups, ICollection<HistoryFile>? replaced)
    {
        var created = new List<string>();
        try
        {
            foreach (var (gamePath, relative, target, bytes) in plan.Files)
            {
                var existed = File.Exists(target);
                string? backup = null;
                // Written by an earlier plan of the same write (another material's): it keeps that entry's before-hash and backup.
                var listedEarlier = existed ? replaced?.FirstOrDefault(listed =>
                    string.Equals(Path.GetFullPath(listed.FullPath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) : null;
                var beforeHash = existed && replaced is not null && listedEarlier is null ? PreviewSource.Hash(File.ReadAllBytes(target)) : null;
                if (existed && listedEarlier is null)
                    backup = backups?.Create(target, plan.ModDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var temporary = target + $".instant-edit-{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, target, true);
                }
                finally
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                if (!existed)
                    created.Add(target);
                if (replaced is null)
                    continue;
                if (listedEarlier is not null)
                    replaced.Remove(listedEarlier);
                replaced.Add(listedEarlier is not null
                    ? listedEarlier with { AfterHash = PreviewSource.Hash(bytes) }
                    : ReplacedFile(plan.ModRoot, plan.ModDirectory, relative, gamePath, beforeHash ?? string.Empty, PreviewSource.Hash(bytes), backup));
            }
            foreach (var entry in plan.Entries)
            {
                var map = (JsonObject)entry["Files"]!;
                foreach (var (gamePath, relative, _, _) in plan.Files)
                {
                    foreach (var key in map.Where(pair => SameGamePath(pair.Key, gamePath)).Select(pair => pair.Key).ToArray())
                        map.Remove(key);
                    map[gamePath] = relative.Replace('/', '\\');
                }
            }
            TouchV4ModMetadata(plan.Meta);
            WriteJsonAtomic(Path.Combine(plan.ModRoot, "meta.json"), plan.Meta);
        }
        catch
        {
            foreach (var file in created)
            {
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    /// <summary>
    /// Adds <paramref name="plans"/>' new files, then writes <paramref name="targets"/> over their mod files, each backed up first.
    /// Every replacement is written beside its file before anything changes, so a full disk or a read-only file stops with the
    /// mods as they were. A failure after that puts back every file and meta.json it changed (<paramref name="undo"/> keeps them,
    /// for a caller to put back later too) and throws the failure; when a file can't be put back, the error names it.
    /// </summary>
    /// <param name="changed">Gets, once the write finished, each mod file it replaced or added, passed through
    /// <paramref name="describe"/>; putting the write back with <paramref name="undo"/> takes them off again.</param>
    internal static void WriteInPlace(IReadOnlyList<FileAdditionPlan> plans,
        IReadOnlyList<(string File, string ModDirectory, string RelativePath, byte[] Bytes)> targets, ModelBackupStore? backups, PreviewWriteUndo undo,
        ICollection<HistoryFile>? changed = null, Func<HistoryFile, HistoryFile>? describe = null)
    {
        var staged = new List<(string Temporary, string File, string ModDirectory, string RelativePath, string AfterHash)>();
        var replaced = changed is null ? null : new List<HistoryFile>();
        try
        {
            foreach (var (file, modDirectory, relative, bytes) in targets)
            {
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                    throw new IOException($"{modDirectory}: {relative} is read-only, so nothing was written.");
                var temporary = file + $".instant-edit-{Guid.NewGuid():N}.tmp";
                staged.Add((temporary, file, modDirectory, relative, replaced is null ? string.Empty : PreviewSource.Hash(bytes)));
                File.WriteAllBytes(temporary, bytes);
            }
            foreach (var plan in plans)
            {
                undo.Remember(Path.Combine(plan.ModRoot, "meta.json"), plan.ModDirectory);
                foreach (var added in plan.Files)
                    undo.Remember(added.File, plan.ModDirectory);
            }
            foreach (var (_, file, modDirectory, _, _) in staged)
                undo.Remember(file, modDirectory);
            try
            {
                // Under the gate to the end, so what the write leaves (meta.json included) is what undo keeps as written.
                lock (Studio.Services.Project.ModFiles.Gate)
                {
                    // New files first, so a material written below never names a texture its mod lacks.
                    CommitFileAdditions(plans, backups, replaced);
                    foreach (var (temporary, file, modDirectory, relative, afterHash) in staged)
                    {
                        var beforeHash = replaced is null ? null : PreviewSource.Hash(File.ReadAllBytes(file));
                        var backup = backups?.Create(file, modDirectory, relative);
                        File.Move(temporary, file, true);
                        if (beforeHash is not null)
                            replaced!.Add(ReplacedFile(ModFolderOf(file, relative), modDirectory, relative, string.Empty, beforeHash, afterHash, backup));
                    }
                    undo.Written();
                    if (changed is not null)
                        undo.Listed(changed, describe is null ? replaced! : [.. replaced!.Select(describe)]);
                }
            }
            catch (Exception error)
            {
                IReadOnlyList<string> left;
                lock (Studio.Services.Project.ModFiles.Gate)
                    left = undo.Restore();
                if (left.Count > 0)
                    throw new IOException($"Writing stopped partway, and {string.Join(", ", left)} couldn't be restored. Restore them from backups.", error);
                throw;
            }
        }
        finally
        {
            foreach (var (temporary, _, _, _, _) in staged)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// Puts back what an apply wrote into mods (<see cref="PreviewWriteUndo"/>), such as when its fix mod couldn't be made, then
    /// reloads those mods and redraws the character. Returns the files it couldn't put back, as "mod: file".
    /// </summary>
    internal async Task<IReadOnlyList<string>> UndoAsync(PreviewWriteUndo undo, int objectIndex)
    {
        var mods = undo.Mods.ToList();
        IReadOnlyList<string> left;
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (Studio.Services.Project.ModFiles.Gate)
                left = undo.Restore();
        }
        finally
        {
            _exportGate.Release();
        }
        foreach (var mod in mods)
            await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(mod)).ConfigureAwait(false);
        await RedrawPreviewActorAsync(objectIndex).ConfigureAwait(false);
        return left;
    }

    /// <summary> The managed backups kept of a mod file a preview can write, newest first. </summary>
    internal IReadOnlyList<ManagedBackup> ManagedBackupsFor(PreviewSource source)
        => source.IsModFile ? _backups.List(source.ModDirectory, source.RelativePath) : [];

    /// <summary> For a backup a restore took of the file it replaced: when the backups it put back were made. </summary>
    internal DateTimeOffset? RestoredFrom(ManagedBackup backup)
    {
        try { return _backups.ReadRestoredFrom(_backups.Resolve(backup.TargetId, backup.Name)); }
        // Gone since it was listed (expired, cleared) or unreadable: a plain backup.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    /// Puts managed backups back over their mod files. Each file must still sit at its place in its
    /// registered mod. The current file is backed up first, so a restore can be undone the same way,
    /// then replaced; the mods are reloaded and the character redrawn.
    /// </summary>
    /// <param name="recheck">What to do after a file moved, such as "Measure the seams again".</param>
    internal async Task<IReadOnlyList<string>> RestorePreviewSourcesAsync(IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)> restores, int objectIndex,
        string recheck)
    {
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var targets = await RestoreTargetsAsync(restores, recheck).ConfigureAwait(false);
            RestoreFiles(_backups, targets, restores.Min(r => r.Backup.Created));
        }
        finally
        {
            _exportGate.Release();
        }

        var warnings = new List<string>();
        foreach (var mod in restores.Select(r => r.Source.ModDirectory).Distinct(StringComparer.OrdinalIgnoreCase))
            if (await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(mod)).ConfigureAwait(false) is { } reload)
                warnings.Add(reload.Message);
        if (await RedrawPreviewActorAsync(objectIndex).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
        return warnings;
    }

    /// <summary>
    /// Whether <see cref="RestorePreviewSourcesAsync"/> would find every file in its registered mod and every backup readable; writes
    /// nothing. Throws as the restore would.
    /// </summary>
    internal async Task CheckPreviewSourcesAsync(IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)> restores, string recheck)
        => _ = await RestoreTargetsAsync(restores, recheck).ConfigureAwait(false);

    /// <summary> Each restore's file, mod, path in the mod and backup file, checked as a restore needs them. </summary>
    private async Task<List<(string File, string ModDirectory, string RelativePath, string Backup)>> RestoreTargetsAsync(
        IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)> restores, string recheck)
    {
        var targets = new List<(string File, string ModDirectory, string RelativePath, string Backup)>();
        foreach (var (source, backup) in restores)
        {
            if (!source.IsModFile || !IsSafeModName(source.ModDirectory) || !IsSafeRelativeResourcePath(source.RelativePath))
                throw new IOException($"{source.Label} is not a writable mod file.");
            if (!string.Equals(_backups.Describe(source.ModDirectory, source.RelativePath).Id, backup.TargetId, StringComparison.Ordinal))
                throw new IOException($"The backup {backup.Name} doesn't belong to {source.Label}.");
            var scan = await _sources.ResolveModScanAsync(source.ModDirectory, source.ModStableId).ConfigureAwait(false)
                ?? throw new TextureConflictException($"The mod {source.ModName} is no longer registered in Penumbra.");
            var file = Path.GetFullPath(source.ActualPath);
            var root = scan.CandidateRoots.FirstOrDefault(candidate =>
                string.Equals(Path.GetFullPath(Path.Combine(candidate, source.RelativePath.Replace('/', Path.DirectorySeparatorChar))), file,
                    StringComparison.OrdinalIgnoreCase));
            if (root is null || !IsSafeModResourceFile(root, file) || !File.Exists(file))
                throw new TextureConflictException($"{source.Label} moved or is no longer part of its mod. {recheck}.");
            var backupPath = _backups.Resolve(backup.TargetId, backup.Name);
            if ((File.GetAttributes(backupPath) & FileAttributes.ReparsePoint) != 0 || new FileInfo(backupPath).Length == 0)
                throw new IOException($"The backup {backup.Name} can't be read.");
            targets.Add((file, source.ModDirectory, source.RelativePath, backupPath));
        }
        return targets;
    }

    /// <summary>
    /// Puts each backup back over its file, backing up the file first. The new backups are marked as a restore's (when
    /// the backups put back were made, <paramref name="restored"/>) once every file was replaced: Undo last save
    /// skips the saves a marked restore put back. A restore that stops part way marks the backups it made with the time
    /// it stopped instead: they are no save to undo, and the save it was putting back stays the next one Undo last save
    /// puts back. The backup of a file that couldn't be replaced goes again. Throws on the first failure.
    /// </summary>
    internal static void RestoreFiles(ModelBackupStore backups, IReadOnlyList<(string File, string ModDirectory, string RelativePath, string Backup)> targets,
        DateTimeOffset restored)
    {
        var madeAll = new List<string>();
        try
        {
            foreach (var (file, modDirectory, relativePath, backupPath) in targets)
            {
                var made = backups.Create(file, modDirectory, relativePath);
                var temporary = file + $".instant-edit-{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(backupPath, temporary, false);
                    File.Move(temporary, file, true);
                }
                catch
                {
                    // The file is as it was, so its new backup would only be read as one more save.
                    try { File.Delete(made); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }
                finally
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                madeAll.Add(made);
            }
        }
        catch
        {
            // Whatever stopped it (a backup, a copy or a move), the files already put back hold the save: unmarked,
            // their backups would read as the newest save.
            var stopped = DateTimeOffset.Now;
            foreach (var earlier in madeAll)
            {
                try { backups.WriteRestoredFrom(earlier, stopped); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        // Every file was put back: each backup is marked even when an earlier one's mark fails, and the first failure is thrown after.
        Exception? unmarked = null;
        foreach (var made in madeAll)
        {
            try { backups.WriteRestoredFrom(made, restored); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unmarked ??= e; }
        }
        if (unmarked != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unmarked);
    }

    /// <summary>
    /// Takes back the files a write added to mods (<see cref="HistoryUndoers.IsAdded"/>), then reloads the mods it changed and, when it
    /// changed any, redraws the character. Returns the warnings.
    /// </summary>
    /// <param name="at">When the write was made, which the backups of the removed files are marked with.</param>
    internal async Task<IReadOnlyList<string>> UndoAddedFilesAsync(IReadOnlyList<HistoryFile> added, DateTimeOffset at, int objectIndex)
    {
        var warnings = new List<string>();
        IReadOnlyList<string> mods;
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (undoWarnings, changed) = UndoAddedFiles(added, _backups, at);
            warnings.AddRange(undoWarnings);
            mods = changed;
        }
        finally
        {
            _exportGate.Release();
        }

        foreach (var mod in mods)
            if (await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(mod)).ConfigureAwait(false) is { } reload)
                warnings.Add(reload.Message);
        await LeaveFrameworkThread();
        if (mods.Count > 0 && await RedrawPreviewActorAsync(objectIndex).ConfigureAwait(false) is { } failed)
            warnings.Add(failed);
        await LeaveFrameworkThread();
        return warnings;
    }

    /// <summary> <see cref="CheckAddedFiles"/> with the writer's backup store. </summary>
    internal Task CheckAddedFilesAsync(IReadOnlyList<HistoryFile> added)
    {
        CheckAddedFiles(added, _backups);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether <see cref="UndoAddedFiles"/> can take every added file back; writes nothing. Throws as the undo would, and when
    /// <paramref name="backups"/> can't keep a backup of one: the undo would unmap them all and keep every file.
    /// </summary>
    internal static void CheckAddedFiles(IReadOnlyList<HistoryFile> added, ModelBackupStore backups)
    {
        List<(string Folder, string Path, HistoryFile File)> targets;
        lock (Studio.Services.Project.ModFiles.Gate)
            targets = AddedTargets(added);
        if (targets.Count > 0 && backups.UnavailableReason is { } reason)
            throw new IOException(reason);
        foreach (var (_, _, file) in targets)
        {
            try { _ = backups.Describe(file.ModDirectory, file.RelativePath); }
            catch (ArgumentException) { throw new IOException($"{Path.GetFileName(file.RelativePath)} can't be backed up."); }
        }
    }

    /// <summary>
    /// Takes back files a write added: per mod, every mapping of an added file's game path to it goes (in the default files, each option and
    /// each container), then each added file nothing in the mod maps any more is backed up (the backup marked with <paramref name="at"/>, as
    /// a restore's are) and deleted, with the folders it leaves empty up to the mod's folder. A file another mapping still uses stays, as
    /// does a link. A file already gone, or one whose mod's folder is gone, is done. Returns a warning for each file that couldn't be
    /// deleted, and the mods it changed.
    /// </summary>
    internal static (IReadOnlyList<string> Warnings, IReadOnlyList<string> Changed) UndoAddedFiles(IReadOnlyList<HistoryFile> added,
        ModelBackupStore? backups, DateTimeOffset at)
    {
        var warnings = new List<string>();
        var changed = new List<string>();
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            foreach (var mod in AddedTargets(added).GroupBy(target => target.Folder, StringComparer.OrdinalIgnoreCase))
            {
                var before = MappedFilesWhere(mod.Key, _ => true);
                var unmapped = mod.Any(target => before.Any(mapping => SameGamePath(mapping.GamePath, target.File.GamePath) &&
                                                                       SameModFile(mapping.RelativePath, target.File.RelativePath)));
                RemoveAnimationResourceMappings(mod.Key, [.. mod.Select(target => (target.File.GamePath, target.File.RelativePath))]);
                var mapped = MappedFilesWhere(mod.Key, _ => true).Select(mapping => ModFileKey(mapping.RelativePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var deleted = false;
                foreach (var (folder, path, file) in mod)
                {
                    if (mapped.Contains(ModFileKey(file.RelativePath)) || !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    var name = $"{file.ModDirectory}: {Path.GetFileName(path)}";
                    if (backups is not null)
                    {
                        string backup;
                        try { backup = backups.Create(path, file.ModDirectory, file.RelativePath); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            warnings.Add($"{name} couldn't be backed up, so it was kept. Nothing maps it now.");
                            continue;
                        }
                        // Unmarked, the backup only reads as one more save of a file that is gone.
                        try { backups.WriteRestoredFrom(backup, at); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                    if (DeleteAdded(folder, path))
                        deleted = true;
                    else
                        warnings.Add($"{name} couldn't be deleted. Nothing maps it now.");
                }
                if (unmapped || deleted)
                    changed.Add(mod.First().File.ModDirectory);
            }
        }
        return (warnings, changed);
    }

    /// <summary> A mod-relative file as meta.json's mappings are compared: forward slashes, no leading "/" or "./". </summary>
    private static string ModFileKey(string relative)
    {
        var key = relative.Replace('\\', '/').Trim().TrimStart('/');
        while (key.StartsWith("./", StringComparison.Ordinal))
            key = key[2..].TrimStart('/');
        return key;
    }

    private static bool SameModFile(string first, string second) => string.Equals(ModFileKey(first), ModFileKey(second), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Each added file with its mod's folder and full path, checked: refuses when a mod's meta.json can't be read, another mod now sits in
    /// its folder, or a path is unsafe. A mod whose folder is gone has nothing left to take back, so its files are left out.
    /// </summary>
    private static List<(string Folder, string Path, HistoryFile File)> AddedTargets(IReadOnlyList<HistoryFile> added)
    {
        var targets = new List<(string, string, HistoryFile)>();
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in added)
        {
            var name = file.ModName.Length > 0 ? file.ModName : file.ModDirectory;
            var relative = file.RelativePath.Replace('\\', '/');
            if (!IsSafeModName(file.ModDirectory) || !IsSafeRelativeResourcePath(relative) || file.ModRoot.Length == 0)
                throw new IOException($"{Path.GetFileName(relative)} is not a writable mod file.");
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(file.ModRoot, file.ModDirectory)));
            if (!Directory.Exists(folder))
                continue;
            if (read.Add(folder))
            {
                try { LoadV4ModMetadata(folder); }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"The meta.json of {name} can't be read.", e);
                }
            }
            if (file.ModStableId is { } id && ReadModStableIdentifier(folder) != id)
                throw new IOException($"Another mod is now in the folder of {name}.");
            var path = Path.GetFullPath(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathWithin(path, folder) || HasReparsePointInPath(folder, Path.GetDirectoryName(path)!))
                throw new IOException($"{Path.GetFileName(relative)} is outside {name}'s folder.");
            targets.Add((folder, path, file with { RelativePath = relative }));
        }
        return targets;
    }

    /// <summary> Deletes an added file and the folders between it and the mod's folder that are empty then; false when the file stayed. </summary>
    private static bool DeleteAdded(string folder, string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        try
        {
            for (var current = Path.GetDirectoryName(path); current != null && IsPathWithin(current, folder) &&
                 !string.Equals(Path.TrimEndingDirectorySeparator(current), folder, StringComparison.OrdinalIgnoreCase);
                 current = Path.GetDirectoryName(current))
            {
                if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                    Directory.EnumerateFileSystemEntries(current).Any())
                    break;
                Directory.Delete(current);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind holds nothing.
        }
        return true;
    }

    private async Task<string?> RedrawPreviewActorAsync(int objectIndex)
    {
        var (failure, warning) = await RedrawActorAsync(objectIndex).ConfigureAwait(false);
        return failure ?? warning;
    }

    /// <summary> Redraws the character and what the player owns: Failure when the character's own redraw failed, else the owned objects' warnings. </summary>
    private Task<(string? Failure, string? Warning)> RedrawActorAsync(int objectIndex)
        => _framework.RunOnFrameworkThread<(string?, string?)>(() =>
        {
            try
            {
                if (_objects.LocalPlayer?.ObjectIndex != objectIndex)
                    _redrawObject.Invoke(objectIndex);
            }
            catch (Exception e)
            {
                _log.Warning(e, "Could not redraw the character after a preview mod change.");
                return ("The character could not be redrawn; redraw it in Penumbra.", null);
            }
            return (null, _activation.RedrawPlayerOwnedEntitiesOnFramework());
        });
}

/// <summary> The mod files an apply changes, as they were before it, so a failure partway can put them all back. </summary>
internal sealed class PreviewWriteUndo
{
    private readonly List<(string File, string ModDirectory, byte[]? Before)> _files = [];
    private readonly List<string> _folders = [];
    // What the finished write left in each file (null: no file), so a change made since is kept.
    private Dictionary<string, byte[]?>? _written;
    // The files the finished write put on a history list, taken off again when it is put back.
    private readonly List<(ICollection<HistoryFile> List, HistoryFile File)> _listed = [];

    /// <summary> Whether nothing is remembered. </summary>
    public bool IsEmpty => _files.Count == 0;

    /// <summary> The mods of the remembered files. </summary>
    public IEnumerable<string> Mods => _files.Select(file => file.ModDirectory).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary> Keeps <paramref name="file"/> as it is now, or that it isn't there yet; once per file. </summary>
    public void Remember(string file, string modDirectory)
    {
        file = Path.GetFullPath(file);
        if (_files.Any(known => string.Equals(known.File, file, StringComparison.OrdinalIgnoreCase)))
            return;
        var exists = File.Exists(file);
        _files.Add((file, modDirectory, exists ? File.ReadAllBytes(file) : null));
        if (exists)
            return;
        // The folders a new file will need that aren't there yet: only those are removed again.
        for (var folder = Path.GetDirectoryName(file); !string.IsNullOrEmpty(folder) && !Directory.Exists(folder); folder = Path.GetDirectoryName(folder))
            if (!_folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                _folders.Add(folder);
    }

    /// <summary> Keeps what the finished write left in every remembered file; from then on, Restore leaves a file that changed since. </summary>
    public void Written()
        => _written = _files.ToDictionary(known => known.File, known => File.Exists(known.File) ? File.ReadAllBytes(known.File) : null,
            StringComparer.OrdinalIgnoreCase);

    /// <summary> Adds the finished write's <paramref name="files"/> to <paramref name="list"/>; <see cref="Restore"/> takes them off again. </summary>
    public void Listed(ICollection<HistoryFile> list, IReadOnlyList<HistoryFile> files)
    {
        foreach (var file in files)
        {
            list.Add(file);
            _listed.Add((list, file));
        }
    }

    /// <summary>
    /// Puts every remembered file back as it was, the last remembered first: a file that wasn't there is removed, one that changed
    /// is written back. After <see cref="Written"/>, a file that changed since the write (such as a Studio save of meta.json) is
    /// left as it is, with the new files of its mod. Forgets them all; returns the ones it couldn't put back, as "mod: file".
    /// </summary>
    public IReadOnlyList<string> Restore()
    {
        var left = new List<string>();
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keptMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_written is not null)
            foreach (var (file, mod, before) in _files)
            {
                try
                {
                    var now = File.Exists(file) ? File.ReadAllBytes(file) : null;
                    if (Same(now, before) || Same(now, _written.GetValueOrDefault(file)))
                        continue;
                    changed.Add(file);
                    if (string.Equals(Path.GetFileName(file), "meta.json", StringComparison.OrdinalIgnoreCase))
                        keptMods.Add(mod);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        for (var i = _files.Count - 1; i >= 0; i--)
        {
            var (file, mod, before) = _files[i];
            if (changed.Contains(file))
            {
                left.Add($"{mod}: {Path.GetFileName(file)} (changed since)");
                continue;
            }
            // The mod's meta.json is kept, and it may map them.
            if (before is null && keptMods.Contains(mod))
                continue;
            try
            {
                if (before is null)
                {
                    if (File.Exists(file))
                        File.Delete(file);
                }
                else if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(before))
                {
                    var temporary = file + $".instant-edit-{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllBytes(temporary, before);
                        File.Move(temporary, file, true);
                    }
                    finally
                    {
                        if (File.Exists(temporary))
                            File.Delete(temporary);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                left.Add($"{mod}: {Path.GetFileName(file)}");
            }
        }
        // The folders the new files needed, deepest first, only while empty.
        foreach (var folder in _folders.OrderByDescending(folder => folder.Length))
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // Put back, the write is no save of the history's.
        foreach (var (list, file) in _listed)
            list.Remove(file);
        _files.Clear();
        _folders.Clear();
        _listed.Clear();
        _written = null;
        return left;
    }

    private static bool Same(byte[]? first, byte[]? second)
        => first is null ? second is null : second is not null && first.AsSpan().SequenceEqual(second);
}
