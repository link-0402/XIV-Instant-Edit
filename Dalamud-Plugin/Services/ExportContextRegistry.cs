using System.Security.Cryptography;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services;

/// <summary>
/// Authority for the import/export relationship. Active contexts are indexed in
/// memory, while their durable records let a saved Blender scene reconnect after
/// a plugin or application restart. The add-on can echo a context, but it cannot
/// choose a different target because all target data lives here.
/// </summary>
public sealed class ExportContextRegistry : IDisposable
{
    private sealed class ExportEntry
    {
        public required string FilePath { get; init; }
        public required long Size { get; init; }
        public required string Sha256 { get; init; }
        public string? RequestFingerprint { get; init; }
        public required TaskCompletionSource<ExportReceipt> Completion { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? CompletedAt { get; set; }
    }

    private sealed class ContextEntry
    {
        public required InstantEditImportContext Context { get; set; }
        public Dictionary<string, ExportEntry> Exports { get; } = new(StringComparer.Ordinal);
    }

    public sealed class ExportReservation
    {
        internal ExportReservation(InstantEditImportContext context, Task<ExportReceipt> completion, bool owner)
        {
            Context = context;
            Completion = completion;
            IsOwner = owner;
        }

        public InstantEditImportContext Context { get; }
        public Task<ExportReceipt> Completion { get; }
        public bool IsOwner { get; }
    }

    private readonly object _lock = new();
    private readonly object _persistenceLock = new();
    private readonly Dictionary<string, ContextEntry> _contexts = new(StringComparer.Ordinal);
    private readonly Action<IReadOnlyList<PersistedExportContext>>? _persist;
    // Saved contexts this build can't load (newer or invalid). They are saved back unchanged,
    // since leaving them out of a save records them as deleted.
    private readonly List<PersistedExportContext> _unloadable = [];
    private readonly ModelBackupStore? _backups;
    // How long an inactive context is kept: the days set in Settings, or ExportContextSessionStore.Retention.
    private readonly Func<TimeSpan>? _retention;
    private static readonly TimeSpan ReceiptRetention = TimeSpan.FromDays(1);
    private const int MaxCompletedReceiptsPerContext = 128;
    private bool _disposed;

    public ExportContextRegistry(
        string pluginInstanceId,
        IEnumerable<PersistedExportContext>? persisted = null,
        Action<IReadOnlyList<PersistedExportContext>>? persist = null,
        ModelBackupStore? backups = null,
        Func<TimeSpan>? retention = null)
    {
        if (string.IsNullOrWhiteSpace(pluginInstanceId))
            throw new ArgumentException("A plugin instance id is required.", nameof(pluginInstanceId));

        PluginInstanceId = pluginInstanceId;
        _persist = persist;
        _backups = backups;
        _retention = retention;

        if (persisted is not null)
        {
            foreach (var saved in persisted)
            {
                if (saved is null)
                    continue;
                if (!IsSafePersistedContext(saved))
                {
                    _unloadable.Add(saved);
                    continue;
                }

                var context = RuntimeContext(saved);
                _contexts[context.ContextId] = new ContextEntry
                {
                    Context = context,
                };
            }
        }
    }

    public string PluginInstanceId { get; }

    public InstantEditImportContext CreateContext(
        string gamePath,
        int objectIndex,
        string sourceModDirectory,
        string targetFilePath,
        string sourceModName,
        int callbackPort,
        string? sourceModRootPath = null,
        string? targetRelativePath = null,
        ResourceDependencyManifest? resourceManifest = null,
        Guid? targetCollectionId = null,
        string? targetCollectionName = null,
        SourceOptionLocator? sourceOption = null,
        string sourceOptionStatus = "unknown",
        Guid? sourceModStableId = null,
        string? resolvedGamePath = null,
        RacialScalingRecord? racialScaling = null)
    {
        if (!ModPaths.IsSafeGamePath(gamePath) ||
            (resolvedGamePath is not null && !ModPaths.IsSafeGamePath(resolvedGamePath)) ||
            objectIndex is < 0 or > ushort.MaxValue ||
            !ModPaths.IsSafeModName(sourceModDirectory) || callbackPort is < 1 or > 65535 ||
            targetCollectionId == Guid.Empty ||
            sourceModStableId == Guid.Empty ||
            (targetCollectionName is not null && targetCollectionName.Length > 512) ||
            !RacialScaling.IsSafe(racialScaling))
            throw new ArgumentException("The import target is not safe.");

        if (!ModPaths.IsSafeLocalModelPath(targetFilePath))
            throw new ArgumentException("The original model path is not a safe local .mdl file.");
        targetFilePath = Path.GetFullPath(targetFilePath);
        var targetFolder = Path.GetDirectoryName(targetFilePath)
            ?? throw new ArgumentException("The original model has no parent directory.");
        sourceModRootPath = NormalizeRoot(sourceModRootPath);
        targetRelativePath = ResolveTargetRelativePath(
            targetFilePath,
            sourceModRootPath,
            targetRelativePath);

        var safeManifest = IsSafeResourceManifest(resourceManifest) ? resourceManifest : null;
        var backupTarget = _backups is not null && targetRelativePath is not null
            ? _backups.Describe(sourceModDirectory, targetRelativePath)
            : null;
        var context = new InstantEditImportContext
        {
            PluginInstanceId = PluginInstanceId,
            ContextId = Guid.NewGuid().ToString("N"),
            ImportId = Guid.NewGuid().ToString("N"),
            Capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            GamePath = gamePath,
            SourceKind = InstantEditImportContext.ModSource,
            ResolvedGamePath = resolvedGamePath ?? gamePath,
            DestinationState = InstantEditImportContext.ReadyDestination,
            ObjectIndex = (ushort)objectIndex,
            TargetFilePath = targetFilePath,
            TargetFolder = targetFolder,
            SourceModDirectory = sourceModDirectory,
            SourceModStableId = sourceModStableId,
            SourceModName = string.IsNullOrWhiteSpace(sourceModName) ? sourceModDirectory : sourceModName,
            SourceModRootPath = sourceModRootPath,
            TargetRelativePath = targetRelativePath,
            TargetCollectionId = targetCollectionId,
            TargetCollectionName = targetCollectionName,
            CallbackPort = callbackPort,
            ResourceManifest = safeManifest,
            ResourceManifestStatus = safeManifest is not null
                ? "ready"
                : "capture_failed",
            BackupTargetId = backupTarget?.Id,
            BackupDirectory = backupTarget?.Directory,
            SourceOption = sourceOption,
            SourceOptionStatus = sourceOptionStatus,
            RacialScaling = racialScaling,
            LastTouchedAtUtc = DateTimeOffset.UtcNow,
        };

        lock (_lock)
        {
            ThrowIfDisposed();
            _contexts[context.ContextId] = new ContextEntry
            {
                Context = context,
            };
        }

        Persist();

        return context;
    }

    public InstantEditImportContext CreateGameContext(
        string gamePath,
        string resolvedGamePath,
        int objectIndex,
        int callbackPort,
        Guid? targetCollectionId = null,
        string? targetCollectionName = null,
        ResourceDependencyManifest? resourceManifest = null,
        RacialScalingRecord? racialScaling = null)
    {
        if (!ModPaths.IsSafeGamePath(gamePath) ||
            !ModPaths.IsSafeGamePath(resolvedGamePath) ||
            objectIndex is < 0 or > ushort.MaxValue || callbackPort is < 1 or > 65535 ||
            targetCollectionId == Guid.Empty ||
            (targetCollectionName is not null && targetCollectionName.Length > 512) ||
            !RacialScaling.IsSafe(racialScaling))
            throw new ArgumentException("The game-data import target is not safe.");

        var safeManifest = IsSafeResourceManifest(resourceManifest) ? resourceManifest : null;
        var context = new InstantEditImportContext
        {
            PluginInstanceId = PluginInstanceId,
            ContextId = Guid.NewGuid().ToString("N"),
            ImportId = Guid.NewGuid().ToString("N"),
            Capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            GamePath = gamePath,
            SourceKind = InstantEditImportContext.GameSource,
            ResolvedGamePath = resolvedGamePath,
            DestinationState = InstantEditImportContext.NewModRequiredDestination,
            ObjectIndex = (ushort)objectIndex,
            TargetCollectionId = targetCollectionId,
            TargetCollectionName = string.IsNullOrWhiteSpace(targetCollectionName) ? null : targetCollectionName,
            CallbackPort = callbackPort,
            ResourceManifest = safeManifest,
            ResourceManifestStatus = safeManifest is not null ? "ready" : "capture_failed",
            RacialScaling = racialScaling,
            LastTouchedAtUtc = DateTimeOffset.UtcNow,
        };

        lock (_lock)
        {
            ThrowIfDisposed();
            _contexts[context.ContextId] = new ContextEntry { Context = context };
        }
        Persist();
        return context;
    }

    public bool PromoteGameContext(
        string contextId,
        string sourceModDirectory,
        string sourceModName,
        string sourceModRootPath,
        string targetRelativePath,
        out InstantEditImportContext? context,
        Guid? sourceModStableId = null)
    {
        context = null;
        if (!IsSafeId(contextId) || !ModPaths.IsSafeModName(sourceModDirectory) ||
            string.IsNullOrWhiteSpace(sourceModName) || sourceModName.Length > 512 ||
            !ModPaths.IsSafeRelativeModelPath(targetRelativePath) ||
            sourceModStableId == Guid.Empty)
            return false;

        string root;
        string target;
        try
        {
            root = Path.GetFullPath(sourceModRootPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            target = Path.GetFullPath(Path.Combine(root, targetRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!Directory.Exists(root) || !File.Exists(target) || !IsPathWithin(target, root) ||
                !ModPaths.IsSafeLocalModelPath(target))
                return false;
        }
        catch
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !_contexts.TryGetValue(contextId, out var entry) ||
                entry.Context.SourceKind != InstantEditImportContext.GameSource ||
                entry.Context.DestinationState != InstantEditImportContext.NewModRequiredDestination)
                return false;
            var backupTarget = _backups?.Describe(sourceModDirectory, targetRelativePath);
            context = entry.Context with
            {
                DestinationState = InstantEditImportContext.ReadyDestination,
                SourceModDirectory = sourceModDirectory,
                SourceModStableId = sourceModStableId,
                SourceModName = sourceModName,
                SourceModRootPath = root,
                TargetRelativePath = targetRelativePath.Replace('\\', '/'),
                TargetFilePath = target,
                TargetFolder = Path.GetDirectoryName(target),
                BackupTargetId = backupTarget?.Id,
                BackupDirectory = backupTarget?.Directory,
                LastTouchedAtUtc = DateTimeOffset.UtcNow,
            };
            entry.Context = context;
        }
        Persist();
        return true;
    }

    public bool TryReattach(
        string contextId,
        string importId,
        string capability,
        int callbackPort,
        out InstantEditImportContext? context,
        out ResultCode code)
    {
        context = null;
        code = ResultCode.StaleContext;

        if (callbackPort is < 1 or > 65535)
        {
            code = ResultCode.InvalidCallbackPort;
            return false;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                code = ResultCode.ServerStopped;
                return false;
            }

            if (!IsSafeId(contextId) || !_contexts.TryGetValue(contextId, out var entry))
            {
                code = ResultCode.StaleContext;
                return false;
            }

            if (!string.Equals(entry.Context.ImportId, importId, StringComparison.Ordinal))
            {
                code = ResultCode.StaleContext;
                return false;
            }

            if (!CapabilityMatches(entry.Context.Capability, capability))
            {
                code = ResultCode.InvalidCapability;
                return false;
            }

            var refreshed = entry.Context with
            {
                PluginInstanceId = PluginInstanceId,
                // Native actor addresses are process-local redraw hints. Never
                // attach a saved context to whichever actor now occupies the
                // previous object-table index.
                CallbackPort = callbackPort,
                LastTouchedAtUtc = DateTimeOffset.UtcNow,
            };
            entry.Context = refreshed;
            context = refreshed;
        }

        Persist();
        code = ResultCode.ContextReattached;
        return true;
    }

    /// <summary>
    /// Update durable paths after Penumbra normalization moves files inside a
    /// source mod. The operation is deliberately keyed by Penumbra directory
    /// name so unrelated imported contexts are never rewritten.
    /// </summary>
    public bool RemapModPaths(
        string sourceModDirectory,
        string modRoot,
        IReadOnlyDictionary<string, string> relativePaths)
    {
        if (!ModPaths.IsSafeModName(sourceModDirectory) ||
            string.IsNullOrWhiteSpace(modRoot) || relativePaths.Count == 0)
            return false;

        var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in relativePaths)
        {
            if (!TryNormalizeRelativePath(pair.Key, out var oldPath) ||
                !TryNormalizeRelativePath(pair.Value, out var newPath))
                continue;
            remap[oldPath] = newPath;
            if (oldPath.StartsWith("Files/", StringComparison.OrdinalIgnoreCase))
                remap[oldPath[6..]] = newPath;
            else
                remap["Files/" + oldPath] = newPath;
        }
        if (remap.Count == 0)
            return false;

        string root;
        try
        {
            root = Path.GetFullPath(modRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        var changed = false;
        lock (_lock)
        {
            if (_disposed)
                return false;

            foreach (var entry in _contexts.Values)
            {
                var context = entry.Context;
                if (!string.Equals(context.SourceModDirectory, sourceModDirectory, StringComparison.OrdinalIgnoreCase))
                    continue;

                var updated = context;
                if (TryGetRemappedPath(context.TargetRelativePath, remap, out var relative))
                {
                    var contextRoot = string.IsNullOrWhiteSpace(context.SourceModRootPath)
                        ? root
                        : context.SourceModRootPath!;
                    try
                    {
                        var targetPath = Path.GetFullPath(Path.Combine(
                            contextRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
                        if (IsPathWithin(targetPath, contextRoot))
                        {
                            updated = updated with
                            {
                                TargetRelativePath = relative,
                                TargetFilePath = targetPath,
                                TargetFolder = Path.GetDirectoryName(targetPath) ?? updated.TargetFolder,
                                BackupTargetId = _backups?.Describe(sourceModDirectory, relative).Id,
                                BackupDirectory = _backups?.Describe(sourceModDirectory, relative).Directory,
                                LastTouchedAtUtc = DateTimeOffset.UtcNow,
                            };
                        }
                    }
                    catch
                    {
                        // A malformed remap cannot invalidate an otherwise
                        // usable context; the unchanged context remains safe.
                    }
                }

                if (updated.ResourceManifest is { } manifest)
                {
                    var manifestChanged = false;
                    var materials = manifest.Materials.Select(material =>
                    {
                        var materialResource = RemapLocator(material.Resource, sourceModDirectory, remap, ref manifestChanged);
                        var textures = material.Textures.Select(texture => texture with
                        {
                            Resource = RemapLocator(texture.Resource, sourceModDirectory, remap, ref manifestChanged),
                        }).ToArray();
                        return material with { Resource = materialResource, Textures = textures };
                    }).ToArray();
                    if (manifestChanged)
                        updated = updated with { ResourceManifest = manifest with { Materials = materials } };
                }

                if (!Equals(updated, context))
                {
                    entry.Context = updated;
                    changed = true;
                }
            }
        }

        if (changed)
            Persist();
        return changed;
    }

    private static SourceResourceLocator RemapLocator(
        SourceResourceLocator locator,
        string sourceModDirectory,
        IReadOnlyDictionary<string, string> remap,
        ref bool changed)
    {
        if (!string.Equals(locator.Kind, "mod", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(locator.SourceModDirectory, sourceModDirectory, StringComparison.OrdinalIgnoreCase) ||
            !TryGetRemappedPath(locator.SourceRelativePath, remap, out var relative))
            return locator;
        changed = true;
        return locator with { SourceRelativePath = relative };
    }

    private static bool TryGetRemappedPath(
        string? path,
        IReadOnlyDictionary<string, string> remap,
        out string relative)
    {
        relative = string.Empty;
        if (!TryNormalizeRelativePath(path, out var normalized))
            return false;
        if (!remap.TryGetValue(normalized, out var candidate) || string.IsNullOrWhiteSpace(candidate))
            return false;
        relative = candidate;
        return true;
    }

    private static bool TryNormalizeRelativePath(string? path, out string normalized)
        => PathRules.TryNormalizeRelativePath(path, out normalized);

    private static bool IsPathWithin(string path, string root)
        => PathRules.IsPathWithin(path, root);

    public bool TryBeginExport(
        string pluginInstanceId,
        string contextId,
        string exportId,
        string capability,
        string filePath,
        long size,
        string sha256,
        out ExportReservation? reservation,
        out ResultCode code,
        string? requestFingerprint = null)
    {
        reservation = null;
        code = ResultCode.InvalidContext;

        lock (_lock)
        {
            if (_disposed)
            {
                code = ResultCode.ServerStopped;
                return false;
            }

            var now = DateTimeOffset.UtcNow;

            if (!string.Equals(pluginInstanceId, PluginInstanceId, StringComparison.Ordinal))
            {
                code = ResultCode.PluginInstanceMismatch;
                return false;
            }

            if (!IsSafeId(contextId) || !_contexts.TryGetValue(contextId, out var entry))
            {
                code = ResultCode.StaleContext;
                return false;
            }

            if (!CapabilityMatches(entry.Context.Capability, capability))
            {
                code = ResultCode.InvalidCapability;
                return false;
            }

            if (!IsSafeId(exportId))
            {
                code = ResultCode.InvalidExportId;
                return false;
            }

            PruneExportsLocked(entry, now);

            if (entry.Exports.TryGetValue(exportId, out var previous))
            {
                if (string.Equals(previous.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                    previous.Size == size && string.Equals(previous.Sha256, sha256, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(previous.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
                {
                    reservation = new ExportReservation(entry.Context, previous.Completion.Task, false);
                    code = ResultCode.DuplicateExport;
                    return true;
                }

                code = ResultCode.DuplicateExportId;
                return false;
            }

            var completion = new TaskCompletionSource<ExportReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.Exports[exportId] = new ExportEntry
            {
                FilePath = filePath,
                Size = size,
                Sha256 = sha256,
                RequestFingerprint = requestFingerprint,
                Completion = completion,
                CreatedAt = now,
            };
            reservation = new ExportReservation(entry.Context, completion.Task, true);
            code = ResultCode.Accepted;
            return true;
        }
    }

    public bool TryAuthorizeOperation(
        string pluginInstanceId,
        string contextId,
        string capability,
        out InstantEditImportContext? context,
        out ResultCode code)
    {
        context = null;
        code = ResultCode.InvalidContext;
        lock (_lock)
        {
            if (_disposed)
            {
                code = ResultCode.ServerStopped;
                return false;
            }
            if (!string.Equals(pluginInstanceId, PluginInstanceId, StringComparison.Ordinal))
            {
                code = ResultCode.PluginInstanceMismatch;
                return false;
            }
            if (!IsSafeId(contextId) || !_contexts.TryGetValue(contextId, out var entry))
            {
                code = ResultCode.StaleContext;
                return false;
            }
            if (!CapabilityMatches(entry.Context.Capability, capability))
            {
                code = ResultCode.InvalidCapability;
                return false;
            }
            context = entry.Context;
            code = ResultCode.Accepted;
            return true;
        }
    }

    public void CompleteExport(string contextId, string exportId, ExportReceipt receipt)
    {
        var changed = false;
        lock (_lock)
        {
            if (_contexts.TryGetValue(contextId, out var context) && context.Exports.TryGetValue(exportId, out var export))
            {
                export.CompletedAt = DateTimeOffset.UtcNow;
                export.Completion.TrySetResult(receipt);
                PruneExportsLocked(context, DateTimeOffset.UtcNow);
                context.Context = context.Context with { LastTouchedAtUtc = DateTimeOffset.UtcNow };
                changed = true;
            }
        }
        if (changed)
            Persist();
    }

    public bool TryGetExportStatus(
        string pluginInstanceId,
        string contextId,
        string exportId,
        string capability,
        out Task<ExportReceipt>? completion,
        out ResultCode code)
    {
        completion = null;
        if (!TryAuthorizeOperation(pluginInstanceId, contextId, capability, out _, out code))
            return false;

        lock (_lock)
        {
            if (!_contexts.TryGetValue(contextId, out var entry) || !IsSafeId(exportId))
            {
                code = ResultCode.ExportNotFound;
                return false;
            }

            PruneExportsLocked(entry, DateTimeOffset.UtcNow);
            if (!entry.Exports.TryGetValue(exportId, out var export))
            {
                code = ResultCode.ExportNotFound;
                return false;
            }

            completion = export.Completion.Task;
            code = completion.IsCompleted ? ResultCode.ExportComplete : ResultCode.ExportPending;
            return true;
        }
    }

    public bool TryRevoke(
        string contextId,
        string importId,
        string capability,
        out ResultCode code)
    {
        var removed = false;
        lock (_lock)
        {
            if (_disposed)
            {
                code = ResultCode.ServerStopped;
                return false;
            }
            if (!IsSafeId(contextId) || !_contexts.TryGetValue(contextId, out var entry))
            {
                code = ResultCode.ContextRevoked;
                return true;
            }
            if (!string.Equals(entry.Context.ImportId, importId, StringComparison.Ordinal))
            {
                code = ResultCode.StaleContext;
                return false;
            }
            if (!CapabilityMatches(entry.Context.Capability, capability))
            {
                code = ResultCode.InvalidCapability;
                return false;
            }

            _contexts.Remove(contextId);
            CompletePendingLocked(entry, ResultCode.ContextRemoved);
            removed = true;
        }

        if (removed)
            Persist();
        code = ResultCode.ContextRevoked;
        return true;
    }

    public void RemoveContext(string contextId)
    {
        var removed = false;
        lock (_lock)
        {
            if (_contexts.Remove(contextId, out var context))
            {
                CompletePendingLocked(context, ResultCode.ContextRemoved);
                removed = true;
            }
        }
        if (removed)
            Persist();
    }

    private static void PruneExportsLocked(ContextEntry context, DateTimeOffset now)
    {
        foreach (var exportId in context.Exports
                     .Where(pair => pair.Value.CompletedAt is { } completed && now - completed > ReceiptRetention)
                     .Select(pair => pair.Key)
                     .ToArray())
            context.Exports.Remove(exportId);

        var completedExports = context.Exports
            .Where(pair => pair.Value.CompletedAt is not null)
            .OrderByDescending(pair => pair.Value.CompletedAt)
            .Skip(MaxCompletedReceiptsPerContext)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var exportId in completedExports)
            context.Exports.Remove(exportId);
    }

    private static void CompletePendingLocked(ContextEntry context, ResultCode code)
    {
        foreach (var export in context.Exports.Values)
            export.Completion.TrySetResult(new ExportReceipt(false, code, "the export context is no longer available"));
    }

    private static string? NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;
        try
        {
            return Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            throw new ArgumentException("The source mod root is invalid.", nameof(root));
        }
    }

    private static string? ResolveTargetRelativePath(
        string targetFilePath,
        string? sourceModRootPath,
        string? suppliedRelativePath)
    {
        var relative = suppliedRelativePath?.Replace('\\', '/').Trim();
        if (string.IsNullOrWhiteSpace(relative) && sourceModRootPath is not null &&
            IsPathWithin(targetFilePath, sourceModRootPath))
            relative = Path.GetRelativePath(sourceModRootPath, targetFilePath).Replace('\\', '/');

        if (string.IsNullOrWhiteSpace(relative))
            return null;
        if (!ModPaths.IsSafeRelativeModelPath(relative))
            throw new ArgumentException("The target-relative model path is invalid.", nameof(suppliedRelativePath));

        if (sourceModRootPath is not null)
        {
            var combined = Path.GetFullPath(Path.Combine(
                sourceModRootPath,
                relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathWithin(combined, sourceModRootPath) ||
                !string.Equals(combined, targetFilePath, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The target-relative path does not match the original model.", nameof(suppliedRelativePath));
        }

        return relative;
    }

    internal static bool IsSafeId(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 &&
           value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool CapabilityMatches(string expected, string? supplied)
    {
        try
        {
            var expectedBytes = Convert.FromBase64String(expected);
            var suppliedBytes = Convert.FromBase64String(supplied ?? string.Empty);
            return expectedBytes.Length == 32 &&
                   CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Whether a capability string decodes as a well-formed 32-byte token.</summary>
    private static bool IsValidCapabilityFormat(string capability)
    {
        try
        {
            return Convert.FromBase64String(capability).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private InstantEditImportContext RuntimeContext(PersistedExportContext saved)
    {
        var safeManifest = IsSafeResourceManifest(saved.ResourceManifest)
            ? saved.ResourceManifest
            : null;
        var sourceKind = saved.Version >= 2 ? saved.SourceKind! : InstantEditImportContext.ModSource;
        var resolvedGamePath = saved.Version >= 2 ? saved.ResolvedGamePath! : saved.GamePath;
        var destinationState = saved.Version >= 2 ? saved.DestinationState! : InstantEditImportContext.ReadyDestination;
        var backupTarget = destinationState == InstantEditImportContext.ReadyDestination && _backups is not null
            ? _backups.Describe(saved.SourceModDirectory!, saved.TargetRelativePath!)
            : null;
        return new InstantEditImportContext
        {
            PluginInstanceId = PluginInstanceId,
            ContextId = saved.ContextId,
            ImportId = saved.ImportId,
            Capability = saved.Capability,
            GamePath = saved.GamePath,
            SourceKind = sourceKind,
            ResolvedGamePath = resolvedGamePath,
            DestinationState = destinationState,
            ObjectIndex = saved.ObjectIndex,
            TargetFilePath = saved.TargetFilePath,
            TargetFolder = saved.TargetFolder,
            SourceModDirectory = saved.SourceModDirectory,
            SourceModStableId = saved.SourceModStableId,
            SourceModName = saved.SourceModName,
            SourceModRootPath = saved.SourceModRootPath,
            TargetRelativePath = saved.TargetRelativePath,
            TargetCollectionId = saved.TargetCollectionId,
            TargetCollectionName = saved.TargetCollectionName,
            CallbackPort = saved.CallbackPort,
            ResourceManifest = safeManifest,
            ResourceManifestStatus = safeManifest is not null ? "ready" : "capture_failed",
            BackupTargetId = backupTarget?.Id,
            BackupDirectory = backupTarget?.Directory,
            SourceOption = saved.SourceOption,
            SourceOptionStatus = saved.SourceOptionStatus,
            RacialScaling = saved.RacialScaling,
            LastTouchedAtUtc = saved.LastTouchedAtUtc,
        };
    }

    private static bool IsSafePersistedContext(PersistedExportContext saved)
    {
        if (saved.Version > InstantEditImportContext.CurrentVersion ||
            !IsSafeId(saved.ContextId) || !IsSafeId(saved.ImportId) ||
            !IsValidCapabilityFormat(saved.Capability) ||
            !ModPaths.IsSafeGamePath(saved.GamePath) ||
            saved.CallbackPort is < 1 or > 65535 ||
            saved.SourceModStableId == Guid.Empty ||
            saved.SourceOptionStatus is not ("unknown" or "default" or "ready" or "ambiguous") ||
            (saved.SourceOption is { } option &&
             (string.IsNullOrWhiteSpace(option.Membership) || option.Membership.Length > 512 ||
              option.GroupName is null || option.GroupName.Length > 512 ||
              option.OptionName is null || option.OptionName.Length > 512)) ||
            // A scaling that can't be read makes the context unusable rather than its exports unscaled.
            !RacialScaling.IsSafe(saved.RacialScaling))
            return false;
        if (saved.Version < 2)
            return ModPaths.IsSafeModName(saved.SourceModDirectory) &&
                   ModPaths.IsSafeLocalModelPath(saved.TargetFilePath) &&
                   ModPaths.IsSafeRelativeModelPath(saved.TargetRelativePath) &&
                   !string.IsNullOrWhiteSpace(saved.SourceModName) && !string.IsNullOrWhiteSpace(saved.TargetFolder);
        if (saved.SourceKind is not (InstantEditImportContext.ModSource or InstantEditImportContext.GameSource) ||
            !ModPaths.IsSafeGamePath(saved.ResolvedGamePath) ||
            saved.DestinationState is not (InstantEditImportContext.ReadyDestination or InstantEditImportContext.NewModRequiredDestination) ||
            saved.TargetCollectionId == Guid.Empty ||
            (saved.TargetCollectionName is not null && saved.TargetCollectionName.Length > 512))
            return false;
        if (saved.DestinationState == InstantEditImportContext.NewModRequiredDestination)
            return saved.SourceKind == InstantEditImportContext.GameSource && saved.TargetFilePath is null &&
                   saved.TargetFolder is null && saved.SourceModDirectory is null && saved.SourceModName is null &&
                   saved.SourceModRootPath is null && saved.TargetRelativePath is null;
        return ModPaths.IsSafeModName(saved.SourceModDirectory) &&
               ModPaths.IsSafeLocalModelPath(saved.TargetFilePath) &&
               ModPaths.IsSafeRelativeModelPath(saved.TargetRelativePath) &&
               !string.IsNullOrWhiteSpace(saved.SourceModName) && !string.IsNullOrWhiteSpace(saved.TargetFolder);
    }

    private static bool IsSafeResourceManifest(ResourceDependencyManifest? manifest)
    {
        if (manifest is null)
            return true;
        if (manifest.Version != ResourceDependencyManifest.CurrentVersion ||
            manifest.Materials.Count is < 1 or > 256 ||
            manifest.Manipulations is null ||
            manifest.Manipulations.Count > 4096 ||
            manifest.Manipulations.Any(item => item is not JsonObject) ||
            manifest.Manipulations.ToJsonString().Length > 4 * 1024 * 1024)
            return false;

        foreach (var material in manifest.Materials)
        {
            if (string.IsNullOrWhiteSpace(material.ModelMaterial) || material.ModelMaterial.Length > 512 ||
                !ModPaths.IsSafeGameResourcePath(material.GamePath, ".mtrl") || material.Textures.Count > 1024 ||
                !IsSafeResourceLocator(material.Resource))
                return false;
            foreach (var texture in material.Textures)
                if (!ModPaths.IsSafeGameResourcePath(texture.StoredGamePath, ".tex") ||
                    !ModPaths.IsSafeGameResourcePath(texture.EffectiveGamePath, ".tex") ||
                    !IsSafeResourceLocator(texture.Resource))
                    return false;
        }
        return true;
    }

    private static bool IsSafeResourceLocator(SourceResourceLocator locator)
    {
        if (locator.Sha256.Length != 64 || locator.Sha256.Any(c => !Uri.IsHexDigit(c)) ||
            !ModPaths.IsSafeGameResourcePath(locator.GamePath, ".mtrl", ".tex"))
            return false;
        if (locator.Kind == "game")
            return locator.SourceModDirectory is null && locator.SourceModStableId is null && locator.SourceRelativePath is null;
        return locator.Kind == "mod" && ModPaths.IsSafeModName(locator.SourceModDirectory) &&
               locator.SourceModStableId != Guid.Empty &&
               ModPaths.IsSafeRelativeResourcePath(locator.SourceRelativePath);
    }

    /// <summary> One context and its exports, as the test tools report them. </summary>
    public sealed record ContextSummary(
        PersistedExportContext Context,
        int PendingExports,
        IReadOnlyList<(string ExportId, string FilePath, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, ReceiptSummary? Receipt)> Exports);

    /// <summary> An export receipt as the test tools report it, with the code as its wire string. </summary>
    public sealed record ReceiptSummary(
        bool Success,
        string Code,
        string Message,
        IReadOnlyList<string>? Warnings,
        string? TargetFilePath,
        string? DestinationName)
    {
        public static ReceiptSummary From(ExportReceipt receipt)
            => new(receipt.Success, receipt.Code.Wire(), receipt.Message, receipt.Warnings, receipt.TargetFilePath,
                receipt.DestinationName);
    }

    /// <summary> The contexts this instance holds, newest first, with their export receipts. </summary>
    public IReadOnlyList<ContextSummary> Summaries()
    {
        lock (_lock)
        {
            return _contexts.Values
                .OrderByDescending(entry => entry.Context.LastTouchedAtUtc)
                .Select(entry => new ContextSummary(
                    PersistedExportContext.FromContext(entry.Context),
                    entry.Exports.Values.Count(export => export.CompletedAt is null),
                    entry.Exports
                        .OrderByDescending(pair => pair.Value.CreatedAt)
                        .Select(pair => (pair.Key, pair.Value.FilePath, pair.Value.CreatedAt, pair.Value.CompletedAt,
                            pair.Value.Completion.Task.IsCompletedSuccessfully ? ReceiptSummary.From(pair.Value.Completion.Task.Result) : null))
                        .ToArray()))
                .ToArray();
        }
    }

    private void Persist()
    {
        if (_persist is null)
            return;

        // Keep snapshot creation and the external save callback in one ordered
        // critical section. A later mutation can then never persist before an
        // older snapshot and subsequently be overwritten by it.
        lock (_persistenceLock)
        {
            List<PersistedExportContext> snapshot;
            lock (_lock)
            {
                // Dispose cleared the contexts; saving now would record every one of them as deleted.
                if (_disposed)
                    return;
                var cutoff = DateTimeOffset.UtcNow - (_retention?.Invoke() ?? ExportContextSessionStore.Retention);
                foreach (var expired in _contexts
                             .Where(pair => pair.Value.Context.LastTouchedAtUtc < cutoff)
                             .Select(pair => pair.Key).ToArray())
                {
                    CompletePendingLocked(_contexts[expired], ResultCode.StaleContext);
                    _contexts.Remove(expired);
                }
                snapshot = _contexts.Values
                    .Select(entry => PersistedExportContext.FromContext(entry.Context))
                    .Concat(_unloadable)
                    .ToList();
            }

            _persist(snapshot);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ExportContextRegistry));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var context in _contexts.Values)
                CompletePendingLocked(context, ResultCode.ServerStopped);
            _contexts.Clear();
        }
    }
}
