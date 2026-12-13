using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using static InstantEdit.Services.PenumbraMods.FrameworkThread;
using static InstantEdit.Services.PenumbraMods.ModFiles;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The physics builder's mod after a save: where it is, the file now mapped, and anything to report. <paramref name="Replaced"/> is the
/// one file a save into the existing mod replaced and backed up; null for a new mod, or when it replaced none, several or kept no backup.
/// </summary>
internal sealed record PhysicsModSaved(string Directory, Guid Identifier, string RelativePath, bool Created, string CollectionName,
    IReadOnlyList<string> Warnings, PhysicsModReplaced? Replaced = null);

/// <summary> A builder mod's file a save replaced: its mod-relative path with forward slashes, its SHA256 hex and its backup's full path. </summary>
internal sealed record PhysicsModReplaced(string RelativePath, string Hash, string Backup);

/// <summary> A copy a save kept of a file before replacing it: the file's SHA256 hex and the copy's full path. </summary>
internal sealed record ModFileBackup(string Hash, string Path);

/// <summary>
/// A physics file saved into the mod it came from: the mod's folder, the game path, and the mod-relative
/// files its options mapped before (<paramref name="OldRelative"/>) and map now, both with forward slashes.
/// <paramref name="CreatedFile"/> says the save wrote the new file where none was, so an undo may delete it.
/// A save into a hair's mod (<see cref="PhysicsModService.WriteIntoHairMod"/>) has no one old file: <paramref name="Mappings"/>
/// holds each mapping it set and what that held before.
/// A save into one of the builder's own mods that replaced a version (<see cref="PhysicsModService.ResaveEdit"/>) has
/// <paramref name="OldHash"/>, the old file's SHA256 hex, and <paramref name="OldBackup"/>, where its copy was kept: the save deleted
/// the old file, so its undo writes it back from the copy, and keeps the new file (its number is never used again).
/// </summary>
internal sealed record PhysicsOwnerEdit(string ModDirectory, string GamePath, string OldRelative, string NewRelative, bool CreatedFile,
    IReadOnlyList<PhysicsHairMapping>? Mappings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OldHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OldBackup = null);

/// <summary> A game path mapping a hair save set in one option (<see cref="EstEntryService.EstContainers"/> key): <paramref name="Old"/> is the file it held, null when it was added. </summary>
internal sealed record PhysicsHairMapping(string Container, string Key, string? Old);

/// <summary>
/// The physics builder's own mods, one per name you save under, whose default option maps each race's
/// body physics file. Every save writes a new file name (the game never reads a path it already loaded
/// again) and removes the mod's older ones; the mod is enabled above every other enabled mod in the character's collection.
/// The same single-file mods hold other <see cref="ModFileKind"/>s too (head tracking's skeleton parameters).
/// </summary>
internal sealed class PhysicsModService
{
    private readonly PenumbraIpc _ipc;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly SemaphoreSlim _exportGate;
    private readonly ModActivation _activation;
    private readonly TrySetMod _trySetMod;
    private readonly Func<string?> _author;

    public PhysicsModService(PenumbraIpc ipc, IFramework framework, IPluginLog log, SemaphoreSlim exportGate, ModActivation activation,
        Func<string?>? author = null)
    {
        _author = author ?? (() => null);
        _ipc = ipc;
        _framework = framework;
        _log = log;
        _exportGate = exportGate;
        _activation = activation;
        _trySetMod = ipc.TrySetMod;
    }

    internal const string PhysicsFolder = "physics";

    /// <summary> Matches "phy_c0801b0001.3.phyb" for physics: a saved copy's version number. </summary>
    private static Regex FileVersion(ModFileKind kind) =>
        new($@"\.(?<n>\d{{1,9}}){Regex.Escape(kind.Extension)}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <inheritdoc cref="SaveFileModAsync"/>
    internal Task<PhysicsModSaved> SavePhysicsModAsync(string? directory, Guid identifier, string name, string description,
        string gamePath, byte[] bytes, int objectIndex, CancellationToken token, Func<string, ModFileBackup?>? keep = null, int floor = 0)
        => SaveFileModAsync(ModFileKind.Physics, directory, identifier, name, description, gamePath, bytes, objectIndex, token, keep, floor);

    /// <summary> The version number of a saved copy's relative path ("physics/phy_c0801b0001.3.phyb" is 3), or 0 when it has none. </summary>
    internal static int FileNumber(ModFileKind kind, string relative)
        => FileVersion(kind).Match(Path.GetFileName(relative)) is { Success: true } match &&
           int.TryParse(match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;

    /// <summary>
    /// Writes <paramref name="bytes"/> as the file for <paramref name="gamePath"/> into the mod
    /// at <paramref name="directory"/> when it is still the mod with <paramref name="identifier"/>, or
    /// into a new mod named <paramref name="name"/> otherwise (refused when another mod has that name). Then reloads or adds the mod and enables
    /// it one above the highest other enabled mod in the collection of the object at <paramref name="objectIndex"/>.
    /// Doesn't redraw. A save into the existing mod first hands the file it replaces to <paramref name="keep"/>, and numbers its file
    /// after <paramref name="floor"/> too (<see cref="UpdateModFiles(ModFileKind, string, string, byte[], Func{string, ModFileBackup?}?, out PhysicsModReplaced?, int)"/>).
    /// </summary>
    internal async Task<PhysicsModSaved> SaveFileModAsync(ModFileKind kind, string? directory, Guid identifier, string name, string description,
        string gamePath, byte[] bytes, int objectIndex, CancellationToken token, Func<string, ModFileBackup?>? keep = null, int floor = 0)
    {
        gamePath = NormalizeGamePath(gamePath);
        if (!IsSafeGameResourcePath(gamePath, kind.Extension) || bytes.Length == 0 || bytes.Length > kind.MaxBytes)
            throw new InvalidDataException($"The {kind.Noun} file to save is invalid.");
        var collection = await _ipc.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable. Try again once your character is loaded.");

        string? root;
        string modDirectory;
        string relative;
        bool created;
        PhysicsModReplaced? replaced = null;
        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            (root, var listed) = await _framework.RunOnFrameworkThread(() => (_ipc.GetModDirectory(), _ipc.TryGetModList(out var mods) ? mods : null)).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new IOException("Penumbra's mod folder is unavailable.");
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Penumbra's mod folder can't be a linked folder.");
            await LeaveFrameworkThread();

            // The mod renamed in Penumbra keeps its identifier, so saves follow it to its new folder.
            if (FindPhysicsModFolder(root, directory, identifier, listed?.Keys) is { } existing)
            {
                modDirectory = existing;
                relative = UpdateModFiles(kind, Path.Combine(root, existing), gamePath, bytes, keep, out replaced, floor);
                created = false;
            }
            else
            {
                var modList = listed ?? throw new IOException("Could not retrieve the Penumbra mod list.");
                if (!IsSafeNewModName(name))
                    throw new InvalidDataException($"\"{name}\" isn't a valid mod name.");
                // The name you typed is the mod's: one another mod has is refused rather than numbered.
                if (modList.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ||
                    modList.Values.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)) ||
                    Directory.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name)))
                    throw new IOException($"Another mod is already called {name}. Pick another name.");
                modDirectory = name;
                var target = Path.GetFullPath(Path.Combine(root, modDirectory));
                if (!IsPathWithin(target, root))
                    throw new IOException("The new mod folder is outside Penumbra's mod folder.");
                var staging = Path.Combine(root, $".instant-edit-{kind.Folder}-{Guid.NewGuid():N}.tmp");
                try
                {
                    Directory.CreateDirectory(staging);
                    relative = CreateModFiles(kind, staging, modDirectory, description, gamePath, bytes, _author());
                    token.ThrowIfCancellationRequested();
                    Directory.Move(staging, target);
                }
                finally
                {
                    if (Directory.Exists(staging))
                        TryDeleteMashupNamespace(root, staging);
                }
                created = true;
            }
        }
        finally
        {
            _exportGate.Release();
        }

        // Read here on the thread pool: an await on the framework thread would continue there.
        var newIdentifier = ReadModStableIdentifier(Path.Combine(root, modDirectory)) ?? Guid.Empty;
        var warnings = new List<string>();
        if (created)
        {
            if (await _activation.AddNewModAsync(modDirectory).ConfigureAwait(false) is { } added)
                warnings.Add(added.Message);
        }
        else if (await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(modDirectory)).ConfigureAwait(false) is { } reload)
            warnings.Add(reload.Message);
        var configure = await _activation.ConfigureModForCollectionAsync(modDirectory, collection.Id, collection.Name, redraw: false).ConfigureAwait(false);
        if (!configure.Success)
            warnings.Add(configure.Message);
        warnings.AddRange(configure.WarningList);
        return new PhysicsModSaved(modDirectory, newIdentifier, relative, created, collection.Name, warnings, replaced);
    }

    /// <summary>
    /// The edit a save history row takes back for a builder save into <paramref name="gamePath"/>: the save replaced one backed-up file in
    /// the existing mod, so its undo writes that file back from the copy and maps it again. Null for a save that made a new mod, or that
    /// replaced no file or kept no copy of it: such a save gets no row.
    /// </summary>
    internal static PhysicsOwnerEdit? ResaveEdit(PhysicsModSaved saved, string gamePath)
        => saved.Created || saved.Replaced is not { Hash.Length: > 0, Backup.Length: > 0, RelativePath.Length: > 0 } replaced
            ? null
            : new PhysicsOwnerEdit(saved.Directory, NormalizeGamePath(gamePath), replaced.RelativePath, ModRelative(saved.RelativePath), true,
                OldHash: replaced.Hash, OldBackup: replaced.Backup);

    /// <summary>
    /// Drops <paramref name="gamePath"/> from the mod at <paramref name="directory"/> (followed by its identifier when renamed)
    /// and reloads it in Penumbra. Removed is false when the mod is gone or didn't map the path.
    /// </summary>
    internal async Task<(bool Removed, string? Warning)> RemoveFileModAsync(ModFileKind kind, string directory, Guid identifier, string gamePath)
    {
        gamePath = NormalizeGamePath(gamePath);
        var root = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
        await LeaveFrameworkThread();
        if (string.IsNullOrWhiteSpace(root) || await FindPhysicsModAsync(directory, identifier).ConfigureAwait(false) is not { } found)
            return (false, null);
        bool removed;
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try { removed = RemoveModFile(kind, Path.Combine(root, found), gamePath); }
        finally { _exportGate.Release(); }
        if (!removed)
            return (false, null);
        var reload = await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(found)).ConfigureAwait(false);
        return (true, reload?.Message);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> into the mod at <paramref name="modDirectory"/> for <paramref name="gamePath"/>, in place of
    /// <paramref name="oldFile"/> wherever an option maps it (<see cref="WriteIntoOwner"/>), and reloads the mod in Penumbra.
    /// The mod's settings in the collection stay as they are. Doesn't redraw.
    /// </summary>
    internal async Task<(PhysicsOwnerEdit Edit, IReadOnlyList<string> Warnings)> SaveIntoOwnerAsync(string modDirectory, string gamePath, string oldFile,
        byte[] bytes, CancellationToken token)
    {
        gamePath = NormalizeGamePath(gamePath);
        if (!IsSafeGameResourcePath(gamePath, ModFileKind.Physics.Extension) || bytes.Length == 0 || bytes.Length > ModFileKind.Physics.MaxBytes)
            throw new InvalidDataException("The physics file to save is invalid.");
        if (!IsSafeModName(modDirectory) || !Path.IsPathFullyQualified(oldFile))
            throw new IOException(OwnerChanged);
        PhysicsOwnerEdit edit;
        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var directory = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
            await LeaveFrameworkThread();
            var folder = Path.Combine(CheckedModRoot(directory), modDirectory);
            var old = Path.GetFullPath(oldFile);
            if (!Directory.Exists(folder) || !IsPathWithin(old, folder))
                throw new IOException(OwnerChanged);
            token.ThrowIfCancellationRequested();
            edit = WriteIntoOwner(folder, modDirectory, gamePath, Path.GetRelativePath(folder, old).Replace('\\', '/'), bytes);
        }
        finally
        {
            _exportGate.Release();
        }
        var reload = await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(edit.ModDirectory)).ConfigureAwait(false);
        return (edit, reload is null ? [] : [reload.Message]);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> into the hair's mod at <paramref name="modDirectory"/> for <paramref name="gamePath"/>, in every option
    /// that maps the hair model <paramref name="modelFile"/> (<see cref="WriteIntoHairMod"/>), and reloads the mod in Penumbra. Doesn't redraw.
    /// </summary>
    internal async Task<(PhysicsOwnerEdit Edit, IReadOnlyList<string> Warnings)> SaveIntoHairModAsync(string modDirectory, string gamePath, string modelFile,
        byte[] bytes, CancellationToken token)
    {
        gamePath = NormalizeGamePath(gamePath);
        if (!IsSafeGameResourcePath(gamePath, ModFileKind.Physics.Extension) || bytes.Length == 0 || bytes.Length > ModFileKind.Physics.MaxBytes)
            throw new InvalidDataException("The physics file to save is invalid.");
        if (!IsSafeModName(modDirectory) || !Path.IsPathFullyQualified(modelFile))
            throw new IOException(OwnerChanged);
        PhysicsOwnerEdit edit;
        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var directory = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
            await LeaveFrameworkThread();
            var folder = Path.Combine(CheckedModRoot(directory), modDirectory);
            var model = Path.GetFullPath(modelFile);
            if (!Directory.Exists(folder) || !IsPathWithin(model, folder))
                throw new IOException(OwnerChanged);
            token.ThrowIfCancellationRequested();
            edit = WriteIntoHairMod(folder, modDirectory, gamePath, Path.GetRelativePath(folder, model).Replace('\\', '/'), bytes);
        }
        finally
        {
            _exportGate.Release();
        }
        var reload = await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(edit.ModDirectory)).ConfigureAwait(false);
        return (edit, reload is null ? [] : [reload.Message]);
    }

    /// <summary>
    /// Puts the mod's old file back (<see cref="UndoOwnerEdit"/>) and reloads the mod in Penumbra. Doesn't redraw.
    /// <paramref name="backupFolder"/> is the cache's backup folder as it is now, where a re-save's copy is looked for first.
    /// </summary>
    internal async Task<IReadOnlyList<string>> UndoOwnerAsync(PhysicsOwnerEdit edit, string? backupFolder = null)
    {
        if (!IsSafeModName(edit.ModDirectory))
            throw new IOException(OwnerChanged);
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var directory = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
            await LeaveFrameworkThread();
            var folder = Path.Combine(CheckedModRoot(directory), edit.ModDirectory);
            if (!Directory.Exists(folder))
                throw new IOException(OwnerChanged);
            UndoOwnerEdit(folder, edit, backupFolder);
        }
        finally
        {
            _exportGate.Release();
        }
        var reload = await _framework.RunOnFrameworkThread(() => _activation.ReloadModOnFramework(edit.ModDirectory)).ConfigureAwait(false);
        return reload is null ? [] : [reload.Message];
    }

    /// <summary>
    /// Why <see cref="UndoOwnerAsync"/> would refuse the edit whatever is undone before it: the mod's folder is gone. Null otherwise. Whether
    /// the files it points back at are there and an option still maps its new file is left to <see cref="UndoOwnerEdit"/>, which refuses
    /// before writing: undoing a newer save of the same file, or a Mod Browser delete of the old file, first changes both. Writes nothing.
    /// </summary>
    internal async Task<string?> UndoOwnerRefusalAsync(PhysicsOwnerEdit edit)
    {
        if (!IsSafeModName(edit.ModDirectory))
            return OwnerChanged;
        var directory = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
        await LeaveFrameworkThread();
        return Directory.Exists(Path.Combine(CheckedModRoot(directory), edit.ModDirectory)) ? null : OwnerChanged;
    }

    /// <summary> Penumbra's mod directory as a full path, refused as <see cref="SaveFileModAsync"/> refuses it: missing, or a linked folder. </summary>
    private static string CheckedModRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new IOException("Penumbra's mod folder is unavailable.");
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Penumbra's mod folder can't be a linked folder.");
        return root;
    }

    /// <summary> Writes a new physics mod's file and metadata into an empty folder; returns the file's relative path. </summary>
    internal static string CreatePhysicsModFiles(string folder, string name, string description, string gamePath, byte[] bytes,
        string? author = null)
        => CreateModFiles(ModFileKind.Physics, folder, name, description, gamePath, bytes, author);

    /// <summary> Writes a new mod's file and metadata into an empty folder; returns the file's relative path. </summary>
    internal static string CreateModFiles(ModFileKind kind, string folder, string name, string description, string gamePath, byte[] bytes,
        string? author = null)
    {
        var relative = RelativePath(kind, gamePath, 1);
        WriteModFile(kind, folder, relative, bytes);
        WriteJsonAtomic(Path.Combine(folder, "meta.json"), CreateV4ModMetadata(name, AuthorOrDefault(author), description, "",
            new JsonObject
            {
                ["Files"] = new JsonObject { [gamePath] = relative.Replace('/', '\\') },
                ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = new JsonArray(),
            }));
        return relative;
    }

    /// <summary>
    /// Maps <paramref name="gamePath"/> to a new file in the mod's default option, numbered after the
    /// mod's files for it, and deletes the older physics files no entry maps any more.
    /// </summary>
    internal static string UpdatePhysicsModFiles(string folder, string gamePath, byte[] bytes)
        => UpdateModFiles(ModFileKind.Physics, folder, gamePath, bytes);

    /// <inheritdoc cref="UpdatePhysicsModFiles"/>
    internal static string UpdateModFiles(ModFileKind kind, string folder, string gamePath, byte[] bytes)
        => UpdateModFiles(kind, folder, gamePath, bytes, null, out _);

    /// <summary>
    /// Maps <paramref name="gamePath"/> to a new file in the mod's default option, numbered after the mod's files for it on disk, and
    /// deletes the kind's files the mapping held before and the other numbered files of the game path's name that nothing maps any more
    /// (an undo leaves its save's file: the game keeps a path's file once loaded, so a number is never written twice).
    /// Before writing anything, each file the mapping held that is in the mod goes to <paramref name="keep"/>, which copies it and gives
    /// the copy, or null. A <paramref name="keep"/> that throws or gives null never stops the save. <paramref name="replaced"/> is the file
    /// replaced when the mapping held exactly one and <paramref name="keep"/> copied it; null otherwise. The new number is also past
    /// <paramref name="floor"/>, the highest a save wrote into the mod before, so a file deleted since (a Mod Browser clean-up of what an
    /// undo left) doesn't bring its number back.
    /// </summary>
    internal static string UpdateModFiles(ModFileKind kind, string folder, string gamePath, byte[] bytes, Func<string, ModFileBackup?>? keep,
        out PhysicsModReplaced? replaced, int floor = 0)
    {
        // meta.json is read and written as one step under the gate Studio's writers take too; the one
        // file written in between is small.
        lock (Studio.Services.Project.ModFiles.Gate)
            return UpdateModFilesLocked(kind, folder, gamePath, bytes, keep, out replaced, floor);
    }

    private static string UpdateModFilesLocked(ModFileKind kind, string folder, string gamePath, byte[] bytes, Func<string, ModFileBackup?>? keep,
        out PhysicsModReplaced? replaced, int floor)
    {
        var meta = LoadV4ModMetadata(folder);
        if (meta["DefaultData"] is not JsonObject defaults)
            meta["DefaultData"] = defaults = new JsonObject { ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() };
        if (defaults["Files"] is not JsonObject files)
            defaults["Files"] = files = new JsonObject();

        var previous = files.Where(pair => SameGamePath(pair.Key, gamePath)).Select(pair => (pair.Key, Value: JsonString(pair.Value))).ToList();
        replaced = keep is null ? null : KeepPrevious(folder, previous.Select(pair => pair.Value), keep);

        var kindFolder = Path.Combine(folder, kind.Folder);
        var stem = Path.GetFileNameWithoutExtension(gamePath);
        var version = FileVersion(kind);
        var used = Directory.Exists(kindFolder)
            ? Directory.EnumerateFiles(kindFolder, stem + ".*" + kind.Extension).Select(file => version.Match(Path.GetFileName(file)))
                .Where(match => match.Success).Select(match => int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max()
            : 0;
        var relative = RelativePath(kind, gamePath, Math.Max(used, floor) + 1);
        WriteModFile(kind, folder, relative, bytes);

        foreach (var (key, _) in previous)
            files.Remove(key);
        files[gamePath] = relative.Replace('/', '\\');
        TouchV4ModMetadata(meta);
        WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
        DeleteUnmapped(kind, folder, meta, previous.Select(pair => pair.Value).Concat(NumberedFiles(kind, folder, stem)));
        return relative;
    }

    /// <summary>
    /// Hands each file of <paramref name="values"/> (relative paths a mapping held) that is in the mod to <paramref name="keep"/>; the one
    /// replaced when they name exactly one file and it was kept, else null. A <paramref name="keep"/> that throws counts as not kept.
    /// </summary>
    private static PhysicsModReplaced? KeepPrevious(string folder, IEnumerable<string?> values, Func<string, ModFileBackup?> keep)
    {
        var distinct = values.OfType<string>().Select(ModRelative).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        PhysicsModReplaced? kept = null;
        foreach (var relative in distinct)
        {
            ModFileBackup? copy;
            try
            {
                if (InFolder(folder, relative) is not { } path || !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    continue;
                copy = keep(path);
            }
            catch (Exception)
            {
                // The save goes ahead without a copy, so without a history row.
                copy = null;
            }
            if (copy is { Hash.Length: > 0, Path.Length: > 0 })
                kept = new PhysicsModReplaced(relative, copy.Hash, copy.Path);
        }
        return distinct.Count == 1 ? kept : null;
    }

    /// <summary> The kind's numbered files of <paramref name="stem"/> in the mod ("physics/phy_c0801b0001.3.phyb"), as relative paths. </summary>
    private static IEnumerable<string> NumberedFiles(ModFileKind kind, string folder, string stem)
    {
        var kindFolder = Path.Combine(folder, kind.Folder);
        if (!Directory.Exists(kindFolder))
            return [];
        var version = FileVersion(kind);
        try
        {
            return Directory.EnumerateFiles(kindFolder, stem + ".*" + kind.Extension).Select(Path.GetFileName).OfType<string>()
                .Where(name => version.Match(name) is { Success: true } match &&
                               string.Equals(name, stem + "." + match.Groups["n"].Value + kind.Extension, StringComparison.OrdinalIgnoreCase))
                .Select(name => kind.Folder + "/" + name)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Drops <paramref name="gamePath"/> from the mod's default option and deletes its file when nothing maps it any more;
    /// true when there was a mapping to drop.
    /// </summary>
    internal static bool RemoveModFile(ModFileKind kind, string folder, string gamePath)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(folder);
            if (meta["DefaultData"] is not JsonObject defaults || defaults["Files"] is not JsonObject files)
                return false;
            var previous = files.Where(pair => SameGamePath(pair.Key, gamePath)).Select(pair => (pair.Key, Value: JsonString(pair.Value))).ToList();
            if (previous.Count == 0)
                return false;
            foreach (var (key, _) in previous)
                files.Remove(key);
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
            DeleteUnmapped(kind, folder, meta, previous.Select(pair => pair.Value));
            return true;
        }
    }

    private const string OwnerChanged = "This mod changed. Read your character again.";

    /// <summary>
    /// Whether some option of the mod at <paramref name="folder"/> (its default data, a group's option or container) maps
    /// <paramref name="gamePath"/> to the mod-relative file <paramref name="relative"/>. A file swap doesn't count.
    /// </summary>
    internal static bool OwnerMaps(string folder, string gamePath, string relative)
        => OwnerMappings(LoadV4ModMetadata(folder), gamePath, relative).Count > 0;

    /// <summary>
    /// Saves <paramref name="bytes"/> into the mod at <paramref name="folder"/> as a new file named after its content, in the game
    /// path's folder (<see cref="HairSkeletonFiles.ContentPath"/>: the game keeps a path's file once loaded), and points every option
    /// that maps <paramref name="gamePath"/> to <paramref name="oldRelative"/> at it. The old file stays, for <see cref="UndoOwnerEdit"/>.
    /// Refused, writing nothing, when no option maps that file any more.
    /// </summary>
    internal static PhysicsOwnerEdit WriteIntoOwner(string folder, string modDirectory, string gamePath, string oldRelative, byte[] bytes)
    {
        gamePath = NormalizeGamePath(gamePath);
        if (!IsSafeGameResourcePath(gamePath, ModFileKind.Physics.Extension))
            throw new InvalidDataException("The physics file to save is invalid.");
        oldRelative = ModRelative(oldRelative);
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(folder);
            var mappings = OwnerMappings(meta, gamePath, oldRelative);
            if (mappings.Count == 0)
                throw new IOException(OwnerChanged);
            var relative = HairSkeletonFiles.ContentPath(gamePath, bytes);
            // A file with this content may be there already (an older save, the hair export): an undo keeps it.
            var target = InFolder(folder, relative);
            var created = target != null && !File.Exists(target);
            try
            {
                WriteModFile(ModFileKind.Physics, folder, relative, bytes);
                foreach (var (files, key) in mappings)
                    files[key] = relative.Replace('/', '\\');
                TouchV4ModMetadata(meta);
                WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
            }
            catch
            {
                // Nothing maps the new file without the new meta.json: it would only be left in the mod.
                if (created)
                    DeleteCreated(folder, target!);
                throw;
            }
            return new PhysicsOwnerEdit(modDirectory, gamePath, oldRelative, relative, created);
        }
    }

    /// <summary>
    /// Saves <paramref name="bytes"/> into the hair's mod at <paramref name="folder"/> as a new file named after its content
    /// (<see cref="HairSkeletonFiles.ContentPath"/>), mapped at <paramref name="gamePath"/> in every option that maps the hair model
    /// <paramref name="modelRelative"/>: added where the option maps no file there, else in place of the one it maps. Refused,
    /// writing nothing, when no option maps the model any more.
    /// </summary>
    internal static PhysicsOwnerEdit WriteIntoHairMod(string folder, string modDirectory, string gamePath, string modelRelative, byte[] bytes)
    {
        gamePath = NormalizeGamePath(gamePath);
        if (!IsSafeGameResourcePath(gamePath, ModFileKind.Physics.Extension))
            throw new InvalidDataException("The physics file to save is invalid.");
        var model = ModRelative(modelRelative);
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(folder);
            var users = EstEntryService.EstContainers(meta)
                .Where(container => container.Data["Files"] is JsonObject files && files.Any(pair => JsonString(pair.Value) is { } value &&
                    string.Equals(ModRelative(value), model, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (users.Count == 0)
                throw new IOException(OwnerChanged);
            var relative = HairSkeletonFiles.ContentPath(gamePath, bytes);
            var target = InFolder(folder, relative);
            var created = target != null && !File.Exists(target);
            var mappings = new List<PhysicsHairMapping>();
            foreach (var container in users)
            {
                var files = (JsonObject)container.Data["Files"]!;
                var keys = files.Where(pair => SameGamePath(pair.Key, gamePath)).Select(pair => (pair.Key, Old: JsonString(pair.Value))).ToList();
                if (keys.Count == 0)
                    keys.Add((gamePath, null));
                foreach (var (key, old) in keys)
                {
                    files[key] = relative.Replace('/', '\\');
                    mappings.Add(new PhysicsHairMapping(container.Key, key, old));
                }
            }
            try
            {
                WriteModFile(ModFileKind.Physics, folder, relative, bytes);
                TouchV4ModMetadata(meta);
                WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
            }
            catch
            {
                if (created)
                    DeleteCreated(folder, target!);
                throw;
            }
            return new PhysicsOwnerEdit(modDirectory, gamePath, "", relative, created, mappings);
        }
    }

    /// <summary>
    /// Points the options that map the edit's game path to its new file back at the old one, and deletes the new file when
    /// the save created it and nothing maps it any more. Refused, changing nothing, when the old file is gone or no option
    /// maps the new file now. A save into a hair's mod gets each mapping it set back as it was, or removed where it added one.
    /// A re-save into a builder mod (<see cref="PhysicsOwnerEdit.OldHash"/>) first writes the old file back from its copy when it is
    /// gone or holds other bytes, and keeps the new file (<see cref="UndoResave"/>); <paramref name="backupFolder"/> is where its
    /// copy is looked for first.
    /// </summary>
    internal static void UndoOwnerEdit(string folder, PhysicsOwnerEdit edit, string? backupFolder = null)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            if (edit.Mappings is { } set)
            {
                UndoHairModEdit(folder, edit, set);
                return;
            }
            if (edit.OldHash is { } oldHash)
            {
                UndoResave(folder, edit, oldHash, backupFolder);
                return;
            }
            if (InFolder(folder, edit.OldRelative) is not { } old || !File.Exists(old))
                throw new IOException("The previous file is missing.");
            var meta = LoadV4ModMetadata(folder);
            var mappings = OwnerMappings(meta, edit.GamePath, edit.NewRelative);
            if (mappings.Count == 0)
                throw new IOException(OwnerChanged);
            foreach (var (files, key) in mappings)
                files[key] = ModRelative(edit.OldRelative).Replace('/', '\\');
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
            if (!edit.CreatedFile || MappedRelativePaths(meta).Contains(ModRelative(edit.NewRelative)) ||
                InFolder(folder, edit.NewRelative) is not { } added)
                return;
            DeleteCreated(folder, added);
        }
    }

    /// <summary>
    /// Takes back a re-save into a builder mod: writes the old file back from its copy when it is gone or holds other bytes than
    /// <paramref name="oldHash"/>, then points the options that map the game path to the new file back at it. The new file stays: the game
    /// keeps a path's file once loaded, so its number must not come back with other bytes (the next save sweeps it). Refused, changing
    /// nothing, when no option maps the new file now or the copy the restore needs is gone. Caller holds the gate.
    /// </summary>
    private static void UndoResave(string folder, PhysicsOwnerEdit edit, string oldHash, string? backupFolder)
    {
        if (InFolder(folder, edit.OldRelative) is not { } old)
            throw new IOException("The previous file is missing.");
        var meta = LoadV4ModMetadata(folder);
        var mappings = OwnerMappings(meta, edit.GamePath, edit.NewRelative);
        if (mappings.Count == 0)
            throw new IOException(OwnerChanged);
        byte[]? restore = null;
        if (!string.Equals(HashOf(old), oldHash, StringComparison.OrdinalIgnoreCase))
            restore = (FindBackup(oldHash, backupFolder, edit.OldBackup) ?? throw new IOException("The previous version's backup is gone.")).Bytes;
        var created = restore != null && !File.Exists(old);
        try
        {
            if (restore != null)
                WriteModFile(ModFileKind.Physics, folder, ModRelative(edit.OldRelative), restore);
            foreach (var (files, key) in mappings)
                files[key] = ModRelative(edit.OldRelative).Replace('/', '\\');
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
        }
        catch
        {
            // Nothing maps the restored file without the new meta.json.
            if (created)
                DeleteCreated(folder, old);
            throw;
        }
    }

    /// <summary>
    /// A re-save's copy of the file it replaced, with the path it was read from: by <paramref name="hash"/> in <paramref name="backupFolder"/>
    /// (the cache's backup folder as it is now), else at <paramref name="recorded"/> (where the save kept it). Only bytes whose SHA256 hex is
    /// <paramref name="hash"/> count; null when neither has them.
    /// </summary>
    internal static (string Path, byte[] Bytes)? FindBackup(string hash, string? backupFolder, string? recorded)
    {
        if (hash.Length == 0)
            return null;
        foreach (var path in new[] { string.IsNullOrEmpty(backupFolder) ? null : Path.Combine(backupFolder, hash), recorded })
        {
            if (string.IsNullOrEmpty(path))
                continue;
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), hash, StringComparison.OrdinalIgnoreCase))
                    return (path, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return null;
    }

    /// <summary> A file's SHA256 hex, or "" when it is absent or can't be read. </summary>
    private static string HashOf(string path)
    {
        try { return File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : string.Empty; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    /// <summary>
    /// Sets back the mappings a save into a hair's mod set that still map its new file: to the file each held, or removed where
    /// the save added it. Refused, changing nothing, when none does or an old file is gone. Caller holds the gate.
    /// </summary>
    private static void UndoHairModEdit(string folder, PhysicsOwnerEdit edit, IReadOnlyList<PhysicsHairMapping> set)
    {
        var meta = LoadV4ModMetadata(folder);
        var containers = EstEntryService.EstContainers(meta).ToDictionary(container => container.Key, StringComparer.Ordinal);
        var wanted = ModRelative(edit.NewRelative);
        var still = set.Where(mapping => containers.TryGetValue(mapping.Container, out var container) &&
                                         container.Data["Files"] is JsonObject files && JsonString(files[mapping.Key]) is { } value &&
                                         string.Equals(ModRelative(value), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (still.Count == 0)
            throw new IOException(OwnerChanged);
        if (still.Any(mapping => mapping.Old is { } old && (InFolder(folder, old) is not { } path || !File.Exists(path))))
            throw new IOException("The previous file is missing.");
        foreach (var mapping in still)
        {
            var files = (JsonObject)containers[mapping.Container].Data["Files"]!;
            if (mapping.Old is { } old)
                files[mapping.Key] = old;
            else
                files.Remove(mapping.Key);
        }
        TouchV4ModMetadata(meta);
        WriteJsonAtomic(Path.Combine(folder, "meta.json"), meta);
        if (edit.CreatedFile && !MappedRelativePaths(meta).Contains(wanted) && InFolder(folder, edit.NewRelative) is { } added)
            DeleteCreated(folder, added);
    }

    /// <summary>
    /// Deletes a file a save created in the mod at <paramref name="folder"/>, and the folders between it and the mod's folder
    /// that are empty then. The mod's folder itself stays.
    /// </summary>
    private static void DeleteCreated(string folder, string path)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                File.Delete(path);
            for (var current = Path.GetDirectoryName(path); current != null && IsPathWithin(current, root) &&
                 !string.Equals(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase);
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
            // The game may still read it; nothing maps it, so it only takes space.
        }
    }

    /// <summary> The options' file maps and keys that map <paramref name="gamePath"/> to <paramref name="relative"/>. </summary>
    private static List<(JsonObject Files, string Key)> OwnerMappings(JsonObject meta, string gamePath, string relative)
    {
        var wanted = ModRelative(relative);
        return EstEntryService.EstContainers(meta).Select(container => container.Data["Files"]).OfType<JsonObject>()
            .SelectMany(files => files.Where(pair => SameGamePath(pair.Key, gamePath) && JsonString(pair.Value) is { } value &&
                                                     string.Equals(ModRelative(value), wanted, StringComparison.OrdinalIgnoreCase))
                .Select(pair => (Files: files, pair.Key)))
            .ToList();
    }

    /// <summary> A mod-relative file with forward slashes and no leading one. </summary>
    private static string ModRelative(string relative) => relative.Replace('\\', '/').TrimStart('/');

    /// <summary> The full path of a mod-relative file, or null when it would leave the mod's folder. </summary>
    private static string? InFolder(string folder, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(folder, ModRelative(relative).Replace('/', Path.DirectorySeparatorChar)));
        return IsPathWithin(path, folder) ? path : null;
    }

    /// <summary> Deletes the kind's files among <paramref name="values"/> (relative paths a mapping held) that nothing maps any more. </summary>
    private static void DeleteUnmapped(ModFileKind kind, string folder, JsonObject meta, IEnumerable<string?> values)
    {
        var mapped = MappedRelativePaths(meta);
        foreach (var value in values)
        {
            if (value is null)
                continue;
            var old = value.Replace('\\', '/').TrimStart('/');
            if (mapped.Contains(old) || !old.StartsWith(kind.Folder + "/", StringComparison.OrdinalIgnoreCase) ||
                !old.EndsWith(kind.Extension, StringComparison.OrdinalIgnoreCase))
                continue;
            var file = Path.GetFullPath(Path.Combine(folder, old.Replace('/', Path.DirectorySeparatorChar)));
            try
            {
                if (IsPathWithin(file, folder) && File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The game may still read it; the next save tries again.
            }
        }
    }

    /// <summary> Every game path the mod's default option maps: all of a builder mod's, which have no other option. </summary>
    internal static IReadOnlyList<string> MappedGamePaths(string folder)
        => LoadV4ModMetadata(folder)["DefaultData"] is JsonObject defaults && defaults["Files"] is JsonObject files
            ? files.Select(pair => pair.Key).ToList()
            : [];

    /// <summary> The physics file the mod's default option maps for a game path, or null. </summary>
    internal static string? PhysicsModFile(string folder, string gamePath) => ModFile(ModFileKind.Physics, folder, gamePath);

    /// <summary> The file the mod's default option maps for a game path, or null. </summary>
    internal static string? ModFile(ModFileKind kind, string folder, string gamePath)
    {
        var meta = LoadV4ModMetadata(folder);
        if (meta["DefaultData"] is not JsonObject defaults || defaults["Files"] is not JsonObject files)
            return null;
        var value = files.Where(pair => SameGamePath(pair.Key, gamePath)).Select(pair => JsonString(pair.Value)).FirstOrDefault();
        if (value is null)
            return null;
        var file = Path.GetFullPath(Path.Combine(folder, value.Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        return IsPathWithin(file, folder) && File.Exists(file) ? file : null;
    }

    private static HashSet<string> MappedRelativePaths(JsonObject meta)
    {
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(JsonNode? node)
        {
            if (node is JsonObject entry && entry["Files"] is JsonObject map)
                foreach (var (_, value) in map)
                    if (JsonString(value) is { } text)
                        mapped.Add(text.Replace('\\', '/').TrimStart('/'));
        }
        Visit(meta["DefaultData"]);
        if (meta["Groups"] is JsonArray groups)
            foreach (var group in groups.OfType<JsonObject>())
                foreach (var key in new[] { "Options", "Containers" })
                    if (group[key] is JsonArray list)
                        foreach (var entry in list)
                            Visit(entry);
        return mapped;
    }

    /// <summary> "physics/phy_c0801b0001.3.phyb": the file's name with a version number. </summary>
    internal static string PhysicsRelativePath(string gamePath, int version) => RelativePath(ModFileKind.Physics, gamePath, version);

    /// <summary> "skeleton/skl_c0801b0001.2.skp" for skeleton parameters: the file's name with a version number. </summary>
    internal static string RelativePath(ModFileKind kind, string gamePath, int version)
        => $"{kind.Folder}/{Path.GetFileNameWithoutExtension(gamePath)}.{version.ToString(CultureInfo.InvariantCulture)}{kind.Extension}";

    private static void WriteModFile(ModFileKind kind, string folder, string relative, byte[] bytes)
    {
        var target = Path.GetFullPath(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
        var parent = Path.GetDirectoryName(target) ?? throw new InvalidDataException($"The {kind.Noun} file has no folder.");
        if (!IsPathWithin(target, folder) || HasReparsePointInPath(folder, parent) ||
            File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"The {kind.Noun} file path is outside the mod folder.");
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, $".instant-edit-{Guid.NewGuid():N}.tmp");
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
    }

    /// <summary> The physics mod's folder now: <paramref name="directory"/>, the folder it was renamed to, or null when it's gone. </summary>
    internal async Task<string?> FindPhysicsModAsync(string directory, Guid identifier)
    {
        var root = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
        await LeaveFrameworkThread();
        if (string.IsNullOrWhiteSpace(root))
            return null;
        if (FindPhysicsModFolder(root, directory, identifier, null) is { } same)
            return same;
        var mods = await _framework.RunOnFrameworkThread(() => _ipc.TryGetModList(out var list) ? list : null).ConfigureAwait(false);
        await LeaveFrameworkThread();
        return FindPhysicsModFolder(root, directory, identifier, mods?.Keys);
    }

    /// <summary>
    /// The folder in <paramref name="root"/> of the mod with <paramref name="identifier"/>: <paramref name="directory"/>
    /// while it still is that mod, else the one of <paramref name="folders"/> that is (Penumbra keeps a mod's
    /// identifier when it renames its folder). Null when none is, or more than one.
    /// </summary>
    internal static string? FindPhysicsModFolder(string root, string? directory, Guid identifier, IEnumerable<string>? folders)
    {
        if (identifier == Guid.Empty)
            return null;
        bool Is(string name) => IsSafeModName(name) && Path.Combine(root, name) is var folder && Directory.Exists(folder) &&
                                ReadModStableIdentifier(folder) == identifier;
        if (directory != null && Is(directory))
            return directory;
        var found = (folders ?? []).Where(name => !string.Equals(name, directory, StringComparison.OrdinalIgnoreCase) && Is(name)).Take(2).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>
    /// Turns the physics mods that map <paramref name="gamePath"/> off in the object's collection;
    /// returns the ones that were on. Mods that are gone or already off are left as they are.
    /// </summary>
    internal async Task<IReadOnlyList<string>> TurnOffPhysicsModsAsync(IReadOnlyList<string> directories, int objectIndex, string gamePath)
    {
        if (directories.Count == 0)
            return [];
        // Only the mods that replace the same file: another race's physics mod stays on.
        var root = await _framework.RunOnFrameworkThread(() => _ipc.GetModDirectory()).ConfigureAwait(false);
        await LeaveFrameworkThread();
        if (!string.IsNullOrWhiteSpace(root))
            directories = directories.Where(directory => !IsSafeModName(directory) || ModMapsGamePath(Path.Combine(root, directory), gamePath)).ToList();
        if (directories.Count == 0)
            return [];
        var collection = await _ipc.GetCollectionTargetAsync(objectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable.");
        return await _framework.RunOnFrameworkThread(() =>
        {
            var off = new List<string>();
            foreach (var directory in directories.Where(IsSafeModName))
            {
                var result = _trySetMod.Invoke(collection.Id, directory, false, directory);
                if (result == PenumbraApiEc.Success)
                    off.Add(directory);
                else if (result is not (PenumbraApiEc.NothingChanged or PenumbraApiEc.ModMissing))
                    _log.Warning($"Penumbra could not turn {directory} off ({result}).");
            }
            return (IReadOnlyList<string>)off;
        }).ConfigureAwait(false);
    }

    /// <summary> The mod folder and display name a file lies in, when it is inside Penumbra's mod directory. </summary>
    internal async Task<(string Directory, string Name)?> ModOfFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        var (root, mods) = await _framework.RunOnFrameworkThread(() => (_ipc.GetModDirectory(), _ipc.TryGetModList(out var list) ? list : null)).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(root) || !IsPathWithin(Path.GetFullPath(path), root))
            return null;
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        var directory = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return (directory, mods?.GetValueOrDefault(directory) is { Length: > 0 } name ? name : directory);
    }
}
