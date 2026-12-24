using System.Collections.Immutable;
using System.Text;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

internal sealed class AnimationResourceCache
{
    private const int MaxEntries = 512;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    private readonly object sync = new();
    private readonly Dictionary<string, (AnimationResource Resource, byte[] Bytes, DateTime At)> entries = new(StringComparer.Ordinal);

    public bool TryGet(string gamePath, out (AnimationResource Resource, byte[] Bytes) value)
    {
        lock (sync)
        {
            if (entries.TryGetValue(gamePath, out var cached) && DateTime.UtcNow - cached.At < Lifetime)
            {
                value = (cached.Resource, cached.Bytes);
                return true;
            }

            entries.Remove(gamePath);
        }

        value = default;
        return false;
    }

    public void Set(string gamePath, (AnimationResource Resource, byte[] Bytes) value)
    {
        lock (sync)
        {
            if (entries.Count >= MaxEntries && !entries.ContainsKey(gamePath))
                entries.Remove(entries.Keys.First());
            entries[gamePath] = (value.Resource, value.Bytes, DateTime.UtcNow);
        }
    }

    public void Clear()
    {
        lock (sync)
            entries.Clear();
    }
}

/// <summary>
/// What the saves of one Save every actor read and wrote, by collection and game path: the first file each path resolved to (as it was
/// before the batch changed it) and the files the batch's copies (New mod, New option) wrote. A later save of the batch whose collection
/// now resolves a path to a file an earlier save wrote reads the file from before instead: it is that clip's own source, so two actors
/// in one collection on one clip both save (ruling 1). A file the batch wrote counts in every collection: one that inherits the
/// collection an earlier save turned its option on in plays it too, and its file from before was read ahead of that (<see cref="AnimationResources.ReadBeforeAsync"/>).
/// </summary>
internal sealed class BatchSources
{
    private readonly object gate = new();
    private readonly Dictionary<(Guid Collection, string GamePath), AnimationResource> read = [];
    private readonly HashSet<(string GamePath, string Target)> written = [];
    // The options the batch's saves turned on: collection, mod folder, group, option.
    private readonly List<(Guid Collection, string Mod, string Group, string Option)> turnedOn = [];

    private static string PathKey(string gamePath) => PathRules.NormalizeGamePath(gamePath).ToLowerInvariant();

    private static string FileKey(string path) =>
        (Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : PathKey(path)).ToLowerInvariant();

    /// <summary>A path read in <paramref name="collection"/>: the first read of it is the file from before the batch.</summary>
    internal void Read(Guid collection, AnimationResource resource)
    {
        lock (gate)
            read.TryAdd((collection, PathKey(resource.GamePath)), resource);
    }

    /// <summary>Whether <paramref name="gamePath"/> was read in <paramref name="collection"/> during the batch.</summary>
    internal bool HasRead(Guid collection, string gamePath)
    {
        lock (gate)
            return read.ContainsKey((collection, PathKey(gamePath)));
    }

    /// <summary>Whether <paramref name="resolved"/>, where <paramref name="gamePath"/> resolves, is a file a save of the batch wrote.</summary>
    internal bool IsWritten(string gamePath, string resolved)
    {
        lock (gate)
            return written.Contains((PathKey(gamePath), FileKey(resolved)));
    }

    /// <summary>A save of the batch into a copy wrote <paramref name="files"/>.</summary>
    internal void Wrote(IEnumerable<AnimationFileChange> files)
    {
        lock (gate)
            foreach (var file in files)
                written.Add((PathKey(file.GamePath), FileKey(file.Target)));
    }

    /// <summary>A save of the batch turned <paramref name="option"/> of <paramref name="mod"/>'s <paramref name="group"/> on in <paramref name="collection"/>.</summary>
    internal void TurnedOn(Guid collection, string mod, string group, string option)
    {
        lock (gate)
            turnedOn.Add((collection, mod, group, option));
    }

    /// <summary>
    /// The options of <paramref name="mod"/>'s <paramref name="group"/> the batch's saves turned on in collections other than
    /// <paramref name="collection"/>: there they are another actor's, so activation leaves them out of the picks this collection inherits.
    /// </summary>
    internal List<string> Elsewhere(Guid collection, string mod, string group)
    {
        lock (gate)
            return [.. turnedOn.Where(on => on.Collection != collection && string.Equals(on.Mod, mod, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(on.Group.Trim(), group.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(on => on.Option).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The file <paramref name="gamePath"/> stands for in <paramref name="collection"/> when it now resolves to <paramref name="resolved"/>,
    /// a file an earlier save of the batch wrote: the one it resolved to first there. Null when <paramref name="resolved"/> is no such file, or
    /// the path wasn't read in that collection before.
    /// </summary>
    internal AnimationResource? Original(Guid collection, string gamePath, string resolved)
    {
        lock (gate)
            return written.Contains((PathKey(gamePath), FileKey(resolved))) && read.TryGetValue((collection, PathKey(gamePath)), out var first)
                ? first : null;
    }

    /// <summary>
    /// A read's rule in <paramref name="batch"/>: when <paramref name="gamePath"/> in <paramref name="collection"/> resolves to a file an earlier save
    /// of the batch wrote (<see cref="Original"/>), the file it resolved to first is read instead with <paramref name="read"/>, and must still
    /// have the hash recorded then ("<c>path</c> changed" otherwise). It carries <paramref name="gamePath"/> as asked, as a read of it does.
    /// Null outside a batch and for any other file: <paramref name="resolved"/> is read.
    /// </summary>
    internal static async Task<(AnimationResource Resource, byte[] Bytes)?> ReadOriginalAsync(BatchSources? batch, Guid collection, string gamePath,
        string resolved, Func<string, Task<byte[]>> read)
    {
        if (batch?.Original(collection, gamePath, resolved) is not { } original)
            return null;
        var bytes = await read(original.ResolvedPath);
        return AnimationPap.Hash(bytes) == original.Hash ? (original with { GamePath = gamePath }, bytes)
            : throw new IOException($"{gamePath} changed. Refresh the capture and retry.");
    }
}

/// <summary>
/// A mod's own animation file, edited as that file whether or not its option is on (Apply preset to a mod): each of
/// <paramref name="GamePaths"/> the mod maps to it reads it, whatever the collection plays there.
/// </summary>
internal sealed record PinnedModFile(string ModDirectory, string ModRoot, string ModName, string RelativePath, ImmutableArray<string> GamePaths)
{
    public bool Has(string gamePath) => GamePaths.Contains(gamePath, StringComparer.OrdinalIgnoreCase);

    /// <summary>The file on disk; throws when <see cref="RelativePath"/> leaves the mod's folder.</summary>
    public string FullPath()
    {
        var path = Path.GetFullPath(Path.Combine(ModRoot, RelativePath));
        return PathRules.IsPathWithin(path, ModRoot) ? path : throw new InvalidDataException("The animation file is outside its mod folder.");
    }
}

internal sealed class AnimationResources(PenumbraIpc penumbra, AnimationModService animationMods, IDataManager data, IFramework framework, IPluginLog log)
{
    private readonly ResourceSourceAttributor sources = Attributor(penumbra, log);

    // The Save every actor batch the running save belongs to, for its own async flow only (see BatchSources).
    private static readonly AsyncLocal<BatchSources?> batch = new();

    /// <summary>The batch the reads of this async flow belong to; set by a batch's save for the rest of its job.</summary>
    internal static BatchSources? Batch
    {
        get => batch.Value;
        set => batch.Value = value;
    }

    // The mod file the running load or save edits as that file, for its own async flow only (see PinnedModFile).
    private static readonly AsyncLocal<PinnedModFile?> modFile = new();

    /// <summary>The mod file whose game paths the reads of this async flow take from it, not from the collection; null for none.</summary>
    internal static PinnedModFile? ModFile
    {
        get => modFile.Value;
        set => modFile.Value = value;
    }

    /// <summary>
    /// The mod index, read again whenever Penumbra adds, deletes or moves a mod: a clip read right
    /// after a save into a new mod must name that mod, or in place would refuse it as the game's files.
    /// </summary>
    private static ResourceSourceAttributor Attributor(PenumbraIpc penumbra, IPluginLog log)
    {
        var attributor = new ResourceSourceAttributor(penumbra, log);
        penumbra.ModsChanged += attributor.Invalidate;
        return attributor;
    }

    public async Task<(SkeletonSource Source, byte[] Bytes)> ReadSkeletonAsync(Guid collection, SkeletonSource source, CancellationToken token)
    {
        if (source.Kind == SkeletonSourceKind.Collection)
        {
            var result = await ReadAsync(collection, source.Resource.GamePath, token);
            return (source with { Resource = result.Resource }, result.Bytes);
        }
        var resource = source.Resource;
        byte[] bytes;
        if (source.Kind == SkeletonSourceKind.Game)
        {
            if (!AnimationDependencies.SafeGamePath(resource.GamePath)) throw new InvalidDataException("Invalid game skeleton path.");
            bytes = await Task.Run(() => data.GetFile(resource.GamePath)?.Data ?? throw new FileNotFoundException(resource.GamePath), token);
        }
        else
        {
            if (resource.ModRoot == null || !PathRules.IsPathWithin(resource.ResolvedPath, resource.ModRoot))
                throw new InvalidDataException("The skeleton file is outside its mod folder.");
            TextureFiles.EnsureLocalPath(resource.ResolvedPath);
            using var stream = new FileStream(resource.ResolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (stream.Length > AnimationPap.MaxFileSize) throw new InvalidDataException("The skeleton file is larger than 256 MiB.");
            bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, token);
        }
        if (bytes.Length > AnimationPap.MaxFileSize) throw new InvalidDataException("The skeleton file is larger than 256 MiB.");
        return (source with { Resource = resource with { Hash = AnimationPap.Hash(bytes) } }, bytes);
    }

    public async Task CheckSkeletonsAsync(AnimationCapture capture, IEnumerable<AnimationClip> clips, CancellationToken token)
    {
        foreach (var source in clips.Select(c => c.Resolution?.Selected?.Source).OfType<SkeletonSource>().Distinct())
        {
            if (source.Kind == SkeletonSourceKind.Mod)
            {
                var roots = await animationMods.AnimationSkeletonRootsAsync();
                if (!roots.Any(r => r.Directory == source.Resource.ModDirectory && string.Equals(r.Root, source.Resource.ModRoot, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The source skeleton mod moved or was removed. Rebuild the skeleton library in Settings.");
            }
            if ((await ReadSkeletonAsync(capture.CollectionId, source, token)).Source != source)
                throw new IOException("The source skeleton changed. Refresh the capture.");
        }
    }

    public Task<(AnimationResource Resource, byte[] Bytes)> ReadAsync(Guid collection, string gamePath, CancellationToken token)
        => ReadAsync(collection, gamePath, token, null);

    public async Task<(AnimationResource Resource, byte[] Bytes)> ReadAsync(Guid collection, string gamePath,
        CancellationToken token, AnimationResourceCache? cache)
    {
        token.ThrowIfCancellationRequested();
        if (ModFile is { } pinned && pinned.Has(gamePath))
        {
            var file = pinned.FullPath();
            var own = await ReadFileAsync(gamePath, file, token);
            return (new AnimationResource(gamePath, file, AnimationPap.Hash(own), pinned.ModDirectory, pinned.ModRoot, pinned.RelativePath, pinned.ModName), own);
        }
        if (cache?.TryGet(gamePath, out var cached) == true) return cached;
        var resolved = await animationMods.ResolveAnimationPathAsync(collection, gamePath);
        // In a Save every actor batch, a file an earlier save of it wrote stands for the file from before, which is read instead.
        var reading = Batch;
        if (await BatchSources.ReadOriginalAsync(reading, collection, gamePath, resolved, path => ReadFileAsync(gamePath, path, token)) is { } original)
            return original;
        var bytes = await ReadFileAsync(gamePath, resolved, token);
        var source = await framework.RunOnFrameworkThread(() => sources.AttributionFor(resolved));
        var result = (new AnimationResource(gamePath, resolved, AnimationPap.Hash(bytes), source.ModDirectory,
            source.ModRootPath, source.RelativePath, source.ModName), bytes);
        reading?.Read(collection, result.Item1);
        cache?.Set(gamePath, result);
        return result;
    }

    /// <summary>
    /// In a Save every actor batch, before a save turns its option on: reads <paramref name="gamePaths"/> (the files it wrote) in each of
    /// <paramref name="collections"/> not read there yet, as the batch's file from before there (see <see cref="BatchSources"/>). A
    /// collection that inherits the one the option goes on in then plays the save's files, and a later save there still finds its own
    /// source. Each collection's paths are resolved in one framework call; a path that can't be read keeps no file from before.
    /// </summary>
    public async Task ReadBeforeAsync(IEnumerable<Guid> collections, IReadOnlyCollection<string> gamePaths, CancellationToken token)
    {
        if (Batch is not { } reading)
            return;
        foreach (var collection in collections.Distinct())
        {
            var paths = gamePaths.Where(path => !reading.HasRead(collection, path)).ToArray();
            if (paths.Length == 0)
                continue;
            Dictionary<string, string> resolved;
            try { resolved = await animationMods.ResolveAnimationPathsAsync(collection, paths); }
            catch (Exception e) when (e is IOException or InvalidDataException) { continue; }
            var owners = await framework.RunOnFrameworkThread(() =>
                resolved.ToDictionary(pair => pair.Key, pair => sources.AttributionFor(pair.Value), StringComparer.OrdinalIgnoreCase));
            // A path that already plays a file of the batch has no file from before left to read.
            foreach (var (gamePath, file) in resolved.Where(pair => !reading.IsWritten(pair.Key, pair.Value)))
            {
                token.ThrowIfCancellationRequested();
                byte[] bytes;
                try { bytes = await ReadFileAsync(gamePath, file, token); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { continue; }
                var owner = owners[gamePath];
                reading.Read(collection, new AnimationResource(gamePath, file, AnimationPap.Hash(bytes), owner.ModDirectory, owner.ModRootPath,
                    owner.RelativePath, owner.ModName));
            }
        }
    }

    /// <summary>
    /// <see cref="ReadFileAsync"/> on the calling thread, for a check that can't wait: whether a clip about to play fits the
    /// character's skeleton (<see cref="AnimationEditService.PlayProblemNow"/>).
    /// </summary>
    internal byte[] ReadResolvedNow(string gamePath, string resolved)
    {
        if (Path.IsPathRooted(resolved))
        {
            TextureFiles.EnsureLocalPath(resolved);
            if (new FileInfo(resolved).Length > AnimationPap.MaxFileSize) throw new InvalidDataException($"{gamePath} is larger than 256 MiB.");
            return File.ReadAllBytes(resolved);
        }
        if (!AnimationDependencies.SafeGamePath(resolved)) throw new InvalidDataException($"Invalid file swap for {gamePath}.");
        return data.GetFile(resolved)?.Data ?? throw new FileNotFoundException($"Missing game file: {resolved}");
    }

    /// <summary>The file <paramref name="gamePath"/> resolved to: a mod's file at <paramref name="resolved"/>, or the game's at a swapped path.</summary>
    internal async Task<byte[]> ReadFileAsync(string gamePath, string resolved, CancellationToken token)
    {
        if (Path.IsPathRooted(resolved))
        {
            TextureFiles.EnsureLocalPath(resolved);
            using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (stream.Length > AnimationPap.MaxFileSize) throw new InvalidDataException($"{gamePath} is larger than 256 MiB.");
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }
        if (!AnimationDependencies.SafeGamePath(resolved)) throw new InvalidDataException($"Invalid file swap for {gamePath}.");
        return await Task.Run(() => data.GetFile(resolved)?.Data ?? throw new FileNotFoundException($"Missing game file: {resolved}"), token);
    }

    /// <summary>
    /// The mod each of <paramref name="gamePaths"/> loads from in <paramref name="collection"/>, the one Penumbra picks by
    /// priority; null for the game's own file, a file swap, a file outside the mod folder or a path Penumbra couldn't resolve.
    /// </summary>
    public async Task<string?[]> ModNamesAsync(Guid collection, IReadOnlyList<string> gamePaths)
    {
        var resolved = await penumbra.ResolveCollectionPathsAsync(collection, gamePaths);
        return await framework.RunOnFrameworkThread(() =>
            resolved.Select(path => path != null && Path.IsPathRooted(path) ? sources.AttributionFor(path).ModName : null).ToArray());
    }

    /// <summary>The folder of the mod <paramref name="gamePath"/> loads from in <paramref name="collection"/>; null as for <see cref="ModNamesAsync"/>.</summary>
    public async Task<string?> ModRootAsync(Guid collection, string gamePath)
    {
        var resolved = (await penumbra.ResolveCollectionPathsAsync(collection, [gamePath]))[0];
        return resolved != null && Path.IsPathRooted(resolved) ? await framework.RunOnFrameworkThread(() => sources.AttributionFor(resolved).ModRootPath) : null;
    }

    /// <summary>The game's own file at <paramref name="gamePath"/>, whatever mods replace it; null when the game has none.</summary>
    public async Task<byte[]?> ReadGameAsync(string gamePath, CancellationToken token)
    {
        if (!AnimationDependencies.SafeGamePath(gamePath)) throw new InvalidDataException($"Invalid game path: {gamePath}");
        var bytes = await Task.Run(() => data.FileExists(gamePath) ? data.GetFile(gamePath)?.Data : null, token);
        if (bytes?.Length > AnimationPap.MaxFileSize) throw new InvalidDataException($"{gamePath} is larger than 256 MiB.");
        return bytes;
    }

    /// <summary>Whether the game itself has a file at <paramref name="gamePath"/>.</summary>
    public bool GameFileExists(string gamePath) => AnimationDependencies.SafeGamePath(gamePath) && data.FileExists(gamePath);

    internal static string ResourceMapKey(Dictionary<string, HashSet<string>> paths)
    {
        var builder = new StringBuilder();
        foreach (var pair in paths.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            builder.Append(pair.Key).Append('\0');
            foreach (var gamePath in pair.Value.Order(StringComparer.Ordinal)) builder.Append(gamePath).Append('\0');
        }
        return AnimationPap.Hash(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    public async Task CheckAsync(Guid collection, IEnumerable<AnimationResource> expected, CancellationToken token)
    {
        foreach (var resource in expected)
        {
            var current = (await ReadAsync(collection, resource.GamePath, token)).Resource;
            if (current == resource) continue;
            // Sounds and effects turned Off since the clip was opened: say that, not that the file changed.
            if (SilentTwinMeta.SilentTwinProblem([current]) is { } off) throw new InvalidOperationException(off);
            throw new IOException($"{resource.GamePath} changed. Refresh the capture and retry.");
        }
    }

    public static bool CanReplace(AnimationResource source) => source.ModDirectory != null && source.ModRoot != null &&
        source.RelativePath != null && Path.IsPathFullyQualified(source.ResolvedPath) &&
        PathRules.IsPathWithin(source.ResolvedPath, source.ModRoot) &&
        SafeModRelativePath(source.RelativePath, source.GamePath);

    /// <summary>
    /// A PAP's path inside its mod folder, an expression's TMB's, or a sound's (SCD) the Timeline
    /// edits, with the extension of the game path it maps. Mod authors name their files freely
    /// (e.g. "animations/sit pose 1 v10.pap"), so this follows the backup store's
    /// file-name rules rather than the stricter game-path ones.
    /// </summary>
    internal static bool SafeModRelativePath(string relativePath, string gamePath) =>
        Path.GetExtension(gamePath).ToLowerInvariant() is ".pap" or ".tmb" or ".scd" &&
        ModPaths.IsSafeGameResourcePath(relativePath.Replace('\\', '/'), Path.GetExtension(gamePath));

    /// <summary>
    /// The clips a rebake rewrites, read for the edit and rechecked at commit. A
    /// rebake changes motion data alone and keeps every timeline entry, so the
    /// sounds, expressions, VFX and other files those entries name resolve in-game
    /// exactly as before. None of them is read, packaged or required: an
    /// expression library's PAP that Penumbra's snapshot never lists, or a sound
    /// another mod owns, must not block the edit.
    /// </summary>
    public async Task<AnimationDependencyManifest> ManifestAsync(AnimationCapture capture, IEnumerable<string> clipPaths,
        AnimationDestination destination, CancellationToken token)
    {
        var reads = new List<(AnimationResource Resource, byte[] Bytes)>();
        foreach (var path in clipPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            reads.Add(await ReadAsync(capture.CollectionId, path, token));
        var manifest = new AnimationDependencyManifest(reads.Select(r => r.Resource).ToImmutableArray(),
            reads.ToImmutableDictionary(r => r.Resource.GamePath, r => r.Bytes, StringComparer.OrdinalIgnoreCase));
        if (!AnimationBakeRules.IsCopy(destination)) return manifest;
        // A new mod carries the collection's metadata that applies to its clips.
        var metadata = AnimationMetadata.Decode(await animationMods.AnimationMetadataAsync(capture.CollectionId, capture.ActorIndex));
        return manifest with { ManipulationsJson = AnimationMetadata.Applicable(metadata, manifest.Files.Keys).ToJsonString() };
    }
}
