using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Skeletons;
using Lumina.Data;

namespace InstantEdit.Ui.Main;

/// <summary> What sending one model to Blender produced. </summary>
/// <param name="Status">The status line a send of this model alone reports.</param>
/// <param name="Imported">The line once Blender has imported it.</param>
/// <param name="Notes">Its warnings, each on its own, for the summary of a send of several models.</param>
internal sealed record ModelSendResult(string FileName, string Status, string Imported, bool HasWarning, IReadOnlyList<string> Notes, bool Scaled);

/// <summary>
/// A model of a whole-character send: its entry, the character's skeleton for body models
/// (a weapon's own is looked up), what the send resolved once for all of its models, and the
/// model file the send already read.
/// </summary>
internal sealed record CharacterModelSend(
    CharacterImportEntry Entry,
    ModelSkeletonPayload? Skeleton,
    RacialScalingSource? Scaling,
    string? ScalingProblem,
    IReadOnlyCollection<MaterialResourceCandidate> PreviewResources,
    PenumbraCollectionTarget? Collection,
    byte[]? Bytes = null);

/// <summary>
/// Sends models to Blender as imports with their own context: the pen of a model row, and each
/// model of a whole-character send. One send runs at a time (<see cref="Busy"/>).
/// </summary>
internal sealed class ModelSender
{
    private readonly Configuration _config;
    private readonly PenumbraIpc _penumbra;
    private readonly SourceMods _sourceMods;
    private readonly BlenderClient _blender;
    private readonly BlenderConnection _blenderConnection;
    private readonly IDataManager _data;
    private readonly IChatGui _chat;
    private readonly IPluginLog _log;
    private readonly MaterialPreviewBundleBuilder _materialPreviews;
    private readonly ResourceSourceAttributor _resourceSources;
    private readonly StatusFeed _feed;
    private readonly CancellationToken _lifetime;

    public ModelSender(Configuration config, PenumbraIpc penumbra, SourceMods sourceMods, BlenderClient blender, BlenderConnection blenderConnection,
        IDataManager data, IChatGui chat, IPluginLog log, ResourceSourceAttributor resourceSources, StatusFeed feed, CancellationToken lifetime)
    {
        _config = config;
        _penumbra = penumbra;
        _sourceMods = sourceMods;
        _blender = blender;
        _blenderConnection = blenderConnection;
        _data = data;
        _chat = chat;
        _log = log;
        _resourceSources = resourceSources;
        _materialPreviews = new MaterialPreviewBundleBuilder(data, log, resourceSources);
        _feed = feed;
        StatusLine = new SendStatusLine(feed);
        _lifetime = lifetime;
    }

    /// <summary> The latest send's status line, which follows what Blender reports of it. </summary>
    public SendStatusLine StatusLine { get; }

    /// <summary> Set while a model, or a whole character, is being sent. </summary>
    public BusyFlag Busy { get; } = new();

    /// <summary>
    /// A model row's send ended: whether it reached Blender, the model's game path and whether it came from game data. Raised on
    /// the worker that sent it; the tours post it to the framework thread.
    /// </summary>
    public event Action<bool, string, bool>? Sent;

    /// <summary> The game skeleton reader, once the plugin has started it. </summary>
    public ModelSkeletonResolver? Skeletons { get; set; }

    /// <summary>
    /// The model's game skeleton for Blender's generated armature, and a warning for the status
    /// line. Nothing for an existing armature, or when the add-on can't take a skeleton; Blender
    /// then gives the model's bones no rest pose, as before. A racially scaled model gets the
    /// skeleton of the race it was scaled for.
    /// </summary>
    private async Task<(ModelSkeletonPayload? Skeleton, string? Warning)> ResolveSkeletonAsync(
        ActorView actor, MdlFile model, int blenderPort, BlenderImportOptions importOptions,
        RacialScaling? scaling, CancellationToken cancellationToken)
    {
        var resolver = Skeletons;
        var modelPath = scaling is null ? model.GamePath : ModelSkeletonPaths.WithRace(model.GamePath, scaling.CharacterRace);
        if (resolver is null || importOptions.ArmatureMode == BlenderImportOptions.ExistingMode ||
            ModelSkeletonPaths.Parse(modelPath) is null ||
            !await _blender.SupportsImportSkeletonAsync(blenderPort, cancellationToken).ConfigureAwait(false))
            return (null, null);
        try
        {
            // An on-screen character lends its live skeleton; a browsed mod uses the files.
            var result = actor.Entity is { } entity
                ? await resolver.ResolveAsync(modelPath, entity.ObjectIndex, entity.Address, cancellationToken).ConfigureAwait(false)
                : await resolver.ResolveAsync(modelPath, actor.ImportObjectIndex, 0, cancellationToken).ConfigureAwait(false);
            return (result.Skeleton?.ToPayload(), result.Problem ?? result.Skeleton?.Warnings.FirstOrDefault());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not resolve the model's game skeleton.");
            return (null, "the game skeleton could not be read, so its bones have no rest pose.");
        }
    }

    /// <summary>
    /// With racial scaling on, how a model of another race is reshaped for the character it is sent
    /// for: the on-screen actor, or for browsed mods and game files the character they import for.
    /// Null for models of the character's own race, and with a note when it can't be scaled.
    /// </summary>
    private async Task<(RacialScaling? Scaling, string? Warning)> ResolveRacialScalingAsync(
        ActorView actor, string modelPath, CancellationToken cancellationToken)
    {
        if (!_config.ApplyRacialScaling || Skeletons is not { } resolver || ModelSkeletonPaths.Parse(modelPath) is not { Human: true })
            return (null, null);
        var (source, problem) = actor.Entity is { } entity
            ? await resolver.RacialScalingAsync(entity.ObjectIndex, entity.Address, cancellationToken).ConfigureAwait(false)
            : await resolver.RacialScalingAsync(actor.ImportObjectIndex, 0, cancellationToken).ConfigureAwait(false);
        return RacialScalingFor(source, problem, modelPath);
    }

    /// <summary>
    /// How a model is reshaped by a character's racial scaling <paramref name="source"/>, or
    /// <paramref name="problem"/> when the character has none. The caller decides whether to scale:
    /// single sends follow the import option, a character send always scales.
    /// </summary>
    private static (RacialScaling? Scaling, string? Warning) RacialScalingFor(RacialScalingSource? source, string? problem, string modelPath)
    {
        if (ModelSkeletonPaths.Parse(modelPath) is not { Human: true })
            return (null, null);
        if (source is null)
            return (null, problem);
        try
        {
            return (source.For(modelPath), null);
        }
        catch (InvalidDataException e)
        {
            return (null, e.Message);
        }
    }

    public void TryEditNode(ResourceView node, ActorView actor)
    {
        if (!node.IsModel || !ResourceViews.IsSafeModel(node))
        {
            _feed.SetStatus("Only safe .mdl resources can be imported.", FeedbackSeverity.Warning);
            return;
        }

        var model = new MdlFile { GamePath = node.GamePath, LocalPath = node.ActualPath };
        EditModel(actor, model, node);
    }

    private void EditModel(ActorView actor, MdlFile model, ResourceView source)
    {
        if (!Busy.TryEnter())
        {
            _feed.SetStatus("Another model is already being sent.", FeedbackSeverity.Warning);
            return;
        }

        var importOptions = CurrentImportOptions();
        var cancellationToken = _lifetime;
        _ = Task.Run(() => EditModelAsync(
            actor,
            model,
            source,
            _config.BlenderPort,
            _config.ListenPort,
            importOptions,
            cancellationToken));
    }

    /// <summary> The model files on disk Blender's Simple Import takes. </summary>
    public static bool IsImportableFile(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".mdl" or ".fbx" or ".gltf" or ".glb" or ".dae";

    /// <summary> Why <paramref name="files"/> can't go to Blender now, or null when they can. </summary>
    public string? FilesBlock(IReadOnlyList<string> files)
    {
        _blenderConnection.StartCheckIfNeeded();
        if (files.Count == 0)
            return "Click a model, or Ctrl or Shift + click several, to send them.";
        if (!files.Any(IsImportableFile))
            return "Blender imports .mdl, .fbx, .gltf, .glb and .dae files.";
        if (_blenderConnection.State == BlenderConnectionState.Offline)
            return "Blender is offline. Start Blender and enable the XIV Instant Edit add-on.";
        if (_blenderConnection.State == BlenderConnectionState.VersionMismatch)
            return BlenderClient.VersionMismatchMessage(_blenderConnection.AddonVersion, ComponentVersions.BlenderAddonMinimum);
        return Busy.IsBusy ? "Another model is being sent." : null;
    }

    /// <summary>
    /// Has Blender import model files from disk, as its Simple Import does: files whose armatures
    /// match share one. Files Blender can't import are left out. <paramref name="stashFolders"/>
    /// names each file's stash folder, where Blender's Save to Stash saves it back.
    /// </summary>
    public void SendFiles(IReadOnlyList<string> files, IReadOnlyDictionary<string, string> stashFolders)
    {
        var importable = files.Where(IsImportableFile).ToList();
        if (importable.Count == 0)
            return;
        if (importable.Count > BlenderClient.MaxImportFiles)
        {
            // Blender refuses a longer list outright ("files must list 1 to 64 paths"), and splitting it would
            // stop models with a matching armature from sharing one.
            _feed.SetStatus($"Blender takes up to {BlenderClient.MaxImportFiles} models at a time, and {importable.Count} are marked. Unmark some and send again.",
                FeedbackSeverity.Warning);
            return;
        }
        if (!Busy.TryEnter())
            return;
        var port = _config.BlenderPort;
        var cancellationToken = _lifetime;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await _blender.SupportsImportFilesAsync(port, cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("The XIV Instant Edit add-on is too old to import files. Update the add-on and restart Blender.");
                var names = importable.Count == 1 ? Path.GetFileName(importable[0]) : $"{importable.Count} models";
                _feed.SetStatus($"Sending {names} to Blender.", FeedbackSeverity.Info);
                var result = await _blender.SendImportFilesAsync(port, importable, stashFolders, cancellationToken).ConfigureAwait(false);
                if (!result.Imported)
                    _feed.SetStatus($"Blender is busy; it will import {names} when it is free.", FeedbackSeverity.Info);
                else
                    _feed.SetStatus(result.Message.Length > 0 ? result.Message : $"Imported {names}.",
                        result.Warning ? FeedbackSeverity.Warning : FeedbackSeverity.Success);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                _log.Error(e, "Failed to send model files to Blender.");
                var message = e is BlenderBridgeException bridge ? bridge.Failure.UserMessage : e.Message;
                _feed.SetStatus($"Failed: {message}", FeedbackSeverity.Error);
            }
            finally
            {
                Busy.Exit();
            }
        });
    }

    public void ReportImportFailure(BridgeFailure failure)
    {
        var message = failure.UserMessage;
        _feed.SetStatus($"Failed: {message}", FeedbackSeverity.Error);
        _chat.PrintError($"XIV Instant Edit: {message}");
    }

    private BlenderImportOptions CurrentImportOptions()
        => _config.UseExistingSkeleton
            ? BlenderImportOptions.Existing(
                _config.SkeletonObjectName,
                _config.ApplyTexturesAndMaterials,
                _config.ExcludeBodyAndGeneralMaterials)
            : BlenderImportOptions.GeneratedWithPreview(
                _config.ApplyTexturesAndMaterials,
                _config.ExcludeBodyAndGeneralMaterials);

    private async Task EditModelAsync(
        ActorView actor,
        MdlFile model,
        ResourceView source,
        int blenderPort,
        int listenPort,
        BlenderImportOptions importOptions,
        CancellationToken cancellationToken)
    {
        var gameData = source.SourceState == ResourceSourceState.GameData;
        try
        {
            await _blenderConnection.EnsureReadyForImportAsync(
                blenderPort, importOptions, gameData, cancellationToken).ConfigureAwait(false);
            var send = StatusLine.Begin();
            var sent = await SendModelToBlenderAsync(
                actor, model, source, blenderPort, listenPort, importOptions, null, send, cancellationToken).ConfigureAwait(false);
            send.Show(sent.Status, sent.Imported, sent.HasWarning);
            _chat.Print($"XIV Instant Edit: {model.FileName} sent to Blender.");
            RaiseSent(true, model.GamePath, gameData);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Plugin/window shutdown cancels outstanding handoffs without touching UI services.
        }
        catch (Exception e)
        {
            _log.Error(e, "Failed to send model to Blender.");
            _feed.SetStatus($"Failed: {e.Message}", FeedbackSeverity.Error);
            _chat.PrintError($"XIV Instant Edit: could not send model to Blender: {e.Message}");
            RaiseSent(false, model.GamePath, gameData);
        }
        finally
        {
            Busy.Exit();
        }
    }

    /// <summary> Tells <see cref="Sent"/>'s listeners; one that throws never fails the send. </summary>
    private void RaiseSent(bool success, string gamePath, bool gameData)
    {
        try { Sent?.Invoke(success, gamePath, gameData); }
        catch (Exception e) { _log.Warning(e, "A listener of a model send failed."); }
    }

    /// <summary>
    /// Sends one model to Blender as an import with its own context. Throws with a user-facing
    /// message when it can't be sent. Blender's readiness is checked by the caller.
    /// </summary>
    public async Task<ModelSendResult> SendModelToBlenderAsync(
        ActorView actor,
        MdlFile model,
        ResourceView source,
        int blenderPort,
        int listenPort,
        BlenderImportOptions importOptions,
        CharacterModelSend? character,
        SendStatusLine.Send send,
        CancellationToken cancellationToken)
    {
        string? importId = null;
        void Created(string id)
        {
            importId = id;
            send.Expect(id, model.FileName);
        }

        string? handoffDirectory = null;
        var handoffCached = false;
        try
        {
            var bytes = character?.Bytes ?? await ReadModelBytesAsync(model, cancellationToken).ConfigureAwait(false);
            // Blender gets the model as the character wears it: the import context records the
            // scaling, and the plugin exports it only as the character's race's model. A character send
            // resolved the scaling once for all its models.
            var (scaling, scalingWarning) = character is null
                ? await ResolveRacialScalingAsync(actor, model.GamePath, cancellationToken).ConfigureAwait(false)
                : RacialScalingFor(character.Scaling, character.ScalingProblem, model.GamePath);
            if (scaling is not null)
            {
                try
                {
                    bytes = RacialScalingModel.Apply(bytes, scaling.Deformer);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    scalingWarning = e.Message;
                    scaling = null;
                }
            }
            CleanupStaleHandoffs();
            var handoffRoot = Path.Combine(Path.GetTempPath(), "InstantEdit", "handoff");
            Directory.CreateDirectory(handoffRoot);
            var dir = Path.Combine(handoffRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            handoffDirectory = dir;
            var file = Path.Combine(dir, model.FileName);
            await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false);
            var resources = source.SourceState == ResourceSourceState.GameData
                ? Array.Empty<MaterialResourceCandidate>()
                : character?.PreviewResources ?? await ResolvePreviewResourcesAsync(actor).ConfigureAwait(false);
            var previewModelPath = source.SourceState == ResourceSourceState.GameData
                ? model.LocalPath
                : model.GamePath;
            var materialBundle = await _materialPreviews.BuildImportBundleAsync(
                bytes,
                previewModelPath,
                resources,
                Path.Combine(dir, "preview"),
                importOptions.ApplyTexturesAndMaterials,
                importOptions.ExcludeBodyAndGeneralMaterials,
                cancellationToken,
                actor.Entity is null ? source.OptionMemberships : null,
                // A character's vanilla models show the skin, pube and piercing materials and
                // textures the character wears, which mods often replace.
                source.SourceState == ResourceSourceState.GameData ? character?.PreviewResources : null).ConfigureAwait(false);
            var preview = materialBundle.Preview;
            var resourceManifest = materialBundle.ResourceManifest;
            var dependencyWarnings = materialBundle.DependencyWarnings.ToList();
            var collection = character is not null
                ? character.Collection
                : await _penumbra.GetCollectionTargetAsync(actor.ImportObjectIndex).ConfigureAwait(false);
            if (source.SourceState != ResourceSourceState.GameData && resourceManifest is not null)
            {
                var manipulations = collection is not null &&
                                    !string.IsNullOrWhiteSpace(source.SourceModRootPath)
                    ? await _sourceMods.CaptureEffectiveManipulationsAsync(
                        collection.Id,
                        source.SourceModDirectory,
                        source.SourceModRootPath,
                        model.GamePath).ConfigureAwait(false)
                    : null;
                if (manipulations is null)
                {
                    dependencyWarnings.Add(
                        "Could not read the source mod's meta manipulations");
                    resourceManifest = null;
                }
                else
                {
                    resourceManifest = resourceManifest with
                    {
                        Manipulations = manipulations,
                    };
                }
            }
            // A character's body models share the armature built from the character's whole skeleton.
            var (skeleton, skeletonWarning) = character is { Entry.Role: CharacterImportEntry.BodyRole }
                ? (character.Skeleton, null)
                : await ResolveSkeletonAsync(
                    actor, model, blenderPort, importOptions, scaling, cancellationToken).ConfigureAwait(false);
            if (source.SourceState == ResourceSourceState.GameData)
            {
                handoffCached = await _blender.SendGameImportAsync(
                    blenderPort,
                    file,
                    model.GamePath,
                    model.LocalPath,
                    actor.ImportObjectIndex,
                    model.FileName,
                    listenPort,
                    collection?.Id,
                    collection?.Name,
                    importOptions: importOptions,
                    previewManifestPath: preview?.ManifestPath,
                    resourceManifest: resourceManifest,
                    skeleton: skeleton,
                    racialScaling: scaling?.ToRecord(),
                    character: character?.Entry,
                    importCreated: Created,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var sourceOption = await _sourceMods.CaptureSourceOptionAsync(
                    source.SourceModDirectory,
                    source.ActualPath,
                    source.SourceModRootPath,
                    source.SourceRelativePath,
                    model.GamePath,
                    source.OptionMemberships,
                    collection?.Id,
                    source.SourceModStableId).ConfigureAwait(false);
                if (sourceOption.Warning is not null)
                    dependencyWarnings.Add($"Source option: {sourceOption.Warning}");
                handoffCached = await _blender.SendSourceImportAsync(
                    blenderPort,
                    file,
                    model.GamePath,
                    actor.ImportObjectIndex,
                    model.FileName,
                    listenPort,
                    source.ActualPath,
                    source.SourceModDirectory,
                    source.SourceModName,
                    importOptions: importOptions,
                    previewManifestPath: preview?.ManifestPath,
                    sourceModRootPath: source.SourceModRootPath,
                    targetRelativePath: source.SourceRelativePath,
                    resourceManifest: resourceManifest,
                    targetCollectionId: collection?.Id,
                    targetCollectionName: collection?.Name,
                    sourceOption: sourceOption.Locator,
                    sourceOptionStatus: sourceOption.Status,
                    sourceModStableId: source.SourceModStableId,
                    skeleton: skeleton,
                    racialScaling: scaling?.ToRecord(),
                    character: character?.Entry,
                    importCreated: Created,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            var notes = new List<string>();
            if (preview is { Warnings.Count: > 0 })
                notes.Add($"Preview warning: {preview.WarningSummary}");
            if (resourceManifest is null)
                notes.Add($"Mashup warning: {(dependencyWarnings.Count > 0
                    ? string.Join("; ", dependencyWarnings.Take(3))
                    : "material and texture sources could not be read; re-import once the missing files are available.")}");
            if (skeletonWarning is not null)
                notes.Add($"Skeleton: {skeletonWarning}");
            if (scalingWarning is not null)
                notes.Add($"Not racially scaled: {scalingWarning.TrimEnd('.')}.");
            var scaled = scaling is null ? string.Empty : $", scaled from {scaling.Description} (export it with Save as c{scaling.CharacterRace:D4} Model)";
            var rest = $"{scaled}.{string.Concat(notes.Select(note => " " + note))}";
            return new ModelSendResult(model.FileName, $"Sent {model.FileName} to Blender{rest}", $"Imported {model.FileName} into Blender{rest}",
                notes.Count > 0, notes, scaling is not null);
        }
        finally
        {
            if (!handoffCached && importId is not null)
                send.Forget(importId);
            if (handoffCached && handoffDirectory is not null)
                TryDeleteOwnedHandoff(handoffDirectory);
        }
    }

    /// <summary> The model's file: a mod file from disk, or a game file from the game's data. </summary>
    public async Task<byte[]> ReadModelBytesAsync(MdlFile model, CancellationToken cancellationToken)
        => model.IsFilePath
            ? await File.ReadAllBytesAsync(model.LocalPath, cancellationToken).ConfigureAwait(false)
            : (await _data.GetFileAsync<FileResource>(model.LocalPath, cancellationToken).ConfigureAwait(false))?.Data
                ?? throw new InvalidOperationException($"Game file not found: {model.LocalPath}");

    private static void CleanupStaleHandoffs()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "InstantEdit", "handoff"));
        if (!Directory.Exists(root))
            return;
        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(24);
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (name.Length != 32 || !Guid.TryParseExact(name, "N", out _))
                continue;
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                    TryDeleteOwnedHandoff(directory);
            }
            catch
            {
                // A locked or concurrently consumed handoff is retried later.
            }
        }
    }

    private static void TryDeleteOwnedHandoff(string directory)
    {
        try
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "InstantEdit", "handoff"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(directory);
            var name = Path.GetFileName(full);
            if (name.Length != 32 || !Guid.TryParseExact(name, "N", out _) ||
                !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return;
            Directory.Delete(full, true);
        }
        catch
        {
            // Cleanup is best-effort and never changes the import result.
        }
    }

    public async Task<IReadOnlyCollection<MaterialResourceCandidate>> ResolvePreviewResourcesAsync(ActorView actor)
    {
        if (actor.Entity is not null && actor.ImportObjectIndex is >= 0 and <= ushort.MaxValue)
        {
            var resolved = await _penumbra.GetResourcePathsAsync((ushort)actor.ImportObjectIndex).ConfigureAwait(false);
            if (resolved is not null)
            {
                return resolved.SelectMany(pair =>
                {
                    var attribution = _resourceSources.AttributionFor(pair.Key);
                    return pair.Value
                        .Where(gamePath => gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ||
                                           gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                        .Select(gamePath => new MaterialResourceCandidate(
                            gamePath,
                            pair.Key,
                            attribution.State == ResourceSourceState.LoadedMod ? attribution.ModDirectory : null,
                            attribution.State == ResourceSourceState.LoadedMod ? attribution.ModRootPath : null,
                            attribution.State == ResourceSourceState.LoadedMod ? attribution.RelativePath : null,
                            SourceModStableId: attribution.State == ResourceSourceState.LoadedMod ? attribution.ModStableId : null));
                }).ToArray();
            }
        }

        return actor.Roots
            .SelectMany(ResourceViews.Flatten)
            .Where(resource => resource.GamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ||
                               resource.GamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
            .Select(resource => new MaterialResourceCandidate(
                resource.GamePath,
                resource.ActualPath,
                resource.SourceModDirectory,
                resource.SourceModRootPath,
                resource.SourceRelativePath,
                resource.OptionMemberships,
                resource.OptionMapping,
                resource.SourceModStableId))
            .ToArray();
    }
}
