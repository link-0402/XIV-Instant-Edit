using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using static InstantEdit.Services.PenumbraMods.ModFiles;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The Penumbra side of texture editing: opening a texture from a mod or the game, saving it back
/// into its mod or a new one, texture variants as options of one group, and the refresh after a save.
/// </summary>
internal sealed class TextureModBackend : ITextureEditBackend
{
    internal const string OriginalTextureOptionName = "Original";
    /// <summary>The extension of a conversion's file until it is done.</summary>
    internal const string ConvertingExtension = ".converting";
    private static readonly TimeSpan ConvertTimeout = TimeSpan.FromMinutes(3);

    private readonly PenumbraIpc _ipc;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly IDataManager _data;
    private readonly ModelBackupStore _backups;
    private readonly SemaphoreSlim _exportGate;
    private readonly SourceMods _sources;
    private readonly ModActivation _activation;
    private readonly TrySetModSetting _trySetModSetting;
    private readonly RedrawObject _redrawObject;
    private readonly Func<string?> _author;

    public TextureModBackend(PenumbraIpc ipc, IFramework framework, IObjectTable objects, IDataManager data,
        ModelBackupStore backups, SemaphoreSlim exportGate, SourceMods sources, ModActivation activation, Func<string?>? author = null)
    {
        _author = author ?? (() => null);
        _ipc = ipc;
        _framework = framework;
        _objects = objects;
        _data = data;
        _backups = backups;
        _exportGate = exportGate;
        _sources = sources;
        _activation = activation;
        _trySetModSetting = ipc.TrySetModSetting;
        _redrawObject = ipc.RedrawObject;
    }

    /// <summary>Starts a mapping fingerprint of the game paths mapped to one file; older ones hashed all of meta.json.</summary>
    private const string MappingFingerprintVersion = "paths:";

    async Task ITextureEditBackend.ConvertAsync(string input, string output, TextureType format, bool mipMaps)
    {
        TextureFiles.EnsureLocalPath(input);
        TextureFiles.EnsureLocalPath(output);
        if (string.Equals(Path.GetFullPath(input), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Texture conversions require a separate output file.");
        if (File.Exists(output)) File.Delete(output);
        await ConvertableAsync(input, output, format, mipMaps, source => ConvertWithinAsync(output, file =>
        {
            // Penumbra does the conversion: while it is unloaded a save waits for it, as the checks after this do.
            try { return _ipc.ConvertTextureFile(source, file, format, mipMaps); }
            catch (IpcNotReadyError) { throw new TextureWaitException("Penumbra isn't available right now."); }
        }, ConvertTimeout)).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a conversion on what Penumbra can take: it fails on a TEX that has mipmaps when the new TEX is to have none, so it gets
    /// the texture without them, from a file beside <paramref name="output"/> that is deleted after.
    /// </summary>
    internal static async Task ConvertableAsync(string input, string output, TextureType format, bool mipMaps, Func<string, Task> convert)
    {
        if (mipMaps || format is TextureType.Targa || !string.Equals(Path.GetExtension(input), ".tex", StringComparison.OrdinalIgnoreCase) ||
            TextureFiles.WithoutMips(await File.ReadAllBytesAsync(input).ConfigureAwait(false)) is not { } single)
        {
            await convert(input).ConfigureAwait(false);
            return;
        }
        var file = Path.Combine(Path.GetDirectoryName(output)!, Guid.NewGuid().ToString("N") + ".tex");
        try
        {
            await File.WriteAllBytesAsync(file, single).ConfigureAwait(false);
            await convert(file).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* goes with its work folder */ }
        }
    }

    /// <summary>
    /// Runs a conversion into a file of its own beside <paramref name="output"/>, which gets it once it is done. One that hangs is
    /// given up on, so what waits for it goes on; whatever it still writes never becomes the output and is deleted when it ends.
    /// </summary>
    internal static async Task ConvertWithinAsync(string output, Func<string, Task> convert, TimeSpan timeout)
    {
        // Not a TGA by name: a session's watched folder takes those for variants.
        var file = Path.Combine(Path.GetDirectoryName(output)!, Guid.NewGuid().ToString("N") + ConvertingExtension);
        var conversion = convert(file);
        try
        {
            if (await Task.WhenAny(conversion, Task.Delay(timeout)).ConfigureAwait(false) != conversion)
                throw new TimeoutException("Penumbra took too long to convert the texture.");
            await conversion.ConfigureAwait(false);
            File.Move(file, output, true);
        }
        catch
        {
            _ = DeleteOnceEndedAsync(conversion, file);
            throw;
        }
    }

    private static async Task DeleteOnceEndedAsync(Task conversion, string file)
    {
        try { await conversion.ConfigureAwait(false); }
        catch { /* its caller has the error, or gave up on it */ }
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* goes with its work folder */ }
    }

    async Task<TextureSource> ITextureEditBackend.CaptureAsync(TextureEditRequest request, CancellationToken token)
    {
        if (!IsSafeGameResourcePath(request.GamePath, ".tex")) throw new IOException("Select a valid TEX game resource.");
        if (request.Copy is { } copy) return await CaptureCopyAsync(request, copy, token).ConfigureAwait(false);
        var vanilla = string.IsNullOrEmpty(request.ModDirectory);
        var resolvedGamePath = vanilla ? NormalizeGamePath(request.ActualPath) : "";
        var collection = (request.ObjectIndex ?? (vanilla ? request.CollectionObjectIndex : null)) is { } index
            ? await _ipc.GetCollectionTargetAsync(index).ConfigureAwait(false)
            : null;
        var actor = await _framework.RunOnFrameworkThread(() =>
        {
            var obj = request.ObjectIndex is { } i ? _objects[i] : null;
            if (request.ObjectIndex.HasValue && (obj is null || obj.Address.ToInt64() != request.ActorAddress))
                throw new IOException("The selected character changed. Refresh the character list.");
            return (Id: obj?.GameObjectId ?? 0UL, Name: obj is null ? "" : ActorLabel(obj));
        }).ConfigureAwait(false);
        byte[] bytes;
        var modRoot = request.ModRoot;
        var modDirectory = request.ModDirectory;
        var relative = request.RelativePath;
        if (vanilla)
        {
            if (Path.IsPathRooted(request.ActualPath)) throw new IOException("This external file has no verified Penumbra destination.");
            if (!IsSafeGameResourcePath(resolvedGamePath, ".tex")) throw new IOException("The vanilla texture path is invalid.");
            if (!IsSafeNewModName(request.NewModName)) throw new IOException("Enter a valid, unused name for the new texture mod.");
            if (collection is null) throw new IOException("The character's collection is unavailable. Refresh and try again.");
            var root = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
            if (string.IsNullOrEmpty(root)) throw new IOException("Penumbra's mod folder is unavailable.");
            modDirectory = request.NewModName;
            modRoot = Path.Combine(root, modDirectory);
            relative = "Files/" + request.GamePath;
            TextureFiles.EnsureLocalPath(modRoot);
            await EnsureNewTextureModNameAsync(modDirectory, modRoot).ConfigureAwait(false);
            bytes = await _framework.RunOnFrameworkThread(() => _data.GetFile(resolvedGamePath)?.Data.ToArray()
                ?? throw new IOException("The vanilla texture could not be read.")).ConfigureAwait(false);
        }
        else
        {
            await ValidateTextureDestinationAsync(modDirectory, modRoot, relative, request.ActualPath, token).ConfigureAwait(false);
            bytes = TextureFiles.Read(request.ActualPath);
        }
        var header = TextureFiles.ReadOriginal(bytes).Header;
        var session = new TextureEditSession
        {
            GamePath = request.GamePath, ResolvedGamePath = resolvedGamePath,
            ModDirectory = modDirectory, ModRoot = modRoot, RelativePath = relative,
            NewModName = request.NewModName, JobId = request.JobId, NeedsMod = vanilla, SetupPending = vanilla,
            ObjectIndex = request.ObjectIndex, ActorAddress = request.ActorAddress, ActorId = actor.Id, ActorName = actor.Name,
            CollectionId = collection?.Id, CollectionName = collection?.Name ?? "",
            Format = header.Format, Width = header.Width, Height = header.Height, MipMaps = header.Mips > 1,
            LastCommittedHash = vanilla ? "" : TextureFiles.Hash(bytes),
            MappingFingerprint = vanilla ? "" : TextureMappingFingerprint(modRoot, relative),
        };
        await ValidateLiveTextureMappingAsync(session, vanilla ? resolvedGamePath : request.ActualPath).ConfigureAwait(false);
        return new TextureSource(bytes, session);
    }

    /// <summary>
    /// Opens a texture as a copy for one material (<see cref="TextureCopies"/>). The session already has the copy's
    /// game path and file in the material's mod; its first save writes them.
    /// </summary>
    private async Task<TextureSource> CaptureCopyAsync(TextureEditRequest request, TextureCopyMaterial copy, CancellationToken token)
    {
        var vanilla = string.IsNullOrEmpty(request.ModDirectory);
        var materialFile = Path.Combine(copy.ModRoot, copy.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        await ValidateTextureDestinationAsync(copy.ModDirectory, copy.ModRoot, copy.RelativePath, materialFile, token, ".mtrl").ConfigureAwait(false);
        var collection = request.ObjectIndex is { } index ? await _ipc.GetCollectionTargetAsync(index).ConfigureAwait(false) : null;
        var actor = await _framework.RunOnFrameworkThread(() =>
        {
            var obj = request.ObjectIndex is { } i ? _objects[i] : null;
            if (obj is null || obj.Address.ToInt64() != request.ActorAddress)
                throw new IOException("The selected character changed. Refresh the character list.");
            return (Id: obj.GameObjectId, Name: ActorLabel(obj));
        }).ConfigureAwait(false);
        byte[] bytes;
        string source;
        if (vanilla)
        {
            source = NormalizeGamePath(request.ActualPath);
            if (Path.IsPathRooted(request.ActualPath) || !IsSafeGameResourcePath(source, ".tex"))
                throw new IOException("The texture has no verified source.");
            bytes = await _framework.RunOnFrameworkThread(() => _data.GetFile(source)?.Data.ToArray()
                ?? throw new IOException("The game texture could not be read.")).ConfigureAwait(false);
        }
        else
        {
            await ValidateTextureDestinationAsync(request.ModDirectory, request.ModRoot, request.RelativePath, request.ActualPath, token).ConfigureAwait(false);
            source = request.ActualPath;
            bytes = TextureFiles.Read(request.ActualPath);
        }
        var header = TextureFiles.ReadOriginal(bytes).Header;
        var id = Guid.NewGuid();
        var (plan, gamePath, relative) = TextureCopies.Plan(TextureFiles.Read(materialFile), copy.GamePath, copy.RelativePath,
            request.GamePath, source, id);
        var session = new TextureEditSession
        {
            Id = id, GamePath = request.GamePath, ModDirectory = copy.ModDirectory, ModRoot = copy.ModRoot, RelativePath = relative,
            ObjectIndex = request.ObjectIndex, ActorAddress = request.ActorAddress, ActorId = actor.Id, ActorName = actor.Name,
            CollectionId = collection?.Id, CollectionName = collection?.Name ?? "",
            Format = header.Format, Width = header.Width, Height = header.Height, MipMaps = header.Mips > 1,
            PendingCopy = plan,
        };
        // The actor must show the texture being copied, under the path the material names.
        await ValidateLiveTextureMappingAsync(session, source).ConfigureAwait(false);
        return new TextureSource(bytes, session with { GamePath = gamePath });
    }

    /// <summary>
    /// Checks a copy's first save can go through: the material is still in its registered mod and names the texture.
    /// Nothing is checked against the actor, which shows the original texture until the copy exists.
    /// </summary>
    private async Task CheckCopyAsync(TextureEditSession session, TextureCopyPlan plan, CancellationToken token)
    {
        var materialFile = Path.Combine(session.ModRoot, plan.MaterialRelativePath.Replace('/', Path.DirectorySeparatorChar));
        await ValidateTextureDestinationAsync(session.ModDirectory, session.ModRoot, plan.MaterialRelativePath, materialFile, token, ".mtrl").ConfigureAwait(false);
        _ = TextureCopies.ReadMaterial(session.ModRoot, plan);
    }

    private async Task EnsureNewTextureModNameAsync(string name, string path)
    {
        var exists = await _framework.RunOnFrameworkThread(() => _ipc.GetMods().Any(m =>
            string.Equals(m.Directory, name, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))).ConfigureAwait(false);
        if (exists || Directory.Exists(path) || File.Exists(path)) throw new TextureConflictException("That mod name is already in use. Start a session with a different name.");
    }

    /// <param name="extension">The file's kind: a texture, or the material a texture copy is made for.</param>
    private async Task ValidateTextureDestinationAsync(string mod, string root, string relative, string file, CancellationToken token,
        string extension = ".tex")
    {
        if (!IsSafeModName(mod) || !IsSafeGameResourcePath(relative, extension)) throw new IOException("Invalid texture destination.");
        TextureFiles.EnsureLocalPath(root);
        TextureFiles.EnsureLocalPath(file);
        if (!PathRules.IsPathWithin(file, root) || !string.Equals(Path.GetFullPath(Path.Combine(root, relative)), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
            throw new TextureConflictException("The texture no longer belongs to its original mod folder.");
        token.ThrowIfCancellationRequested();
        var available = await _framework.RunOnFrameworkThread(() => _ipc.Available).ConfigureAwait(false);
        var registered = available ? await _sources.ResolveModScanAsync(mod, null).ConfigureAwait(false) : null;
        // Penumbra lists no mods while it is unavailable, and not every mod while it loads them again.
        if (!available)
            throw new TextureWaitException("Penumbra isn't available right now.");
        if (registered is null && Directory.Exists(root) && File.Exists(file))
            throw new TextureWaitException("Penumbra doesn't list the texture's mod right now.", modUnlisted: true);
        if (registered is null || !registered.CandidateRoots.Any(candidate =>
                string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) ||
                (Path.GetFileName(candidate).Equals("Files", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(Path.GetDirectoryName(Path.GetFullPath(candidate)), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))) ||
            !File.Exists(file))
            throw new TextureConflictException("The texture's mod is missing or moved. Reopen the texture from On Screen or its mod window.");
    }

    /// <summary> The actor as a session keeps it: You for your character, else its name. Call on the framework thread. </summary>
    private string ActorLabel(Dalamud.Game.ClientState.Objects.Types.IGameObject obj)
        => Actors.ActorLabels.Label(obj.Name.ToString(), _objects.LocalPlayer?.Name.ToString());

    /// <summary> The session's actor when it is there, whatever its address: that changes with every game start. Call on the framework thread. </summary>
    /// <remarks> Sessions saved before your character was called You hold its real name, which still matches. </remarks>
    private Dalamud.Game.ClientState.Objects.Types.IGameObject? FindTextureActor(TextureEditSession session)
    {
        var obj = session.ObjectIndex is { } i ? _objects[i] : null;
        return obj is not null && obj.GameObjectId == session.ActorId &&
            (ActorLabel(obj) == session.ActorName || obj.Name.ToString() == session.ActorName) ? obj : null;
    }

    /// <summary> Whether a save should say that the session's actor is gone. Your character is redrawn with every save, so it never is. </summary>
    internal static bool WarnsMissingActor(TextureEditSession session, string? playerName)
        => session.ObjectIndex.HasValue && Actors.ActorLabels.Label(session.ActorName, playerName) != Actors.ActorLabels.You;

    /// <summary>
    /// Checks, when a session opens, that the actor draws the session's texture from the expected file.
    /// Saves don't check: they go through whatever the character shows right now.
    /// </summary>
    private async Task ValidateLiveTextureMappingAsync(TextureEditSession session, string expected)
    {
        if (!session.ObjectIndex.HasValue) return;
        await _framework.RunOnFrameworkThread(() =>
        {
            if (FindTextureActor(session) is not { } actor || actor.Address.ToInt64() != session.ActorAddress)
                throw new TextureConflictException("The selected character changed. Refresh and reopen the texture.");
            // Penumbra has no paths for an actor without a draw object.
            var shown = _ipc.GetResourcePaths((ushort)session.ObjectIndex.Value)?
                .Where(p => p.Value.Contains(session.GamePath, StringComparer.OrdinalIgnoreCase))
                .Select(p => p.Key)
                .ToList() ?? [];
            if (!shown.Any(file => SameTextureFile(file, expected)))
                throw new TextureConflictException("The character's texture mapping changed. Refresh and reopen the texture.");
        }).ConfigureAwait(false);
    }

    /// <summary>A resolved path from Penumbra against a session file: game paths by text, files on disk by location.</summary>
    private static bool SameTextureFile(string resolved, string file)
        => string.Equals(resolved, file, StringComparison.OrdinalIgnoreCase) || PathRules.SamePhysicalPath(resolved, file);

    /// <summary>The game paths a mod maps to one of its files, lower case, from its default data and every option.</summary>
    internal static SortedSet<string> TextureGamePaths(string root, string relativePath)
    {
        var meta = LoadV4ModMetadata(root);
        var file = ModRelativeKey(relativePath);
        var gamePaths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var container in DataContainers(meta))
            if (container["Files"] is JsonObject files)
                foreach (var (gamePath, mapped) in files)
                    if (JsonString(mapped) is { } path && string.Equals(ModRelativeKey(path), file, StringComparison.OrdinalIgnoreCase))
                        gamePaths.Add(PathRules.NormalizeGamePath(gamePath).ToLowerInvariant());
        return gamePaths;
    }

    /// <summary>
    /// Fingerprints what a save relies on in the mod's metadata: the game paths mapped to the session's file.
    /// Penumbra, Blender exports and other tools rewrite meta.json for option names, other files, attribute
    /// groups, EST entries and its LastWrite stamp, none of which changes what the file is used for.
    /// </summary>
    internal static string TextureMappingFingerprint(string root, string relativePath)
        => MappingFingerprint(TextureGamePaths(root, relativePath));

    internal static string MappingFingerprint(IEnumerable<string> gamePaths)
        => MappingFingerprintVersion + TextureFiles.Hash(Encoding.UTF8.GetBytes(string.Join('\n', gamePaths)));

    /// <summary>Penumbra writes a mod's relative paths with backslashes and in lower case; sessions keep them as found on disk.</summary>
    internal static string ModRelativeKey(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized.TrimStart('/');
    }

    /// <summary>
    /// Throws a conflict when the mod maps the session's file to other game paths than when the session
    /// opened. A session from an earlier version kept a hash of all of meta.json; it takes the current
    /// mapping on its next save, as long as the mod still uses the file.
    /// </summary>
    private static void EnsureTextureMapping(TextureEditSession session)
    {
        var gamePaths = TextureGamePaths(session.ModRoot, session.RelativePath);
        var fingerprint = MappingFingerprint(gamePaths);
        if (fingerprint == session.MappingFingerprint)
            return;
        if (gamePaths.Count > 0 && !session.MappingFingerprint.StartsWith(MappingFingerprintVersion, StringComparison.Ordinal))
        {
            session.MappingFingerprint = fingerprint;
            return;
        }
        throw new TextureConflictException(gamePaths.Count == 0
            ? "The mod no longer uses this texture's file. Reopen the texture from On Screen or its mod window."
            : "The mod now uses this texture's file differently. Reconnect its session in the History tab to keep editing it.");
    }

    internal static void EnsureTextureMappingForRegression(TextureEditSession session) => EnsureTextureMapping(session);

    async Task<TextureCommit> ITextureEditBackend.CommitAsync(TextureEditSession session, byte[] tex, Func<bool> stillCurrent, CancellationToken token)
    {
        TextureFiles.ValidateCommit(tex, session);
        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            string backup = "";
            if (session.PendingCopy is { } copy)
            {
                await CheckCopyAsync(session, copy, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return CommitCopy(session, copy, tex, _backups, stillCurrent);
            }
            if (session.NeedsMod && session.JobId is { } job && Directory.Exists(session.ModRoot))
            {
                // Another texture of the same Painter project created the mod; this one joins it.
                if (ReadModStableIdentifier(session.ModRoot) != job)
                    throw new TextureConflictException("Another mod now uses this Painter project's mod name. Rename one of them, then reopen the texture.");
                token.ThrowIfCancellationRequested();
                if (!stillCurrent()) throw new OperationCanceledException("A newer save is pending.");
                AddGameTextureToMod(session.ModRoot, session.GamePath, tex);
                session.NeedsMod = false;
                session.MappingFingerprint = TextureMappingFingerprint(session.ModRoot, session.RelativePath);
                return new TextureCommit(TextureFiles.Hash(tex), "", "Texture saved");
            }
            if (session.NeedsMod)
            {
                await EnsureNewTextureModNameAsync(session.ModDirectory, session.ModRoot).ConfigureAwait(false);
                TextureFiles.EnsureLocalPath(session.ModRoot);
                var staging = session.ModRoot + $".instant-edit-{session.Id:N}.tmp";
                TextureFiles.EnsureLocalPath(staging);
                if (Directory.Exists(staging)) throw new IOException("A previous temporary folder still exists; open its parent folder to inspect it.");
                Directory.CreateDirectory(staging);
                try
                {
                    StageGameTextureMod(staging, session.ModDirectory, session.GamePath, tex, session.JobId, _author());
                    token.ThrowIfCancellationRequested();
                    if (!stillCurrent()) throw new OperationCanceledException("A newer save is pending.");
                    var mappingFingerprint = TextureMappingFingerprint(staging, session.RelativePath);
                    Directory.Move(staging, session.ModRoot);
                    session.NeedsMod = false;
                    session.MappingFingerprint = mappingFingerprint;
                }
                finally
                {
                    // This unique staging directory contains only files produced by this call.
                    if (Directory.Exists(staging)) DeleteTextureStaging(staging, session.ModRoot + $".instant-edit-{session.Id:N}.tmp");
                }
            }
            else
            {
                await ValidateTextureDestinationAsync(session.ModDirectory, session.ModRoot, session.RelativePath, session.TargetFile, token).ConfigureAwait(false);
                EnsureTextureMapping(session);
                backup =TextureFiles.Replace(session.TargetFile, session.ModRoot, session.RelativePath,
                    session.ModDirectory, tex, session.LastCommittedHash, _backups, () =>
                    {
                        EnsureTextureMapping(session);
                        return stillCurrent();
                    }, token);
            }
            return new TextureCommit(TextureFiles.Hash(tex), backup, "Texture saved");
        }
        finally { _exportGate.Release(); }
    }

    /// <summary>
    /// Writes a session's pending copy (<see cref="TextureCopies.Write"/>). The commit names the material's backup and its
    /// hashes before and after; an after-hash that can't be read is empty. Without the before-hash the commit names no backup,
    /// so the history gets no copy entry: an empty one would read as "the material wasn't there".
    /// </summary>
    internal static TextureCommit CommitCopy(TextureEditSession session, TextureCopyPlan copy, byte[] tex, ModelBackupStore backups, Func<bool> stillCurrent)
    {
        // The material's backup stays in the backup store; the copy has none, so Restore puts back the captured original.
        var backup = TextureCopies.Write(session.ModRoot, session.ModDirectory, session.RelativePath, copy, tex, backups, stillCurrent);
        session.PendingCopy = null;
        session.MappingFingerprint = TextureMappingFingerprint(session.ModRoot, session.RelativePath);
        static string HashOf(string file)
        {
            try { return TextureFiles.Hash(TextureFiles.Read(file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
        }
        var material = Path.Combine(session.ModRoot, copy.MaterialRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var beforeHash = HashOf(backup);
        return beforeHash.Length == 0
            ? new TextureCommit(TextureFiles.Hash(tex), "", "Texture copy saved")
            : new TextureCommit(TextureFiles.Hash(tex), "", "Texture copy saved", backup, copy.MaterialRelativePath, beforeHash, HashOf(material));
    }

    async Task ITextureEditBackend.CheckAsync(TextureEditSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (session.PendingCopy is { } copy)
        {
            await CheckCopyAsync(session, copy, token).ConfigureAwait(false);
            return;
        }
        // The first save of a vanilla texture checks its new mod's name while creating it.
        if (session.NeedsMod) return;
        await ValidateTextureDestinationAsync(session.ModDirectory, session.ModRoot, session.RelativePath, session.TargetFile, token).ConfigureAwait(false);
        EnsureTextureMapping(session);
    }

    async Task<TextureRebase> ITextureEditBackend.RebaseAsync(TextureEditSession session, CancellationToken token)
    {
        if (session.NeedsMod)
            throw new IOException("This texture's mod hasn't been created. Discard the session and open the texture again.");
        if (session.PendingCopy is not null)
            throw new IOException("This texture's copy hasn't been made. Discard the session and make the copy again.");
        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await ValidateTextureDestinationAsync(session.ModDirectory, session.ModRoot, session.RelativePath, session.TargetFile, token).ConfigureAwait(false);
            var gamePaths = TextureGamePaths(session.ModRoot, session.RelativePath);
            if (gamePaths.Count == 0)
                throw new IOException("The mod no longer uses this texture's file. Open the texture again from On Screen or its mod window.");
            var bytes = TextureFiles.Read(session.TargetFile);
            var header = TextureFiles.ReadOriginal(bytes).Header;
            var variants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var variant in session.Variants.Where(v => v.RelativePath.Length > 0 && File.Exists(session.VariantTargetFile(v))))
                variants[variant.Name] = TextureFiles.Hash(TextureFiles.Read(session.VariantTargetFile(variant)));
            return new TextureRebase(TextureFiles.Hash(bytes), MappingFingerprint(gamePaths), header.Format, header.Width, header.Height, variants);
        }
        finally { _exportGate.Release(); }
    }

    async Task<string> ITextureEditBackend.RefreshAsync(IReadOnlyList<TextureRefresh> items, CancellationToken token)
    {
        var warnings = new List<string>();
        try
        {
            token.ThrowIfCancellationRequested();
            // Resolve names off the framework thread: meta.json can be large, and the artist may
            // have renamed the group or option in Penumbra since it was created.
            var selections = new List<(TextureEditSession Session, (string Group, string Option) Selected)>();
            foreach (var (session, showOption) in items)
            {
                var select = showOption.HasValue && session is { VariantGroupId: not null, CollectionId: not null, NeedsMod: false };
                var selection = select ? ReadTextureVariantSelection(session.ModRoot, session.VariantGroupId!.Value, showOption!.Value) : null;
                if (select && selection is null)
                    warnings.Add("The variant option no longer exists in Penumbra; select it there manually.");
                else if (selection is { } selected)
                    selections.Add((session, selected));
            }
            var mods = items.Select(item => item.Session).GroupBy(s => s.ModDirectory, StringComparer.OrdinalIgnoreCase).ToList();
            // Adding an already registered mod is unnecessary; this also retries registration after a failed first save.
            var registered = await _framework.RunOnFrameworkThread(() =>
                _ipc.GetMods().Select(m => m.Directory).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
            foreach (var mod in mods.Where(mod => !registered.Contains(mod.Key) && mod.Any(s => s.SetupPending)))
            {
                token.ThrowIfCancellationRequested();
                var added = await _activation.AddNewModAsync(mod.Key).ConfigureAwait(false);
                if (added is not null) warnings.Add(added.Message);
            }
            await _framework.RunOnFrameworkThread(() =>
            {
                foreach (var mod in mods)
                {
                    token.ThrowIfCancellationRequested();
                    var reload = _activation.ReloadModOnFramework(mod.Key);
                    if (reload is not null) warnings.Add(reload.Message);
                    foreach (var target in mod.Where(s => s.SetupPending && s.CollectionId.HasValue).GroupBy(s => s.CollectionId!.Value))
                    {
                        var configure = _activation.ConfigureModForCollectionOnFramework(mod.Key, target.Key, target.First().CollectionName,
                            setPriority: false, priority: 0, redraw: false);
                        if (!configure.Success) warnings.Add(configure.Message);
                        warnings.AddRange(configure.WarningList);
                        if (configure.Success && warnings.Count == 0)
                            foreach (var session in target) session.SetupPending = false;
                    }
                }
                foreach (var (session, selected) in selections)
                {
                    var result = _trySetModSetting.Invoke(session.CollectionId!.Value, session.ModDirectory, selected.Group, selected.Option, session.ModDirectory);
                    if (result is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                        warnings.Add($"Could not select \"{selected.Option}\" in {session.CollectionName} ({result}).");
                }
                var redrawn = new HashSet<int>();
                foreach (var session in items.Select(item => item.Session))
                {
                    try
                    {
                        if (FindTextureActor(session) is not null)
                        {
                            if (session.ObjectIndex != _objects.LocalPlayer?.ObjectIndex && redrawn.Add(session.ObjectIndex!.Value))
                                _redrawObject.Invoke(session.ObjectIndex!.Value);
                        }
                        else if (WarnsMissingActor(session, _objects.LocalPlayer?.Name.ToString())) warnings.Add("The selected character is missing, so its redraw was skipped.");
                    }
                    catch (Exception error) { warnings.Add("Selected character redraw failed: " + error.Message); }
                }
                var owned = _activation.RedrawPlayerOwnedEntitiesOnFramework();
                if (owned is not null) warnings.Add(owned);
            }).ConfigureAwait(false);
        }
        catch (Exception error) { warnings.Add(error.Message); }
        var noun = items.Count == 1 ? "Texture" : "Textures";
        return warnings.Count == 0 ? $"{noun} saved and redrawn" : $"{noun} saved; refresh needs attention: " + string.Join(" ", warnings.Distinct());
    }

    /// <param name="identifier">The mod's Penumbra identifier; a Painter project passes its job id so its later textures can find the mod.</param>
    internal static void StageGameTextureMod(string staging, string name, string gamePath, byte[] bytes, Guid? identifier = null,
        string? author = null)
    {
        if (!IsSafeNewModName(name) || !IsSafeGameResourcePath(gamePath, ".tex")) throw new IOException("Invalid vanilla texture destination.");
        _ = TextureFiles.ReadTex(bytes);
        var relative = "Files/" + gamePath;
        WriteBytesAtomic(staging, relative, bytes);
        var meta = CreateV4ModMetadata(
            name,
            AuthorOrDefault(author),
            $"Texture edit for {gamePath}",
            "",
            new JsonObject
        {
            ["Files"] = new JsonObject { [gamePath] = relative },
            ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        if (identifier is { } id) meta["Identifier"] = id.ToString("D");
        WriteJsonAtomic(Path.Combine(staging, "meta.json"), meta);
    }

    /// <summary>
    /// Adds a vanilla texture override to an existing mod's default option (a Painter project's shared mod). Refused when the mod
    /// already uses the file; when meta.json can't be written, the file goes again.
    /// </summary>
    internal static void AddGameTextureToMod(string modRoot, string gamePath, byte[] bytes)
    {
        if (!IsSafeGameResourcePath(gamePath, ".tex")) throw new IOException("Invalid vanilla texture destination.");
        _ = TextureFiles.ReadTex(bytes);
        TextureFiles.EnsureLocalPath(modRoot);
        var relative = "Files/" + gamePath;
        // Read, changed and written under the gate every writer of a mod's meta.json takes, so a Studio save isn't lost.
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            if (meta["DefaultData"] is not JsonObject defaults) throw new InvalidDataException("The mod has no default option.");
            if (defaults["Files"] is not JsonObject files)
            {
                files = new JsonObject();
                defaults["Files"] = files;
            }
            var target = Path.GetFullPath(Path.Combine(modRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            var existed = File.Exists(target);
            // One nothing maps was left by a save that stopped before meta.json: it is written over.
            var unused = existed && !MappedModFiles(meta).Any(file => string.Equals(ModRelativeKey(file), relative, StringComparison.OrdinalIgnoreCase));
            try
            {
                WriteBytesAtomic(modRoot, relative, bytes, overwrite: unused);
                files[gamePath] = relative;
                TouchV4ModMetadata(meta);
                WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
            }
            catch
            {
                if (!existed)
                    DeleteCreated(modRoot, target);
                throw;
            }
        }
    }

    private static void DeleteTextureStaging(string path, string expected)
    {
        if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid temporary folder path.");
        TextureFiles.EnsureLocalPath(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories)) TextureFiles.EnsureLocalPath(entry);
        Directory.Delete(path, true);
    }

    async Task<TextureVariantCommit> ITextureEditBackend.CommitVariantAsync(TextureEditSession session, TextureVariant variant,
        byte[] tex, Func<bool> stillCurrent, CancellationToken token)
    {
        TextureFiles.ValidateCommit(tex, session);
        if (session.NeedsMod) throw new IOException("The texture mod has not been created yet.");
        if (session.PendingCopy is not null) throw new IOException("Save the texture once first to create its copy.");
        await _exportGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            await ValidateTextureDestinationAsync(session.ModDirectory, session.ModRoot, session.RelativePath, session.TargetFile, token).ConfigureAwait(false);
            return CommitTextureVariantFiles(session, variant, tex, _backups, stillCurrent, token);
        }
        finally { _exportGate.Release(); }
    }

    /// <summary>
    /// Writes the variant TEX, then maps it in the session's variant group. A TEX created by this
    /// call is removed again when the mapping cannot be written, so a retry does not orphan it.
    /// </summary>
    internal static TextureVariantCommit CommitTextureVariantFiles(TextureEditSession session, TextureVariant variant,
        byte[] tex, ModelBackupStore backups, Func<bool> stillCurrent, CancellationToken token)
    {
        if (!PathRules.IsSafeVariantName(variant.Name))
            throw new IOException($"\"{variant.Name}\" can't be a Penumbra option name.");
        if (string.Equals(variant.Name, OriginalTextureOptionName, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"\"{OriginalTextureOptionName}\" is reserved for the edited texture. Save the variant under another name.");
        EnsureTextureMapping(session);

        var owned = variant.LastCommittedHash.Length > 0 && variant.RelativePath.Length > 0;
        var relative = owned ? variant.RelativePath : ChooseTextureVariantPath(session, variant.Name);
        var target = Path.Combine(session.ModRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        TextureFiles.EnsureLocalPath(target);
        var backup = "";
        var created = false;
        token.ThrowIfCancellationRequested();
        if (owned && File.Exists(target))
            backup = TextureFiles.Replace(target, session.ModRoot, relative, session.ModDirectory, tex,
                variant.LastCommittedHash, backups, stillCurrent, token);
        else
        {
            if (!stillCurrent()) throw new OperationCanceledException("A newer save is pending.");
            WriteBytesAtomic(session.ModRoot, relative, tex);
            created = true;
        }

        try
        {
            // meta.json is read, changed and written under the gate every writer of it takes, so a Studio save isn't lost.
            (Guid groupId, Guid originalId, Guid optionId) ids;
            lock (Studio.Services.Project.ModFiles.Gate)
                ids = WriteTextureVariantGroup(session, variant, relative);
            var (groupId, originalId, optionId) = ids;
            return new TextureVariantCommit(TextureFiles.Hash(tex), backup, relative, groupId, originalId, optionId,
                TextureMappingFingerprint(session.ModRoot, session.RelativePath));
        }
        catch
        {
            if (created) DeleteCreated(session.ModRoot, target);
            throw;
        }
    }

    /// <summary>
    /// A path beside the session's TEX: <c>&lt;texture&gt;_&lt;variant&gt;.tex</c>, numbered when that file
    /// already exists, since it then belongs to the mod rather than to this variant.
    /// </summary>
    private static string ChooseTextureVariantPath(TextureEditSession session, string name)
    {
        var separator = session.RelativePath.LastIndexOf('/');
        var folder = separator < 0 ? "" : session.RelativePath[..(separator + 1)];
        var stem = Path.GetFileNameWithoutExtension(session.RelativePath);
        var taken = session.Variants.Select(v => v.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var attempt = 1; attempt < 1000; attempt++)
        {
            var candidate = attempt == 1 ? $"{folder}{stem}_{name}.tex" : $"{folder}{stem}_{name} ({attempt}).tex";
            if (!IsSafeGameResourcePath(candidate, ".tex"))
                throw new IOException($"\"{name}\" can't be used as a texture file name.");
            if (!taken.Contains(candidate) &&
                !File.Exists(Path.Combine(session.ModRoot, candidate.Replace('/', Path.DirectorySeparatorChar))))
                return candidate;
        }
        throw new IOException($"No free file name is left for the variant \"{name}\".");
    }

    /// <summary>
    /// Maps the session's game path to <paramref name="relative"/> in the variant's option,
    /// creating the group, its Original option and the variant option as needed. The group and
    /// options are found by identity first, so renaming them in Penumbra keeps them in use. A texture
    /// that already has an option of its own gets its variants in that option's group instead, each mapping
    /// every game path that option maps.
    /// </summary>
    private static (Guid GroupId, Guid OriginalId, Guid OptionId) WriteTextureVariantGroup(
        TextureEditSession session, TextureVariant variant, string relative)
    {
        var meta = LoadV4ModMetadata(session.ModRoot);
        if (meta["Groups"] is not JsonArray groups)
            meta["Groups"] = groups = new JsonArray();

        var group = groups.OfType<JsonObject>().FirstOrDefault(candidate =>
            session.VariantGroupId is { } id && ReadGuid(candidate["Id"]) == id &&
            string.Equals(JsonString(candidate["Type"]), "Single", StringComparison.OrdinalIgnoreCase));
        JsonObject? own = null;
        if (group is null && FindTextureOwnOption(groups, session) is { } found)
            (group, own) = found;
        if (group is null)
        {
            var highest = groups.OfType<JsonObject>().Select(candidate => JsonInt(candidate["Priority"])).DefaultIfEmpty(0).Max();
            if (highest == int.MaxValue) throw new IOException("penumbra_group_priority_exhausted");
            var name = UniqueGroupName(groups, Path.GetFileNameWithoutExtension(session.GamePath) + " variants");
            group = new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = Guid.NewGuid().ToString("D"),
                ["Name"] = name,
                ["Description"] = VariantGroupDescriptionPrefix + name + " -> " + session.GamePath,
                ["Priority"] = highest + 1,
                // Other collections keep showing the edited texture until a variant is chosen.
                ["DefaultSettings"] = 0,
                ["Options"] = new JsonArray { new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = OriginalTextureOptionName } },
            };
            groups.Add(group);
        }
        if (group["Options"] is not JsonArray options)
            group["Options"] = options = new JsonArray();

        var original = own
                       ?? options.OfType<JsonObject>().FirstOrDefault(option =>
                           session.OriginalOptionId is { } id && ReadGuid(option["Id"]) == id)
                       ?? options.OfType<JsonObject>().FirstOrDefault(option => !MapsGamePath(option, session.GamePath));
        if (original is null)
        {
            // Appended, not inserted: Single-group settings are option indices.
            original = new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = OriginalTextureOptionName };
            options.Add(original);
        }

        // A same-named option, the mod's own included, takes the variant: its texture is mapped to the variant's file.
        var target = options.OfType<JsonObject>().FirstOrDefault(option =>
                         variant.OptionId is { } id && ReadGuid(option["Id"]) == id && option != original)
                     ?? options.OfType<JsonObject>().FirstOrDefault(option => option != original &&
                         string.Equals(JsonString(option["Name"]), variant.Name, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            target = new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = variant.Name };
            options.Add(target);
        }
        // The texture's own option may map its file at several game paths; the variant takes all of them, so picking it shows the variant wherever the texture showed.
        var gamePaths = TextureOwnGamePaths(original, session) ?? [session.GamePath];
        if (target["Files"] is not JsonObject files)
            target["Files"] = files = new JsonObject();
        foreach (var key in files.Select(pair => pair.Key).Where(key => gamePaths.Any(path => SameGamePath(key, path))).ToArray())
            files.Remove(key);
        foreach (var path in gamePaths)
            files[path] = relative;

        TouchV4ModMetadata(meta);
        WriteJsonAtomic(Path.Combine(session.ModRoot, "meta.json"), meta);
        return (ReadGuid(group["Id"])!.Value, EnsureOptionId(original), EnsureOptionId(target));

        static Guid EnsureOptionId(JsonObject option)
            => ReadGuid(option["Id"]) ?? throw new InvalidDataException("A Penumbra option has no ID.");
    }

    /// <summary>
    /// The mod's own Single group with an option that holds nothing but the session's texture, so its
    /// variants join that group beside it. Null when no option, or more than one, does.
    /// </summary>
    private static (JsonObject Group, JsonObject Option)? FindTextureOwnOption(JsonArray groups, TextureEditSession session)
    {
        var found = groups.OfType<JsonObject>()
            .Where(group => ReadGuid(group["Id"]) is not null &&
                            string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase))
            .SelectMany(group => (group["Options"] as JsonArray ?? []).OfType<JsonObject>().Select(option => (group, option)))
            .Where(pair => ReadGuid(pair.option["Id"]) is not null && TextureOwnGamePaths(pair.option, session) is not null)
            .Take(2).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>
    /// The game paths of an option that holds nothing but the session's texture: every file it maps is the session's file,
    /// at any number of game paths, the session's among them, and it has no file swaps or manipulations. Null for any other option.
    /// </summary>
    private static List<string>? TextureOwnGamePaths(JsonObject option, TextureEditSession session)
    {
        var file = ModRelativeKey(session.RelativePath);
        if (option["Files"] is not JsonObject { Count: > 0 } files ||
            (option["FileSwaps"] as JsonObject)?.Count is not (null or 0) ||
            (option["Manipulations"] as JsonArray)?.Count is not (null or 0))
            return null;
        if (!files.All(pair => JsonString(pair.Value) is { } path && string.Equals(ModRelativeKey(path), file, StringComparison.OrdinalIgnoreCase)) ||
            !files.Any(pair => SameGamePath(pair.Key, session.GamePath)))
            return null;
        return files.Select(pair => pair.Key).ToList();
    }

    private static bool MapsGamePath(JsonObject option, string gamePath)
        => option["Files"] is JsonObject files && files.Any(pair => SameGamePath(pair.Key, gamePath));

    private static string UniqueGroupName(JsonArray groups, string name)
    {
        var used = groups.OfType<JsonObject>().Select(group => JsonString(group["Name"]) ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var number = 2; used.Contains(candidate); number++)
            candidate = $"{name} {number}";
        return candidate;
    }

    /// <summary>The current group and option names for a variant-group option, or null when either is gone.</summary>
    private static (string Group, string Option)? ReadTextureVariantSelection(string modRoot, Guid groupId, Guid optionId)
    {
        try
        {
            var meta = LoadV4ModMetadata(modRoot);
            var group = (meta["Groups"] as JsonArray ?? []).OfType<JsonObject>()
                .FirstOrDefault(candidate => ReadGuid(candidate["Id"]) == groupId);
            var option = (group?["Options"] as JsonArray ?? []).OfType<JsonObject>()
                .FirstOrDefault(candidate => ReadGuid(candidate["Id"]) == optionId);
            var groupName = JsonString(group?["Name"]);
            var optionName = JsonString(option?["Name"]);
            return groupName is null || optionName is null ? null : (groupName, optionName);
        }
        catch
        {
            return null;
        }
    }
}
