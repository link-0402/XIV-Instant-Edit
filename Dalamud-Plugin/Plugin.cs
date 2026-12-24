using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.DragDrop;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using InstantEdit.Services;
using InstantEdit.Services.Actors;
using InstantEdit.Services.Animations;
using InstantEdit.Services.GameFiles;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;
using InstantEdit.Ui;

namespace InstantEdit;

public sealed class Plugin : IDalamudPlugin
{
    private readonly object                    _configLock = new();
    private readonly IDalamudPluginInterface _pi;
    private readonly ICommandManager         _commands;
    private readonly IChatGui                _chat;
    private readonly IPluginLog              _log;
    private readonly Configuration           _config;
    private readonly ExportContextSessionStore? _contextStore;
    private readonly ModelBackupStore          _backups;
    private readonly Services.History.HistoryLog _history;
    /// <summary>
    /// The save history's undo, each source through its feature's own restore. Callers start <see cref="Services.History.HistoryUndo.RunAsync"/>
    /// off the framework thread: it plans again, hashes and keeps copies of changed files before its first await.
    /// </summary>
    private readonly Services.History.HistoryUndo _historyUndo;
    /// <summary>The one plan, ask, run flow behind every undo button; its run ends on a pool thread. Not wired to any window yet.</summary>
    internal Services.History.HistoryUndoFlow HistoryUndoFlow { get; }
    // Stops the one-time history import once the plugin unloads, so it can't write over the next instance's history.
    private readonly CancellationTokenSource _importStop = new();
    private readonly PenumbraService         _penumbra;
    private readonly OnScreenService         _onScreen;
    private readonly ExportContextRegistry   _contexts;
    private readonly BlenderClient           _blender;
    private readonly TextureEditService      _textures;
    private readonly PreviewService          _previews;
    private readonly AnimationEditService?   _animations;
    private readonly AnimationRecorder       _recorder;
    private readonly ActorSpawner            _actorSpawner;
    private readonly PartnerService          _partners;
    private readonly Services.Animations.Timeline.TimelineCatalog _timelineCatalog;
    private readonly Services.Animations.Preview.AnimationPreviewService _animationPreview;
    private readonly Services.Audio.GameSoundPlayer _soundPlayer;
    private readonly Services.Audio.MediaTools _soundTools;
    private readonly Services.Animations.Preview.AnimationPlayback _animationPlayback;
    private readonly Services.Animations.Preview.MotionLiveDisplay? _motionDisplay;
    private readonly Ui.Timeline.WorkspaceServiceFactory _workspaceServices;
    private readonly TimelineWindow          _timelineWindow;
    private readonly GPoseTimelineIcon       _gposeTimelineIcon;
    private readonly ExportServer            _exportServer;
    private readonly Services.Painter.PainterJobService _painterJobs;
    private readonly GameFileBrowserService  _gameFiles;
    private readonly GameFileExportService   _gameExport;
    private readonly Services.Heels.HeelsOffsetService _heels;
    private readonly Services.BodyParts.BodyPartsService _bodyParts;
    private readonly Services.FaceAsymmetry.FaceAsymmetryService _faceAsymmetry;
    private readonly Services.Physics.PhysicsBuilderService _physics;
    private readonly Services.Skeletons.HeadTrackingService _headTracking;
    private readonly PhysicsWindow           _physicsWindow;
    private readonly Ui.Material.MaterialWindows _materialWindows;
    private readonly Ui.TextureEditing.TextureEditorWindow _textureEditor;
    private readonly Ui.Timeline.ShortcutKeys _materialKeys;
    private readonly Services.Materials.MaterialHighlight _materialHighlight;
    private readonly Services.Testing.BridgeTools? _bridgeTools;
    private readonly Services.TextureCompression.TextureCompressionService _compression;
    private readonly Studio.StudioHost       _studio;
    private readonly WindowSystem            _windowSystem;
    private readonly MainWindow              _window;
    private readonly ChangelogWindow         _changelogWindow;
    private readonly FirstTimeSetupWindow   _setupWindow;
    private readonly ToolSetupViews         _toolSetup;
    private readonly SettingsWindow          _settingsWindow;
    private readonly CacheFolderWindow       _cacheFolderWindow;
    private readonly Ui.SoundLibrary.SoundLibraryWindow _soundLibrary;
    private readonly Ui.ItemEffects.ItemEffectsWindow _itemEffects;
    private readonly Ui.ModelParts.ModelPartsWindow _modelParts;
    private readonly Ui.Tours.TourRunner     _tourRunner;
    private readonly Ui.Tours.TourOverlay    _tourOverlay;
    private readonly Ui.Tours.ToursWindow    _toursWindow;
    // Posts a model sent to Blender to the tours.
    private readonly Action<bool, string, bool> _tourModelSent;
    // Posts a landed export to the tours.
    private readonly Action<bool, Models.ResultCode> _tourExportLanded;
    // Posts a finished build of the draft to the tours.
    private readonly Action<Studio.Services.BuildReport> _tourBuildFinished;
    private readonly Ui.Tours.TourWindowHints _tourHints;
    private readonly Ui.Tours.TourVanillaOffer _tourVanillaOffer;
    private readonly LinkUi.LinkUiHost       _host;

    public string Name => "XIV Instant Edit";

    /// <summary>What this start's cache move left where it was, or why it didn't run; empty when there is nothing to say.</summary>
    internal string CacheMoveReport { get; private set; } = "";

    public Plugin(
        IDalamudPluginInterface pi,
        ICommandManager commands,
        IChatGui chat,
        IClientState clientState,
        IPluginLog log,
        IDataManager data,
        ITextureProvider textureProvider,
        IObjectTable objects,
        IFramework framework,
        ISigScanner sigScanner,
        INotificationManager notifications,
        ITargetManager targets,
        ICondition condition,
        IDragDropManager dragDrop,
        IKeyState keyState,
        IGameInteropProvider interop)
    {
        _pi       = pi;
        _commands = commands;
        _chat     = chat;
        _log      = log;
        // Before any window: LinkUi windows need the host, and every draw handler runs through it.
        _host     = new LinkUi.LinkUiHost(_pi, log, new LinkUi.LinkUiOptions(
            new System.Numerics.Vector4(0xE0 / 255f, 0xA4 / 255f, 0x3A / 255f, 1f), Dalamud.Interface.FontAwesomeIcon.Bolt));

        // A failed load disposes the host, so LinkUiHost.Current is not left set.
        try
        {
            _config    = pi.GetPluginConfig() as Configuration ?? new Configuration();
            var cacheConfigurationMigrated = MigrateCacheConfiguration(_config);
            var configDirectory = pi.ConfigDirectory.FullName;
            Action<string, Exception?> logStoreWarning = (message, error) =>
            {
                if (error is null) _log.Warning(message);
                else _log.Warning(error, message);
            };
            // A cache folder chosen in the cache folder window moves now, before any store opens on either folder:
            // a backup store deletes side files it thinks are orphaned as it opens.
            var tempRoots = CacheFolderRules.TempRoots();
            var pendingMove = _config.PendingCacheDirectory.Length > 0;
            // The Mod Browser's import folders, and the files a draft takes from them, are saved by full path: those in a
            // moved cache's package-imports follow it. Nothing holds the settings yet.
            bool RebaseImportFolders(string from, string to)
            {
                if (_config.Studio.WithPathsMoved(path => CacheMove.RebasePath(path, Studio.Services.Stash.PackageImportPaths.DefaultOutput(from),
                        Studio.Services.Stash.PackageImportPaths.DefaultOutput(to))) is not { } moved)
                    return false;
                _config.Studio = moved;
                return true;
            }
            if (pendingMove)
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                var moved = 0;
                var outcome = CacheStartup.MovePending(_config.TextureCacheDirectory, _config.PendingCacheDirectory, _config.CacheFolderConfirmed,
                    _config.PreviousCacheDirectories, configDirectory, tempRoots, TextureFiles.EnsureCacheRoot, Directory.Exists, (from, to, pathFiles) =>
                    {
                        var result = CacheMove.Run(from, to, configDirectory, pathFiles);
                        moved += result.Moved;
                        RebaseImportFolders(from, to);
                        return result;
                    });
                _log.Information($"Cache move to {_config.PendingCacheDirectory}: {moved:N0} files in {started.ElapsedMilliseconds:N0} ms " +
                                 $"(framework thread: {framework.IsInFrameworkUpdateThread}).");
                if (outcome.Report.Length > 0)
                    _log.Warning(outcome.Report);
                _config.TextureCacheDirectory = outcome.CacheDirectory;
                _config.PendingCacheDirectory = outcome.Pending;
                _config.CacheFolderConfirmed = outcome.Confirmed;
                _config.PreviousCacheDirectories = [.. outcome.Previous];
                CacheMoveReport = outcome.Report;
                pi.SavePluginConfig(_config);
            }
            // Contexts are durable plugin state and live in the config folder; 1.2.x
            // kept them in the managed cache. Move them out before the ownership check,
            // since they are what keeps an unmarked cache non-empty.
            try { ExportContextSessionStore.ImportLegacy(TextureFiles.CacheRootFor(_config.TextureCacheDirectory), configDirectory, logStoreWarning); }
            catch (Exception error) { _log.Warning(error, "Could not move export contexts out of the cache."); }
            // A cache problem must not stop the plugin from loading: the fix is choosing
            // another cache directory in Settings, which needs the plugin running.
            string? cacheRoot = null;
            var cacheStartupError = "";
            try { cacheRoot = TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory); }
            catch (Exception error)
            {
                cacheStartupError = error.Message;
                _log.Error(error, "Could not open the XIV Instant Edit cache, so features that use it are off.");
            }
            // Without a move this start, a cache outside temp takes the backups and records the config folder still holds, and what an
            // earlier move left in the old cache: on every start, since a session can write some there (the one where first-time setup
            // confirmed the folder), and it costs nothing once they are gone. Still before any store opens on either folder.
            // Not into a cache inside Penumbra's mod folder: read once here (the plugin is built on the framework thread); a folder
            // that can't be read yet leaves start-up as it was.
            string? penumbraModDirectory = null;
            try { penumbraModDirectory = new Penumbra.Api.IpcSubscribers.GetModDirectory(pi).Invoke(); }
            catch (Exception error) { _log.Debug($"Penumbra's mod folder couldn't be read at start: {error.Message}"); }
            if (CacheStartup.SweepBlock(cacheRoot, penumbraModDirectory) is { } sweepBlock)
            {
                _log.Warning(sweepBlock);
                CacheMoveReport = CacheMoveReport.Length == 0 ? sweepBlock : CacheMoveReport + "\n" + sweepBlock;
            }
            if (CacheStartup.ShouldSweep(pendingMove, _config.CacheFolderConfirmed, _config.FirstTimeSetupCompleted, _config.TextureCacheDirectory, cacheRoot, tempRoots,
                    penumbraModDirectory))
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                var moved = 0;
                var importFoldersMoved = false;
                var swept = CacheStartup.Sweep(cacheRoot!, _config.CacheFolderConfirmed, _config.PreviousCacheDirectories, configDirectory, Directory.Exists,
                    (from, to, pathFiles) =>
                    {
                        var result = CacheMove.Run(from, to, configDirectory, pathFiles);
                        moved += result.Moved;
                        importFoldersMoved |= RebaseImportFolders(from, to);
                        return result;
                    });
                if (moved > 0 || swept.Report.Length > 0)
                    _log.Information($"Moved {moved:N0} backup files into the cache in {started.ElapsedMilliseconds:N0} ms " +
                                     $"(framework thread: {framework.IsInFrameworkUpdateThread}).");
                if (swept.Report.Length > 0)
                {
                    _log.Warning(swept.Report);
                    CacheMoveReport = CacheMoveReport.Length == 0 ? swept.Report : CacheMoveReport + "\n" + swept.Report;
                }
                if (importFoldersMoved || swept.Confirmed != _config.CacheFolderConfirmed || !swept.Previous.SequenceEqual(_config.PreviousCacheDirectories))
                {
                    _config.CacheFolderConfirmed = swept.Confirmed;
                    _config.PreviousCacheDirectories = [.. swept.Previous];
                    pi.SavePluginConfig(_config);
                }
            }
            // Where backups, edit records and backup lists open (CacheStartup.Roots). Until a cache folder is confirmed, where they
            // always were: backups and the texture session catalog in the cache, which Blender shares, or the config folder while it
            // doesn't open; records and lists in the config folder. Once confirmed, all in the cache, or refused while it doesn't open.
            var roots = CacheStartup.Choose(_config.CacheFolderConfirmed, cacheRoot);
            var storageRoot = cacheRoot ?? configDirectory;
            var backupRoot = CacheStartup.BackupRoot(roots, cacheRoot, configDirectory);
            var recoveryRoot = CacheStartup.RecoveryRoot(roots, cacheRoot, configDirectory);
            // The save history sits beside the edit records; without a recovery folder it keeps this session's entries in memory only.
            _history = new Services.History.HistoryLog(recoveryRoot, message => _log.Warning(message), () => _config.CacheRetention);
            var pluginInstanceId = Guid.NewGuid().ToString("N");
            IReadOnlyList<Models.PersistedExportContext> persistedContexts = _config.ExportContexts;
            try
            {
                _contextStore = new ExportContextSessionStore(configDirectory, pluginInstanceId, logStoreWarning, retention: () => _config.CacheRetention);
                var stored = _contextStore.Load();
                persistedContexts = stored
                    .Concat(_config.ExportContexts)
                    .GroupBy(item => item.ContextId, StringComparer.Ordinal)
                    .Select(group => group.Last())
                    .ToArray();
                if (_config.ExportContexts.Count > 0)
                    _contextStore.Persist(persistedContexts);
                _config.ExportContexts = [];
                _config.Version = 10;
                pi.SavePluginConfig(_config);
            }
            catch (Exception error)
            {
                _contextStore = null;
                _log.Error(error, "Could not initialize per-session context storage; retaining contexts in plugin settings.");
            }
            pi.UiBuilder.DisableUserUiHide = _config.KeepVisibleWhenUiHidden;
            // Dalamud hides plugin windows in GPose by default. The animation tools work there (the
            // timeline preview, live bone layers, recording the posed character), so the windows must
            // open and stay open in GPose; a window that isn't open shows nothing either way.
            pi.UiBuilder.DisableGposeUiHide = true;
            _backups   = backupRoot is null
                ? ModelBackupStore.Unavailable(CacheFolderRules.UnavailableMessage)
                : new ModelBackupStore(backupRoot, () => _config.CacheRetention);
            var estEntries = new EstEntryStore(configDirectory);
            var hairSkeletons = new HairSkeletonStore(configDirectory);
            _penumbra  = new PenumbraService(pi, framework, log, objects, data, _backups, estEntries, hairSkeletons,
                () => _config.Studio.ModAuthor, _history);
            _penumbra.Previews.History = _history;
            // One attributor serves the On Screen snapshot and the Edit/material-preview flows,
            // so both share its mod index and cached stable identifiers.
            var resourceSources = new ResourceSourceAttributor(_penumbra.Ipc, log);
            // A new, deleted or renamed mod must show up in the next attribution, not up to 5 s later.
            _penumbra.Ipc.ModsChanged += resourceSources.Invalidate;
            _onScreen  = new OnScreenService(objects, clientState, framework, _penumbra.Ipc, resourceSources, log);
            _contexts  = new ExportContextRegistry(
                pluginInstanceId,
                persistedContexts,
                contexts =>
                {
                    if (_contextStore is not null)
                    {
                        // A failed write must not fail the request that caused it (an export may already be
                        // applied). The store keeps the pending change, and the next save writes it again.
                        try { _contextStore.Persist(contexts); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        { _log.Warning(error, "Could not save export contexts; the next change retries."); }
                        return;
                    }
                    lock (_configLock)
                    {
                        _config.ExportContexts = contexts.ToList();
                        try { _pi.SavePluginConfig(_config); }
                        catch (Exception error) { _log.Warning(error, "Could not save export contexts; the next change retries."); }
                    }
                },
                _backups,
                () => _config.CacheRetention);
            _blender   = new BlenderClient(log, _contexts);
            _textures = new TextureEditService(_penumbra.Textures, _config, storageRoot, _backups,
                (error, message) => log.Warning(error, message), history: _history);
            string? animationError = null;
            try { _animations = new AnimationEditService(pi, framework, objects, clientState, targets, data, sigScanner, _penumbra.Ipc, _penumbra.Animations, _backups, _config, log, recoveryRoot, _history); }
            catch (Exception error)
            {
                animationError = "Animation editing is unavailable: " + error.Message;
                log.Warning(error, "Could not initialize animation editing; other features remain available.");
            }
            // Your character's posed copy in GPose, wherever the game put it.
            var parents = new PartnerCollections(_penumbra.Ipc, () => _penumbra.Ipc.Available);
            YourCopy.Attach(new YourCopyFinder(objects, index => _partners?.PresetAt(index) != null, parents.ParentOf).Find);
            _recorder = new AnimationRecorder(framework, objects, clientState, targets, new CustomizePlusPause(pi, framework, log));
            // The timeline editor: what can be placed, the GPose preview through a temporary mod, and playback on the GPose actor.
            // Lip shape lengths come from the game's Havok, read on the framework thread like the observer's clip lengths.
            // Each workspace has its own: a catalog holds one current race and face, and a partner's often differ from yours.
            Services.Animations.Timeline.TimelineCatalog NewCatalog() => new(data, log, bytes => Services.Audio.ScdFile.TrySeconds(bytes),
                _animations == null ? null : (bytes, token) => framework.RunOnTick(
                    () => Services.Animations.AnimationRuntime.InspectPapDurations(bytes), cancellationToken: token).GetAwaiter().GetResult());
            _timelineCatalog = NewCatalog();
            _animationPreview = new Services.Animations.Preview.AnimationPreviewService(_penumbra.Ipc, _penumbra.Animations, _penumbra.Previews, framework, log, configDirectory,
                () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory), clientState);
            // Your Timeline workspace's playback: the GPose target unless it is a spawned partner, which has a workspace of its own.
            // Every body clip played is checked against the character's skeleton first: one moving bones it lacks crashes the game.
            Func<ushort, ushort, string?>? bodyCheck = _animations == null ? null : _animations.PlayProblemNow;
            _animationPlayback = new Services.Animations.Preview.AnimationPlayback(framework, data, objects, clientState, targets, log,
                Ui.Timeline.WorkspaceActors.Self(objects, clientState, targets, index => _partners?.PresetAt(index)), bodyCheck);
            // The Timeline's sound inspector plays sounds through the game, served by a temporary mod.
            _soundPlayer = new Services.Audio.GameSoundPlayer(sigScanner, framework, _penumbra.Ipc, log,
                () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory));
            // yt-dlp and ffmpeg for sounds from links and other audio or video files, downloaded on request into the config folder.
            _soundTools = new Services.Audio.MediaTools(Path.Combine(configDirectory, "tools"), log: message => log.Information("{Message}", message));
            // Bone layers shown live on the GPose actor: an edited copy of the clip swapped into its controls.
            _motionDisplay = _animations == null ? null
                : new Services.Animations.Preview.MotionLiveDisplay(framework, objects, clientState, _animations.Native, log);
            // Each Timeline workspace's services: yours are the ones above; a partner's playback, Live and preview act on its actor alone.
            var previewFiles = new Services.Animations.Preview.PreviewFiles();
            var playGroup = new Services.Animations.Preview.TimelinePlayGroup();
            _workspaceServices = new Ui.Timeline.WorkspaceServiceFactory(key =>
            {
                if (key.Preset is not { } preset)
                    return new Ui.Timeline.WorkspaceServices(_animations, _timelineCatalog, _animationPreview, _animationPlayback, _motionDisplay, _recorder,
                        data, framework, textureProvider, log, _soundPlayer, previewFiles, () => "You", playGroup, _soundTools);
                // Partner keys come only once the partner service below exists.
                var partners = _partners ?? throw new InvalidOperationException("A partner workspace needs the partner service.");
                var playback = new Services.Animations.Preview.AnimationPlayback(framework, data, objects, clientState, targets, log,
                    Ui.Timeline.WorkspaceActors.Partner(preset, partners, objects, clientState), bodyCheck);
                var display = _animations == null ? null
                    : new Services.Animations.Preview.MotionLiveDisplay(framework, objects, clientState, _animations.Native, log);
                var preview = new Services.Animations.Preview.AnimationPreviewService(_penumbra.Ipc, _penumbra.Animations, _penumbra.Previews, framework, log,
                    configDirectory, () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory), clientState,
                    Services.Animations.Preview.AnimationPreviewService.PartnerTag(preset), Services.Animations.Preview.AnimationPreviewService.PartnerRecord(preset),
                    sweepStale: false);
                return new Ui.Timeline.WorkspaceServices(_animations, NewCatalog(), preview, playback, display, _recorder, data, framework, textureProvider, log,
                    _soundPlayer, previewFiles, () => partners.Find(preset)?.Name ?? partners.Store.Presets.FirstOrDefault(p => p.Id == preset)?.Name ?? "Partner",
                    playGroup, _soundTools);
            });
            _timelineWindow = new TimelineWindow(_workspaceServices, animationError, framework, textureProvider, keyState, objects, clientState, targets, interop);
            // In GPose a small icon at the top left opens the Timeline while it is closed.
            _gposeTimelineIcon = new GPoseTimelineIcon(_config, clientState, textureProvider, _timelineWindow);
            _exportServer = new ExportServer(_config, _penumbra.ModelExports, _penumbra.RaceExports, _penumbra.SizesExports,
                _penumbra.ModelBackups, _penumbra.Mashups, _penumbra.Scanner, _contexts, log);
            var painterStore = new Services.Painter.PainterJobStore(configDirectory);
            painterStore.Load();
            if (painterStore.LoadError.Length > 0)
                log.Warning(painterStore.LoadError);
            Func<string, CancellationToken, Task<byte[]?>> readGameFile =
                async (gamePath, token) => (await data.GetFileAsync<Lumina.Data.FileResource>(gamePath, token).ConfigureAwait(false))?.Data;
            Action<Exception, string> logPainter = (error, message) => log.Warning(error, message);
            _painterJobs = new Services.Painter.PainterJobService(_config, _textures,
                new Services.Painter.PainterProjectBuilder(new MaterialPreviewBundleBuilder(data, log, resourceSources), readGameFile, logPainter),
                new Services.Painter.PainterClient(), painterStore, readGameFile, logPainter,
                new Services.Painter.PainterLiveReader(framework, objects),
                new Services.Painter.PainterSkinResolver(new Services.Painter.PainterSkinPenumbra(
                    async index => (await _penumbra.Ipc.GetCollectionTargetAsync(index).ConfigureAwait(false))?.Id,
                    _penumbra.Ipc.MetaManipulationsAsync, _penumbra.Ipc.ResolveCollectionPathsAsync), readGameFile, logPainter));
            _exportServer.AttachPainter(_painterJobs);
            _previews = new PreviewService(textureProvider, data, log, () => _config.RenderModelThumbnails);
            _textures.FileChanged += _previews.Invalidate;
            _changelogWindow = new ChangelogWindow(_config, BlenderClient.CurrentPluginVersion, SaveConfiguration);
            _window    = new MainWindow(
                _config,
                _penumbra.Ipc,
                _penumbra.Sources,
                _onScreen,
                resourceSources,
                _blender,
                data,
                chat,
                log,
                SaveConfiguration,
                () => _exportServer.Restart(),
                _pi.UiBuilder,
                textureProvider,
                _textures,
                notifications,
                _previews,
                _changelogWindow.Open,
                () => _settingsWindow!.Open());
            _window.AttachAnimations(_animations, animationError);
            _window.AttachRecorder(_recorder);
            _window.AttachTimeline(_timelineWindow.Open, _timelineWindow.Show, () => _timelineWindow.Listens);
            _timelineWindow.AttachListening(() => _window.ListensForAnimations);
            _timelineWindow.AttachRecorder(_window.DrawRecorderPanel);
            _timelineWindow.AttachBlender(_window.AnimationDelivery);
            _timelineWindow.AttachPlayingNow(_window.DrawPlayingNow, () => _window.PlayingCount, _window.DrawTimelineDialogs);
            _window.AttachPainter(_painterJobs);
            // Game skeletons for Blender's armatures: sent with imports, and asked for by the add-on.
            var skeletons = new ModelSkeletonResolver(_penumbra.Ipc, _penumbra.Animations, data, framework, objects, log, hairSkeletons);
            _window.AttachSkeletons(skeletons);
            _exportServer.Skeletons = skeletons;
            // What your character draws right now, for Send my character.
            _window.AttachCharacterDrawState(new Services.Painter.PainterLiveReader(framework, objects));
            // Vanilla models for the Game Files tab, and exports of their files to a folder.
            _gameFiles = new GameFileBrowserService(data, log);
            _gameExport = new GameFileExportService(_gameFiles, skeletons, log, BlenderClient.CurrentPluginVersion);
            _window.AttachGameFiles(_gameFiles, _gameExport);
            // All races lip sync goes only into the faces players can pick.
            if (_animations != null)
                _animations.PlayerFaceFolders = race => Services.Animations.Timeline.LipSyncRaces.PlayerFolders(_gameFiles.ReadNames().PlayerFaces(race),
                    face => _gameFiles.SkeletonFiles.FaceSkeleton(race, face));
            // Face asymmetry previews, remembered in the config folder; the skin seam check counts their mods as previews too.
            var faceAsymmetryPreviews = new Services.FaceAsymmetry.FaceAsymmetryPreviewStore(configDirectory) { Warn = message => log.Warning("{Message}", message) };
            faceAsymmetryPreviews.Load();
            if (faceAsymmetryPreviews.LoadError.Length > 0)
                log.Warning(faceAsymmetryPreviews.LoadError);
            // Skin seam checks and preview mods; open previews are remembered in the config folder.
            var neckSeam = new Services.NeckSeam.NeckSeamService(_penumbra.Previews, _penumbra.Textures, data, log, configDirectory,
                new Services.Painter.PainterLiveReader(framework, objects), [faceAsymmetryPreviews]);
            _window.AttachNeckSeam(neckSeam);
            // Make face asymmetric: the face's own texture space per side, through a preview mod; automatic for each new face when turned on.
            _faceAsymmetry = new Services.FaceAsymmetry.FaceAsymmetryService(faceAsymmetryPreviews, _penumbra.Previews, _penumbra.Textures, data, log, configDirectory, _onScreen,
                _penumbra.Ipc, _penumbra.Sources, pi, framework, objects, clientState, condition, _config, [neckSeam.Store]);
            _window.AttachFaceAsymmetry(_faceAsymmetry);
            // Automatic texture compression: the character's uncompressed mod textures, checked and backed up in the cache folder.
            _compression = new Services.TextureCompression.TextureCompressionService(_config, SaveConfiguration, _penumbra.Ipc, _penumbra.ModFiles, _penumbra.Textures,
                _onScreen, _textures,
                framework, objects, clientState, condition, data, log, pi, configDirectory, [neckSeam.Store, faceAsymmetryPreviews], recoveryRoot, _history);
            _window.AttachTextureCompression(_compression);
            // Simple Heels offsets, measured on the model your character's feet are in and written into it; preview mods' files are left alone.
            _heels = new Services.Heels.HeelsOffsetService(pi, framework, objects, clientState, condition, data, skeletons, _penumbra.Ipc, _penumbra.Previews, resourceSources,
                [neckSeam.Store, faceAsymmetryPreviews], () => _config.AutoFixHeels, _config.HeelsUndoneModels, undone =>
                {
                    _config.HeelsUndoneModels = [.. undone];
                    SaveConfiguration();
                }, log);
            _window.AttachHeelsOffset(_heels);
            // Piercings and pubes of the body mod, added to the worn top and bottom that leave them out.
            _bodyParts = new Services.BodyParts.BodyPartsService(framework, objects, data, _penumbra.Ipc, _penumbra.Activation, _penumbra.Previews, resourceSources,
                [neckSeam.Store, faceAsymmetryPreviews], log);
            _window.AttachBodyParts(_bodyParts);
            // The physics builder: body physics for your skeleton, previewed through a temporary mod and saved into a mod of its own.
            _physics = new Services.Physics.PhysicsBuilderService(pi, _penumbra.Ipc, _penumbra.Physics, _penumbra.Previews, data, framework, objects, clientState, skeletons,
                hairSkeletons, log, _config, SaveConfiguration,
                configDirectory, () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory));
            // A save into another mod, or a re-save into your own, adds a save history row, which undoes it.
            _physics.History = _history;
            // Hair skeleton exports fit chest and butt shapes to your body when the hair is for your race.
            _penumbra.HairSkeletons.PlayerRace = () => framework.RunOnFrameworkThread(
                () => (int?)Services.Physics.PhysicsLiveReader.ReadLocalPlayer(objects, clientState.IsGPosing).Character?.Race);
            _penumbra.HairSkeletons.MeasureBody = _physics.MeasureBodyAsync;
            // Head tracking: the game's skeleton parameters for your race, edited, previewed through a temporary mod and saved into a mod of its own.
            _headTracking = new Services.Skeletons.HeadTrackingService(_penumbra.Ipc, _penumbra.Physics, _penumbra.Previews, data, framework, objects, clientState, log,
                _config, SaveConfiguration, configDirectory, () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory));
            _timelineWindow.HandTips = _physics.ReadHandTipsAsync;
            // Follow-through swings leave out the bones the GPose actor's physics files move; outside GPose they are unknown.
            _timelineWindow.PhysicsBones = (actor, token) => actor is { } index
                ? Services.Physics.PhysicsDrivenBones.ReadAsync(_penumbra.Ipc, data, framework, log, index, token)
                : Task.FromResult<System.Collections.Immutable.ImmutableHashSet<string>?>(null);
            // Fix clipping layers measure your body, with its face, as the Physics window's Fit to my body does.
            _timelineWindow.MeasureClipBody = _physics.MeasureClipBodyAsync;
            _timelineWindow.MeasureClipPartner = _physics.MeasureClipPartnerAsync;
            // Penetration layers aim at the skin opening, read from each actor's drawn body with its Customize+ profile.
            _timelineWindow.ReadOpenings = _physics.Openings.ReadAsync;
            _timelineWindow.ReadImpactBody = _physics.Openings.ReadImpactAsync;
            // A redraw can load other physics files (a physics mod switched on): the Timeline reads them again.
            _penumbra.Ipc.ObjectRedrawn += _ => Ui.Timeline.TimelineSession.PhysicsMayHaveChanged();
            // A redraw can change a body without a new draw object: a penetration layer reads that actor's body again.
            _penumbra.Ipc.ObjectRedrawn += Ui.Timeline.TimelineSession.Redrawn;
            // A mod switched on or off can change the file an open clip plays, on any actor: each clip checks where its file resolves.
            _penumbra.Ipc.ObjectRedrawn += _ => Ui.Timeline.TimelineSession.FilesMayHaveChanged();
            _penumbra.Ipc.ResourcesChanged += Ui.Timeline.TimelineSession.FilesMayHaveChanged;
            _timelineWindow.AttachPoseFolders(_config, SaveConfiguration);
            // Partners: a second GPose actor from a preset, with its Penumbra collection, Glamourer design and Customize+ profile.
            var partnerStore = new PartnerPresetStore(configDirectory, message => log.Warning("{Message}", message));
            _actorSpawner = new ActorSpawner(framework, clientState, objects, interop, log);
            _partners = new PartnerService(partnerStore, _actorSpawner, new PartnerCollections(_penumbra.Ipc, () => _penumbra.Ipc.Available),
                new GlamourerIpc(pi, log), new CustomizePlusProfiles(pi, log), warn: message => log.Warning("{Message}", message));
            // Each spawned preset gets a Timeline workspace of its own, shown while it is the GPose target; the dock lists them.
            _timelineWindow.AttachPartnerService(_partners, _window.ShowingPartner);
            // The action bar's Slappy popup pairs you and the partners for Slappy & Grabby's GPose DPS.
            _timelineWindow.AttachSlappy(new SlappyIpc(pi, log));
            // Recording a partner takes its preset's profile off for the recording and puts it back after.
            _recorder.Partners = _partners;
            // A partner workspace's preview left by a crash goes now, whether or not that workspace is opened again.
            foreach (var preset in Services.Animations.Preview.AnimationPreviewService.PartnerRecords(configDirectory))
                _workspaceServices.For(new Ui.Timeline.WorkspaceKey(preset));
            // The shortcut keys of the windows outside the Timeline, and the pick's Escape, taken from the game while a window waits for a click.
            _materialKeys = new Ui.Timeline.ShortcutKeys(keyState, framework);
            // In GPose your posed character walks or runs for the builder through the Timeline preview's playback.
            _physicsWindow = new PhysicsWindow(_physics, _animationPlayback, _config, SaveConfiguration, log, framework, _materialKeys);
            // Its walk or run ends the Timeline's preview and Live on that playback or actor first, as a loader play does (cell 23).
            _physicsWindow.OutsidePlay = _timelineWindow.OutsidePlay;
            _window.AttachPhysics(_physicsWindow.Open);
            _window.AttachHeadTracking(_headTracking);
            // The Material window: every setting of a material named, shown on the character through a temporary mod, saved with a backup.
            // One window per open material, each with its own preview.
            _windowSystem = new WindowSystem();
            var materialSaves = new Services.PreviewMods.PreviewModService(_penumbra.Previews);
            // Picking a row from the character: a material an open window shows gives its current rows. The windows exist before any pick runs.
            var lookPicker = new Services.Materials.LookPicker(framework, objects, data, _penumbra.Ipc, skeletons, log, index => _materialWindows!.OpenOn(index));
            var materialToasts = new Ui.Main.UiNotifications(_config, notifications, log);
            _materialWindows = new Ui.Material.MaterialWindows(_windowSystem, Services.Materials.MaterialPreviewService.RecordedSlots(configDirectory),
                slot => new Services.Materials.MaterialPreviewService(_penumbra.Ipc, _penumbra.Previews, framework, log, configDirectory,
                    () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory), slot),
                (slot, preview) => new Ui.Material.MaterialWindow(slot, materialSaves, preview, _penumbra.Ipc, _previews, data, textureProvider, framework, objects, log,
                    lookPicker, materialToasts, _config, _materialKeys, _history, () => HistoryUndoFlow),
                lookPicker);
            // Hovering a material in On Screen lights it up on the character; it goes dark before a Material window opens on it.
            _materialHighlight = new Services.Materials.MaterialHighlight(objects, framework, log, row => _materialWindows.Shows(row));
            _window.AttachMaterialHighlight(_materialHighlight);
            _window.AttachMaterials((row, actor, copies) =>
            {
                _materialHighlight.Clear();
                _materialWindows.Open(row, actor, copies);
            }, Ui.Material.MaterialWindow.EditBlock);
            // The Texture Editor: a texture row's channels tuned in game, shown on the character through a GPU swap, saved through its session.
            // The session opens on a worker; the window takes it on the framework thread.
            _textureEditor = new Ui.TextureEditing.TextureEditorWindow(_textures, textureProvider, objects, framework, data, _materialKeys, log);
            _window.AttachTextureEditor((session, request, actor, row) =>
                _ = framework.RunOnFrameworkThread(() => _textureEditor.Open(session, request, actor, row)));
            // Test tools for XIV Bridge (Tests/*.md checks), only when running as a dev plugin.
            if (pi.IsDev)
                _bridgeTools = new Services.Testing.BridgeTools(pi, framework, log, _config, _contexts, _backups, estEntries, _physicsWindow, _materialWindows);
            // Automatic cache cleanup also removes old exports from the cache's export folder, the backups of
            // optimized textures and cleaned-up mods, and the layers of textures changed since, after the days set in Settings.
            _textures.AdditionalCacheCleanup = () =>
            {
                _compression.ExpireBackups();
                _studio?.Backups.Expire(DateTime.UtcNow, TextureFiles.CacheRootFor(_config.TextureCacheDirectory), _config.CacheRetention);
                _textures.CleanUpProjects(DateTimeOffset.UtcNow);
                var (files, bytes) = _gameExport.CleanCache(TextureFiles.CacheRootFor(_config.TextureCacheDirectory), _config.CacheRetention);
                if (files > 0)
                    _log.Information($"Cache cleanup removed {files:N0} old Game Files export files ({bytes / (double)(1L << 20):0.0} MB).");
            };
            if (_config.AutomaticCacheCleanup)
                _textures.RequestCacheCleanup();
            _exportServer.ImportFailureReceived += _window.ReportImportFailure;
            _exportServer.ImportReported += _window.ReportImport;
            _window.AttachListener(() => _exportServer.Problem);
            // Blender, texture editor and Painter setup, shared by first-time setup and Settings.
            _toolSetup = new ToolSetupViews(_config, SaveConfiguration, _blender, _log);
            // The cache folder window, first-time setup and Settings check folders against Penumbra's mod folder, read on the framework thread.
            Func<Task<string?>> readModDirectory = () => framework.RunOnFrameworkThread(() => _penumbra.Ipc.GetModDirectory());
            // Stores opened at start keep the folder they opened on; first-time setup can change it before the next reload.
            var startCacheDirectory = _config.TextureCacheDirectory;
            _cacheFolderWindow = new CacheFolderWindow(_config, SaveConfiguration, readModDirectory, () => CacheMoveReport,
                () => _textures.Sessions.Count > 0,
                () => !string.Equals(startCacheDirectory, _config.TextureCacheDirectory, StringComparison.OrdinalIgnoreCase));
            _setupWindow = new FirstTimeSetupWindow(
                _config,
                SaveConfiguration,
                _window.RequestCacheSynchronization,
                _window.OpenAfterSetup,
                _pi,
                _toolSetup,
                _log,
                readModDirectory,
                _cacheFolderWindow.Open);
            _settingsWindow = new SettingsWindow(
                _config,
                SaveConfiguration,
                () => _exportServer.Restart(),
                _log,
                _window.RequestCacheSynchronization,
                OpenSetupFromSettings,
                _toolSetup,
                _cacheFolderWindow.Open,
                () => CacheMoveReport,
                cacheStartupError);
            _settingsWindow.AttachAnimations(_animations, animationError);
            _settingsWindow.AttachSoundTools(_soundTools);
            _settingsWindow.AttachListener(() => _exportServer.Problem);
            _settingsWindow.AttachReport(() => SupportReportAsync(framework, objects, animationError, cacheStartupError));
            // A mod added, deleted or renamed in Penumbra shows in Settings' library list while it is open.
            _penumbra.Ipc.ModsChanged += _settingsWindow.ModsChanged;
            // The Mod Browser: Penumbra's mods as a library, a window per open mod, and the modpack builder.
            Studio.StudioServices.Initialize(pi, log, data, textureProvider, dragDrop, framework);
            _config.Studio.AttachSave(SaveConfiguration);
            _studio = new Studio.StudioHost(_config.Studio, configDirectory, _settingsWindow.Open,
                () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory),
                () => objects.LocalPlayer is { } player && player.Customize.Length > 4
                    ? Studio.Models.RaceInfo.FromCustomize(player.Customize[0], player.Customize[1], player.Customize[4])
                    : null,
                () => framework.RunOnFrameworkThread(_penumbra.Activation.RedrawPlayerOwnedEntitiesOnFramework), recoveryRoot);
            _studio.Keys = _materialKeys;   // the build and mod windows' shortcuts
            _studio.Jobs.Turn = (mod, on, collection) => _penumbra.Activation.TurnModAsync(mod, on, collection.Id, collection.Name);
            _studio.History = (_history, () => HistoryUndoFlow);
            _studio.OpenHistory = () =>
            {
                _window.ShowTab(Ui.MainTab.TextureEdits);
                _window.Open();
            };
            // A hair the Mod Browser builds from a Blender stash model with a hair rig gets its skeleton, physics and EST entry.
            var hairSkeletonService = _penumbra.HairSkeletons;
            _studio.HairSkeletons = (rig, modFolder, modDirectory, model) =>
            {
                var (plan, error) = hairSkeletonService.PrepareAsync(rig, modFolder, modDirectory, model).GetAwaiter().GetResult();
                return plan is null
                    ? (null, [error ?? "The hair skeleton could not be built."])
                    // A skeleton that isn't written throws, and the build reports the race as failed.
                    : (plan.SkeletonId, hairSkeletonService.Apply(plan, modFolder, modDirectory, model));
            };
            _window.AttachStudio(_studio);
            _onScreen.ItemName = new WornItemNames(_studio.GameData, data).Of;
            _bridgeTools?.AttachStudio(_studio);
            // Each Mod Browser operation that changed files is one save history entry; a history fault never fails the operation.
            _studio.Backups.Recorded += entry =>
            {
                try { _history.Add(Services.History.HistoryEntries.ModBrowser(entry)); }
                catch (Exception error) { _log.Warning(error, "A Mod Browser change couldn't be added to the save history."); }
            };
            // The Mod Browser's own Restore undoes its history row too.
            _studio.Backups.Restored += entry =>
            {
                try { Services.History.HistoryUndoers.MarkModBrowserRestored(_history, entry.Id, DateTimeOffset.UtcNow); }
                catch (Exception error) { _log.Warning(error, "A Mod Browser restore couldn't be marked in the save history."); }
            };
            _historyUndo = BuildHistoryUndo(framework);
            HistoryUndoFlow = new Services.History.HistoryUndoFlow(_historyUndo, () => _history.UndoReady,
                action => _ = framework.RunOnFrameworkThread(action),
                error => _log.Warning(error, "An undo's finish handler failed."));
            // Restore this version on a texture row: an open session restores through itself, a discarded one has its mod file written.
            var rowTextures = _textures;
            var rowStore = _backups;
            var rowRestore = new Services.History.TextureRowRestore(_history,
                id => rowTextures.Sessions.Any(session => session.Id == id),
                id => rowTextures.Sessions.FirstOrDefault(session => session.Id == id) is { } session ? Path.Combine(session.Directory, "original.tex") : null,
                (id, backup) => rowTextures.RestoreVersionAsync(id, backup.Length == 0 ? null : new Models.TextureVersion { Backup = backup }),
                id =>
                {
                    var session = rowTextures.Sessions.First(s => s.Id == id);
                    return (session.LastCommittedHash, rowStore.Describe(session.ModDirectory, session.RelativePath).Id, Path.GetFileName(session.LastBackup));
                },
                rowStore.Resolve,
                _historyPreview!,
                file =>
                {
                    var newest = rowStore.List(file.ModDirectory, file.RelativePath).FirstOrDefault();
                    return newest is null ? null : (newest.TargetId, newest.Name);
                },
                Services.History.HistoryImport.HashFile,
                file => Services.SharedTextures.EditBlock(file.GamePath, false),
                () => DateTimeOffset.UtcNow,
                // Refused before the session's restore pauses it.
                id => rowTextures.IsClaimed(id) ? TextureEditService.ClaimedMessage + "."
                    : rowTextures.Sessions.FirstOrDefault(session => session.Id == id) is { } session && (session.Conflict || session.NeedsMod)
                    ? Services.History.TextureRowRestore.ReconnectFirst
                    : null);
            _window.AttachHistory(_history, _historyUndo, HistoryUndoFlow, _timelineWindow,
                (row, save, overwrite) => rowRestore.RestoreAsync(row, save, overwrite), rowRestore.PreviewFile);
            // Undo last save in the Timeline goes through the history too.
            _timelineWindow.AttachHistory(_history, HistoryUndoFlow);
            // A Material window reads its file again after an undo it didn't start put it back.
            _materialWindows.AttachHistory(HistoryUndoFlow);
            // Settings > Libraries' Edit: a sound library's files added, edited and removed in one save, each save a Save history entry.
            var activation = _penumbra.Activation;
            _soundLibrary = new Ui.SoundLibrary.SoundLibraryWindow(_config, _animations, data, framework, keyState, log, _soundPlayer, _soundTools, _history,
                _studio.Backups, () => _studio.CacheRoot,
                directory => activation.ReloadModOnFramework(directory) is { Success: false } failed ? failed.Message : null);
            _settingsWindow.AttachSoundLibrary(_soundLibrary.Open);
            // Item effects: a gear item's effect, the sounds it plays and a Body item's movement sound, previewed through a temporary mod, saved into its mod or a new one.
            var itemEffectService = new Services.ItemEffects.ItemEffectService(_penumbra.Ipc, _penumbra.Previews, activation, _studio.Backups, data,
                framework, objects, log, _soundPlayer, _soundTools,
                new Services.Animations.Timeline.TimelineCatalog(data, log, bytes => Services.Audio.ScdFile.TrySeconds(bytes)),
                _penumbra.ExportGate, () => _studio.CacheRoot, () => _config.Studio.ModAuthor,
                () => _config.SoundEffectLibraries);
            _itemEffects = new Ui.ItemEffects.ItemEffectsWindow(itemEffectService, framework, objects, log);
            // The Mod Browser's set-ups pick an item's effect from the same list.
            _studio.ItemEffects = itemEffectService;
            _window.AttachItemEffects((row, actor, copies) =>
            {
                if (copies != null)
                    _itemEffects.OpenMod(row, actor, copies);
                else
                    _itemEffects.OpenWorn(row, actor);
            }, Ui.ItemEffects.ItemEffectsWindow.Block);
            // Model parts: a worn model's parts hidden, removed or given toggles, previewed through a temporary mod, saved into its mod or a new one.
            // The preview's slot is past every Material window's: their leftover records have up to three digits, so none of them takes it over.
            const int partsPreviewSlot = 999;
            _modelParts = new Ui.ModelParts.ModelPartsWindow(new Services.ModelParts.ModelPartsService(_penumbra.Ipc, _penumbra.Sources, resourceSources, activation,
                    new Services.PenumbraMods.NewModWriter(_penumbra.Ipc, activation, framework, log, _penumbra.ExportGate),
                    new Services.Materials.MaterialPreviewService(_penumbra.Ipc, _penumbra.Previews, framework, log, configDirectory,
                        () => TextureFiles.EnsureCacheRoot(_config.TextureCacheDirectory), partsPreviewSlot),
                    lookPicker, _studio.Backups, [neckSeam.Store, faceAsymmetryPreviews], data, objects, framework, log, _penumbra.ExportGate, () => _studio.CacheRoot,
                    () => _config.Studio.ModAuthor),
                _materialKeys, _history, () => HistoryUndoFlow, _window.EditModelInBlender, log);
            _window.AttachModelParts(_modelParts.Open);
            _penumbra.Ipc.ModsChanged += _soundLibrary.ModsChanged;
            // Old backups of optimized textures and cleaned-up mods, and old texture layers, go after the days set in Settings even with automatic
            // cleanup off, now that they no longer sit in a temp folder that empties itself. Once here, off the framework thread and
            // after every store opened on its final folder; again with each cleanup.
            var compression = _compression;
            var studioBackups = _studio.Backups;
            var textures = _textures;
            var expiryCache = _config.TextureCacheDirectory;
            var expiryRetention = _config.CacheRetention;
            var history = _history;
            var expiryStop = _importStop.Token;
            _ = Task.Run(() =>
            {
                // Each on its own, so a store that can't be cleaned leaves the others their turn; an unload ends it between two.
                foreach (var expire in new Action[]
                         {
                             compression.ExpireBackups,
                             () =>
                             {
                                 // Before the clean-up: what a crash cut off is listed first, so its copies are kept as long as any other's.
                                 var stopped = studioBackups.RecoverInterrupted(DateTime.UtcNow, TextureFiles.CacheRootFor(expiryCache), expiryRetention);
                                 if (stopped.Count > 0)
                                     _log.Information($"Added {stopped.Count:N0} changes that stopped part-way to the save history.");
                             },
                             () => studioBackups.Expire(DateTime.UtcNow, TextureFiles.CacheRootFor(expiryCache), expiryRetention),
                             () => history.Prune(DateTimeOffset.UtcNow),
                             () => textures.CleanUpProjects(DateTimeOffset.UtcNow),
                         })
                {
                    if (expiryStop.IsCancellationRequested)
                        return;
                    try { expire(); }
                    catch (Exception error) { _log.Warning(error, "Could not clean up old backups at start."); }
                }
            });
            // The saves the old stores kept go into the save history once, off the framework thread, as the stores stand now; a backup made
            // after this moment is a live save's. Without Penumbra's mod folder or the real backup store (a cache that didn't open leaves the
            // config folder in its place) it waits for a later start. Without the animation editor it waits too (without its records the
            // animation backups would come in as plain files, for good), but this session's saves can be undone meanwhile. A log kept in memory
            // only can't keep what it imports: its saves are undoable at once, and a later start imports.
            if (!history.ImportedOldStores && !history.Available)
                history.SetImported();
            else if (!history.ImportedOldStores && roots == CacheStartup.Roots.Today && cacheRoot is null)
                _log.Information("Earlier saves join the save history at a later start: the cache folder that holds their backups didn't open.");
            else if (!history.ImportedOldStores && _animations is null)
            {
                history.DeferImport();
                _log.Information("Earlier saves join the save history at a later start: the animation editor didn't start.");
            }
            else if (!history.ImportedOldStores && _animations is { } animationEdits && backupRoot is { } importBackupRoot)
            {
                var startMods = penumbraModDirectory;
                var importStart = DateTimeOffset.UtcNow;
                var importJournals = animationEdits.Recovery.ToArray();
                var importModBrowser = studioBackups.All;
                var importCompression = new Services.TextureCompression.TextureBackupJournal
                {
                    Compressed = [.. compression.Backups.Compressed], Refits = [.. compression.Backups.Refits], Restored = [.. compression.Backups.Restored],
                };
                // Each session as it is now: its saves go on changing its versions while the import runs.
                var importSessions = _textures.Sessions.Select(session => session with { Versions = [.. session.Versions] }).ToArray();
                var importStore = _backups;
                var importRetention = _config.CacheRetention;
                var importStop = _importStop.Token;
                _ = Task.Run(async () =>
                {
                    // Penumbra may load after this plugin: its folder is read again now, then the work goes back off the game thread.
                    var importMods = startMods;
                    if (string.IsNullOrEmpty(importMods))
                    {
                        try { importMods = await readModDirectory().ConfigureAwait(false); }
                        catch (Exception error) { _log.Debug($"Penumbra's mod folder couldn't be read for the save history: {error.Message}"); }
                        await Services.PenumbraMods.FrameworkThread.LeaveFrameworkThread();
                    }
                    if (string.IsNullOrEmpty(importMods) || !Directory.Exists(importMods))
                    {
                        _log.Information("Earlier saves join the save history at a later start: Penumbra's mod folder couldn't be read.");
                        history.DeferImport();
                        return;
                    }
                    var imported = Services.History.HistoryImport.RunOnce(history, () =>
                    {
                        var ids = Services.History.HistoryImport.TargetIds(Path.Combine(importBackupRoot, "Backups"));
                        var targets = Services.History.HistoryImport.MapTargets(importMods, ids, out var links)
                                      ?? throw new DirectoryNotFoundException("Penumbra's mod folder is gone.");
                        if (ids.Count > targets.Count)
                            _log.Information($"The save history left out the backups of {ids.Count - targets.Count:N0} files no mod holds any more " +
                                             $"({links:N0} linked mod folders not followed).");
                        var mainStore = Services.History.HistoryImport.MainStore(importStore, importMods, targets, Services.History.HistoryImport.HashFile,
                            out var unreadable);
                        var skipped = new List<Exception>();
                        var rows = Services.History.HistoryImport.Build(importJournals, importModBrowser, importCompression, importSessions, mainStore,
                            Services.History.HistoryImport.HashFile, importStart, importRetention, history.Entries, skipped.Add);
                        if (unreadable + skipped.Count > 0)
                            _log.Warning($"The save history left out {unreadable + skipped.Count:N0} earlier saves it couldn't read " +
                                         $"({(skipped.Count > 0 ? skipped[0].Message : "unreadable backups")}).");
                        return rows;
                    }, error => _log.Warning(error, "The old backups couldn't be added to the save history; the next start tries again."), importStop);
                    if (imported is { } count)
                        _log.Information($"Added {count:N0} earlier saves to the save history.");
                    else if (!history.ImportedOldStores)
                        history.DeferImport();   // it failed: this session's saves stay undoable, and the next start tries again
                });
            }

            // Guided tours: the windows mark the controls a tour points at as they draw, and the overlay draws the step over them.
            _tourRunner = new Ui.Tours.TourRunner(() => _config.CompletedTours, SaveConfiguration, paused: _window.TourPaused,
                ended: tour => _tourVanillaOffer?.Ended(tour));   // made after the overlay, below
            // Sends and exports end on workers: what the tours wait for is posted to the framework thread, where the seams read it.
            var tourEvents = new Ui.Tours.TourEvents();
            _tourModelSent = (success, gamePath, gameData) => _ = framework.RunOnFrameworkThread(() => tourEvents.ModelSent(success, gamePath, gameData));
            _window.ModelSent += _tourModelSent;
            _tourExportLanded = (success, code) => _ = framework.RunOnFrameworkThread(() => tourEvents.ExportLanded(success, code));
            _exportServer.ExportLanded += _tourExportLanded;
            // Builds finish on the framework thread, in the Mod Browser's update.
            _tourBuildFinished = report => tourEvents.BuildFinished(report.Succeeded);
            _studio.Builds.Finished += _tourBuildFinished;
            var tourSeams = new Ui.Tours.TourSeams
            {
                PenumbraAvailable = () =>
                {
                    try { return _penumbra.Ipc.Available; }
                    catch (Exception e) { _log.Debug(e.Message); return false; }
                },
                BlenderOnline = () => _window.BlenderState == BlenderConnectionState.Online,
                IsGPosing = () => clientState.IsGPosing,
                OpenMainWindow = _window.Open,
                ShowTab = _window.ShowTab,
                TexturesPicked = () => _window.OnScreenTexturesPicked,
                TextureMenuOpen = () => _window.TextureMenuOpen,
                IncludeVanilla = () => _config.IncludeVanillaResources,
                OnScreenReading = () => _onScreen.IsRefreshing && _onScreen.Items.Count == 0,
                Marked = Ui.Tours.TourTargets.Seen,
                QuickGroupShown = _window.QuickGroupShown,
                PhysicsEditorOpen = () => _physicsWindow.IsOpen,
                HistoryHasRows = () => _window.HistoryHasRows,
                TextureSessionsAny = () => _textures.Sessions.Count > 0,
                Now = () => DateTime.Now,
                ShowOnly = _window.ShowOnly,
                PickedTextureMenuOpen = () => _window.PickedTextureMenuOpen,
                HistorySaves = () => _history.Counts.Entries,
                HistoryUndos = () => _history.Counts.Undone,
                TextureModNamePending = () => _window.TextureModNamePending,
                PrefillTextureModName = _window.PrefillTextureModName,
                TextureEditorOpen = () => _textureEditor.IsOpen,
                ReopenTextureEditor = _textureEditor.Reopen,
                TextureEditorOpens = () => _textureEditor.Opens,
                TextureHasDocument = () => _textureEditor.HasDocument,
                TextureDirty = () => _textureEditor.Dirty,
                TextureStackCount = () => _textureEditor.StackCount,
                TexturePaintSteps = () => _textureEditor.PaintSteps,
                TextureSaving = () => _textureEditor.Saving,
                TextureSaves = () => _textureEditor.Saves,
                TextureSession = () => _textureEditor.ShownSession,
                TextureSessionNeedsMod = () => _textureEditor.ShownSessionNeedsMod,
                ModelsSent = () => tourEvents.ModelsSent,
                LastSentGamePath = () => tourEvents.LastSentGamePath,
                LastSentWasGame = () => tourEvents.LastSentWasGame,
                NewModExports = () => tourEvents.NewModExports,
                ModExports = () => tourEvents.ModExports,
                PointAtSource = _window.PointAtSource,
                MaterialOpens = () => _materialWindows.Opens,
                MaterialOpen = () => _materialWindows.Last?.IsOpen == true,
                ReopenMaterial = () => _materialWindows.Last?.Reopen(),
                MaterialLoaded = () => _materialWindows.Last?.Loaded == true,
                MaterialEdits = () => _materialWindows.Last?.Edits ?? 0,
                MaterialDirty = () => _materialWindows.Last?.Dirty == true,
                MaterialEditTarget = () => _materialWindows.Last?.TourEditTarget,
                MaterialSourceIsGame = () => _materialWindows.Last?.SourceIsGame == true,
                MaterialPresets = () => _materialWindows.Last?.PresetsAvailable == true,
                MaterialNaming = () => _materialWindows.Last?.NamingMod == true,
                MaterialSaving = () => _materialWindows.Last?.Saving == true,
                PrefillMaterialModName = name => _materialWindows.Last?.PrefillModName(name),
                TimelineOpen = () => _timelineWindow.IsOpen,
                ShowTimeline = _timelineWindow.Show,
                ShowTimelineLoader = _timelineWindow.ShowLoader,
                ResetTimelineScroll = () => _timelineWindow.Shown.ResetCanvasScroll(),
                TimelineClipOpen = () => _timelineWindow.ClipTitle != null,
                TimelineClip = () => _timelineWindow.ClipKey,
                TimelineClipPicks = () => _timelineWindow.ClipPicks,
                TimelineAsksDiscard = () => _timelineWindow.Shown.AsksDiscard,
                TimelineKeptHolds = () => _timelineWindow.KeptHolds,
                TimelineCutParts = () => _timelineWindow.CutParts,
                TimelineClipMenuOpen = () => _timelineWindow.Shown.ClipMenuShown,
                TimelineSounds = () => _timelineWindow.SoundEvents,
                TimelineSoundPickerOpen = () => _timelineWindow.Shown.SoundPickerShown,
                TimelinePreviewPrint = () => _timelineWindow.Shown.Preview.Fingerprint,
                TimelinePreviewBuilding = () => _timelineWindow.Shown.PreviewBuilding,
                TimelineLive = () => _timelineWindow.LiveOnAny,
                TimelineLiveBlocked = () => _timelineWindow.LiveBlockedNow,
                TimelinePaused = () => _timelineWindow.Shown.Paused,
                TimelinePlaying = () => _timelineWindow.PlayingAny,
                TimelinePlayhead = () => _timelineWindow.ShownPlayhead,
                TimelineLength = () => _timelineWindow.ClipLength,
                TimelineAddLayerMenuOpen = () => _timelineWindow.Shown.AddLayerMenuShown,
                TimelineOffsetLayers = () => _timelineWindow.OffsetLayers,
                TimelineLayersOf = _timelineWindow.LayersOf,
                TimelineJitterFixes = () => _timelineWindow.JitterFixes,
                TimelineMenuHovered = Ui.Tours.TourTargets.Hovered,
                TimelineLayerKind = () => _timelineWindow.SelectedLayer?.Kind,
                TimelineLayerAmount = () => _timelineWindow.SelectedLayer?.Amount,
                TimelineLookFollow = () => _timelineWindow.SelectedLayer?.Look?.Follow,
                TimelineDocument = () => _timelineWindow.ShownDocument,
                TimelineSavePopupOpen = () => _timelineWindow.SavePopupOpen,
                TimelineLastSave = () => _timelineWindow.Shown.Footer.LastSaveId,
                TimelineSaving = () => _timelineWindow.SaveWorking,
                TimelineSavesToNewMod = () => _timelineWindow.SavesToNewMod,
                TimelineModName = () => _timelineWindow.SaveModName,
                TimelineOfferedModName = () => _timelineWindow.OfferedModName,
                KeepTimelineSaveInNewMod = _timelineWindow.KeepSaveInNewMod,
                TimelineLoops = () => _timelineWindow.ClipLoops,
                TimelineCutSelected = () => _timelineWindow.CutSelected,
                TimelineLengthOpen = () => _timelineWindow.Shown.LengthPopupShown,
                TimelineSpawnOpen = () => _timelineWindow.SpawnPopupShown,
                TimelinePartners = () => _timelineWindow.PartnersHere,
                BonesOpen = () => _timelineWindow.Bones.IsOpen,
                ShowBones = () =>
                {
                    _timelineWindow.Bones.IsOpen = true;
                    _timelineWindow.Bones.BringToFront();
                },
                TimelineBone = () => _timelineWindow.Shown.PrimaryBone,
                TimelineBoneKeyed = () => _timelineWindow.BoneKeyed,
                ShowPhysics = () => _physicsWindow.ShowForTour(),
                ShowPhysicsSimple = () => _physicsWindow.ShowForTour(inSimple: true),
                PhysicsSimpleParts = () => _physicsWindow.SimpleParts,
                PhysicsSimplePart = () => _physicsWindow.SimplePart,
                PhysicsLookMoves = _physicsWindow.LookMoves,
                PhysicsBodyOpen = () => _physicsWindow.BodyOpen,
                PhysicsBusy = () => _physicsWindow.Working,
                PhysicsAreas = () => _physicsWindow.AreaCount,
                PhysicsOpenAreas = () => _physicsWindow.OpenAreas,
                PhysicsFocus = () => _physicsWindow.Focused,
                PhysicsTab = () => _physicsWindow.FocusTab,
                PhysicsCanMirror = () => _physicsWindow.CanMirror,
                PhysicsRevision = () => _physicsWindow.DocumentRevision,
                PhysicsPreviewOn = () => _physicsWindow.PreviewShown,
                PhysicsWalking = () => _physicsWindow.WalkingNow,
                PhysicsFits = () => _physicsWindow.FitsDone,
                PhysicsFitOpen = () => _physicsWindow.FitPopupShown,
                PhysicsSaveOpen = () => _physicsWindow.SavePopupShown,
                PhysicsSavesToNewMod = () => _physicsWindow.SavesToNewMod,
                KeepPhysicsSaveInNewMod = _physicsWindow.KeepSaveInNewMod,
                PhysicsSaves = () => _physicsWindow.OwnSaves,
                BuildOpen = () => _studio.BuildOpen,
                OpenBuild = _studio.OpenBuild,
                // The draft's items as the Mod Browser's tile counts them, also before the build window first read them.
                BuildItems = () => _studio.Configuration.ModpackItems.Count,
                BuildBrowsing = () => _studio.Pack.ActiveStage == Studio.Models.StageId.Browse,
                ShowBuildSetUp = () => _studio.Pack.GoToStage(Studio.Models.StageId.Details),
                ShowBuildOverview = () => _studio.Pack.GoToStage(Studio.Models.StageId.ModInfo),
                BuildModName = () => _studio.Pack.ModName,
                BuildDefaultModName = _studio.Pack.DefaultModName,
                SetBuildModName = name =>
                {
                    _studio.Pack.ModName = name;
                    _studio.Pack.MarkDirty();
                },
                BuildRunning = () => _studio.Builds.IsRunning,
                BuildBlocked = () => _studio.Builds.CanBuild(out var reason) ? null : reason,
                BuildsSucceeded = () => tourEvents.BuildsSucceeded,
            };
            var tours = Ui.Tours.TourCatalog.Build(tourSeams);
            _tourOverlay = new Ui.Tours.TourOverlay(_tourRunner);
            // A tour that asked for Include vanilla offers to untick it again as it ends, the way the tick does.
            _tourVanillaOffer = new Ui.Tours.TourVanillaOffer(() => _config.IncludeVanillaResources, () => _config.IncludeVanillaResources = false,
                SaveConfiguration, () => _tourRunner.Running, () => _window.IsOpen && _window.ActiveTab == Ui.MainTab.OnScreen,
                () => _tourOverlay.Hint, _tourOverlay.ShowHint, _tourOverlay.DismissHint);
            _bridgeTools?.AttachTours(_tourRunner, _tourOverlay);
            _toursWindow = new Ui.Tours.ToursWindow(_config, SaveConfiguration, _tourRunner, tours, tourSeams);
            _window.AttachTours(
                () => _tourRunner.Start(Ui.Tours.TourCatalog.Find(tours, Ui.Tours.TourCatalog.BasicsKey)!),
                OpenTours,
                () => _tourOverlay.ShowHint(new Ui.Tours.TourHint(Ui.Tours.TourTargetIds.MainHeaderTours, "Tours live here", "Open them any time.", "Got it")),
                () => _tourRunner.Running);
            // The windows that have a tour: a Tour button in each header, lit while its tour runs, and a hint at it as the window first opens.
            _tourHints = new Ui.Tours.TourWindowHints(
            [
                new(Ui.Tours.TourCatalog.AnimationKey, "Timeline", Ui.Tours.TourTargetIds.TimelineHeaderTour, () => _timelineWindow.IsOpen),
                new(Ui.Tours.TourCatalog.BonesKey, "Bones window", Ui.Tours.TourTargetIds.BonesHeaderTour, () => _timelineWindow.Bones.IsOpen),
                // One for each mode, as each has a tour of its own.
                new(Ui.Tours.TourCatalog.PhysicsSimpleKey, "physics editor", Ui.Tours.TourTargetIds.PhysicsHeaderTour,
                    () => _physicsWindow.IsOpen && _physicsWindow.InSimple),
                new(Ui.Tours.TourCatalog.PhysicsKey, "physics editor's Advanced mode", Ui.Tours.TourTargetIds.PhysicsHeaderTour,
                    () => _physicsWindow.IsOpen && !_physicsWindow.InSimple)
                {
                    Body = "A tour goes through its settings with you.",
                },
                new(Ui.Tours.TourCatalog.TextureKey, "Texture Editor", Ui.Tours.TourTargetIds.TextureHeaderTour, () => _textureEditor.IsOpen),
                new(Ui.Tours.TourCatalog.MaterialKey, "material editor", Ui.Tours.TourTargetIds.MaterialHeaderTour, () => _materialWindows.Last?.IsOpen == true),
                new(Ui.Tours.TourCatalog.BuildKey, "build window", Ui.Tours.TourTargetIds.BuildHeaderTour, () => _studio.BuildOpen)
                {
                    Body = "A tour builds your first mod with you.",
                },
            ],
                () => _config.TourHints, () => _config.CompletedTours, () => _config.HintedTours, SaveConfiguration,
                () => _tourRunner.Running || _window.TourOfferPending || _setupWindow.IsOpen,
                () => _tourOverlay.Hint, _tourOverlay.ShowHint, _tourOverlay.DismissHint,
                key => _tourRunner.Resume(Ui.Tours.TourCatalog.Find(tours, key)!),
                Ui.Tours.TourTargets.Seen, () => Environment.TickCount64);
            _timelineWindow.HeaderActions.Add(TourAction(Ui.Tours.TourCatalog.AnimationKey, Ui.Tours.TourTargetIds.TimelineHeaderTour));
            _timelineWindow.Bones.HeaderActions.Add(TourAction(Ui.Tours.TourCatalog.BonesKey, Ui.Tours.TourTargetIds.BonesHeaderTour));
            _physicsWindow.HeaderActions.Add(TourAction(() => _physicsWindow.InSimple ? Ui.Tours.TourCatalog.PhysicsSimpleKey : Ui.Tours.TourCatalog.PhysicsKey,
                Ui.Tours.TourTargetIds.PhysicsHeaderTour));
            _textureEditor.HeaderActions.Add(TourAction(Ui.Tours.TourCatalog.TextureKey, Ui.Tours.TourTargetIds.TextureHeaderTour));
            // Only the window the last material opened in marks its button, as the material tour points into that one.
            _materialWindows.AddHeaderAction(window => TourAction(Ui.Tours.TourCatalog.MaterialKey, Ui.Tours.TourTargetIds.MaterialHeaderTour, () => window.TourFocus));
            _studio.BuildHeaderActions.Add(TourAction(Ui.Tours.TourCatalog.BuildKey, Ui.Tours.TourTargetIds.BuildHeaderTour));

            _windowSystem.AddWindow(_window);
            _windowSystem.AddWindow(_toursWindow);
            _windowSystem.AddWindow(_changelogWindow);
            _windowSystem.AddWindow(_setupWindow);
            _windowSystem.AddWindow(_settingsWindow);
            _windowSystem.AddWindow(_cacheFolderWindow);
            _windowSystem.AddWindow(_timelineWindow);
            _windowSystem.AddWindow(_timelineWindow.Bones);
            _windowSystem.AddWindow(_timelineWindow.Poses);
            _windowSystem.AddWindow(_timelineWindow.ModPresets);
            _windowSystem.AddWindow(_timelineWindow.Overlay);
            _windowSystem.AddWindow(_gposeTimelineIcon);
            _windowSystem.AddWindow(_physicsWindow.Overlay);
            _windowSystem.AddWindow(_physicsWindow);
            _windowSystem.AddWindow(_textureEditor);
            _windowSystem.AddWindow(_soundLibrary);
            _windowSystem.AddWindow(_itemEffects);
            _windowSystem.AddWindow(new Ui.ItemEffects.ItemEffectsOverlay(_itemEffects));
            _windowSystem.AddWindow(_modelParts);
            _windowSystem.AddWindow(new Ui.ModelParts.ModelPartsOverlay(_modelParts));
            _materialWindows.AddJoining();

            // Material windows opened while the last frame drew join the system first.
            _host.Draw += _materialWindows.AddJoining;
            _host.Draw += _windowSystem.Draw;
            // After the windows, which mark the hints' controls, and before the overlay, so a hint that should go is gone this frame.
            _host.Draw += _tourHints.Tick;
            _host.Draw += _tourVanillaOffer.Tick;
            // After the windows, so it sees the controls they marked this frame.
            _host.Draw += _tourOverlay.Draw;
            // After the windows, so the row hovered this frame is lit this frame.
            _host.Draw += _materialHighlight.Pump;
            _host.Draw += _studio.Draw;
            _host.Draw += _setupWindow.DrawFileDialog;
            _host.Draw += _toolSetup.DrawFileDialog;
            _host.Draw += _window.DrawFileDialog;
            _host.Draw += _timelineWindow.DrawFileDialog;
            _host.Draw += _physicsWindow.DrawFileDialog;
            _host.Draw += _settingsWindow.DrawFileDialog;
            _host.Draw += _cacheFolderWindow.DrawFileDialog;
            _host.Draw += _soundLibrary.DrawFileDialog;
            _pi.UiBuilder.OpenMainUi += OpenMainUi;
            _pi.UiBuilder.OpenConfigUi += _settingsWindow.Open;

            _commands.AddHandler("/ie", new CommandInfo(OnCommand)
            {
                HelpMessage = IeCommand.Help,
            });
            _commands.AddHandler("/iesettings", new CommandInfo((_, _) => _settingsWindow.Open())
            {
                HelpMessage = "Opens the XIV Instant Edit settings.",
            });

            try
            {
                _exportServer.Start();
            }
            catch (Exception e)
            {
                // A listener conflict must not prevent the rest of the plugin from loading.
                _log.Error(e, "XIV Instant Edit export receiver could not start.");
            }

            if (cacheConfigurationMigrated)
                SaveConfiguration();
            // A cache still in temp is asked about once, after first-time setup.
            if (_config.FirstTimeSetupCompleted && !_config.CacheFolderConfirmed && !_config.CacheFolderAsked
                && CacheFolderRules.IsTemporary(_config.TextureCacheDirectory, tempRoots))
                _cacheFolderWindow.Open();
            _log.Information("XIV Instant Edit loaded.");
        }
        catch
        {
            // Dalamud never unloads a plugin that failed to load: what had started (the receiver, hooks, temporary mods) goes here.
            Unload(failedLoad: true);
            throw;
        }
    }

    private void OnCommand(string command, string args)
    {
        switch (IeCommand.Parse(args))
        {
            case IeAction.Toggle: ToggleMainUi(); break;
            case IeAction.OnScreen: OpenTab(MainTab.OnScreen); break;
            case IeAction.Mods: OpenTab(MainTab.ModBrowser); break;
            case IeAction.Textures: OpenTab(MainTab.TextureEdits); break;
            case IeAction.GameFiles: OpenTab(MainTab.GameFiles); break;
            case IeAction.QuickActions: OpenTab(MainTab.QuickActions); break;
            case IeAction.Build: _studio.OpenBuild(); break;
            case IeAction.Timeline: _timelineWindow.Show(); break;
            case IeAction.Physics: _physicsWindow.Open(); break;
            case IeAction.Tours: OpenTours(); break;
            case IeAction.Changes: _changelogWindow.Open(); break;
            case IeAction.Settings: _settingsWindow.Open(); break;
            case IeAction.Refresh: _onScreen.RequestRefresh(fresh: true); break;
            case IeAction.Camera:
                var freeCamera = _timelineWindow.FreeCamera;
                if (!freeCamera.On && freeCamera.Blocked is { } blocked)
                    _chat.Print(blocked);
                else
                    freeCamera.Toggle();
                break;
            default: _chat.Print(IeCommand.Unknown(args)); break;
        }

        void OpenTab(MainTab tab)
        {
            OpenMainUi();
            _window.ShowTab(tab);
        }
    }

    private void OpenMainUi()
    {
        if (!_config.FirstTimeSetupCompleted)
        {
            _setupWindow.Open();
            return;
        }

        _window.Open();
    }

    private void ToggleMainUi()
    {
        if (!_config.FirstTimeSetupCompleted)
        {
            _setupWindow.Open();
            return;
        }

        _window.Toggle();
    }

    /// <summary> Settings' Copy report: the facts read on the framework thread, files on a worker. </summary>
    private async Task<string> SupportReportAsync(IFramework framework, IObjectTable objects, string? animationError, string cacheError)
    {
        var painter = await Task.Run(Services.Painter.PainterInstallation.InstalledVersion).ConfigureAwait(false);
        var facts = await framework.RunOnFrameworkThread(() => ReadSupportFacts(objects, painter, animationError, cacheError)).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            // The log sits two folders above the plugin's own config folder.
            var folder = _pi.ConfigDirectory.Parent?.Parent?.FullName;
            var lines = folder is null ? null : Services.Support.SupportReport.ReadEnd(Path.Combine(folder, "dalamud.log"));
            return Services.Support.SupportReport.Build(facts, lines is null ? null : Services.Support.SupportReport.Entries(lines, facts.Private), DateTimeOffset.Now);
        }).ConfigureAwait(false);
    }

    private Services.Support.SupportFacts ReadSupportFacts(IObjectTable objects, string painter, string? animationError, string cacheError)
    {
        var dalamud = _pi.GetDalamudVersion();
        var versions = new List<(string, string)>
        {
            ("Instant Edit", BlenderClient.CurrentPluginVersion + (_pi.IsDev ? " (dev plugin)" : "")),
            ("Game", _gameFiles.GameVersion),
            ("Dalamud", $"{dalamud.Version} {dalamud.BetaTrack}".Trim()),
            ("Blender add-on", _window.BlenderAddonVersion ?? "not connected"),
            ("Painter plugin", painter.Length > 0 ? painter : "not installed"),
        };
        var others = _pi.InstalledPlugins.ToLookup(plugin => plugin.InternalName, StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "Penumbra", "Glamourer", "CustomizePlus", "SimpleHeels", "Brio", "Ktisis" })
            if (others[name].OrderByDescending(plugin => plugin.IsLoaded).FirstOrDefault() is { } plugin)
                versions.Add((name, plugin.IsLoaded ? plugin.Version.ToString() : $"{plugin.Version} (off)"));

        var config = _config;
        static string Yes(bool value) => value ? "yes" : "no";
        return new Services.Support.SupportFacts(versions,
        [
            ("Penumbra", _penumbra.Ipc.Available ? null : "no answer"),
            ("Export receiver", _exportServer.Problem),
            ("Cache folder", cacheError.Length > 0 ? cacheError : null),
            ("Animations", animationError ?? _animations?.BakingProblem),
            ("Sounds", _soundPlayer.Problem),
            ("Save history", _history.Available ? null : "kept for this session only"),
        ],
        [
            ("Ports", $"Blender {config.BlenderPort}, receiver {config.ListenPort}, Painter {config.PainterPort}"),
            ("Painter actions", Yes(config.PainterIntegrationEnabled)),
            ("Own cache folder", Yes(config.CacheFolderConfirmed)),
            ("Cleanup", config.AutomaticCacheCleanup ? $"after {config.CacheRetentionDays} days" : "by hand"),
            ("Racial scaling", Yes(config.ApplyRacialScaling)),
            ("Materials in Blender", Yes(config.ApplyTexturesAndMaterials)),
            ("Existing skeleton", Yes(config.UseExistingSkeleton)),
            ("Key bone scale", Yes(config.AnimationKeyScale)),
            ("Automatic refresh", Yes(config.AutoRefreshOnScreen)),
            ("Automatic heels", Yes(config.AutoFixHeels)),
            ("Automatic face asymmetry", Yes(config.AutoFaceAsymmetry)),
            ("Automatic texture optimizing", Yes(config.AutoCompressTextures)),
            ("Refit hair UVs", Yes(config.RefitHairUvs)),
            ("Read installed mods", Yes(config.ReadInstalledMods)),
        ],
        [
            (_penumbra.Ipc.GetModDirectory() ?? "", "<mods>"),
            (config.TextureCacheDirectory, "<cache>"),
            (_pi.ConfigDirectory.FullName, "<config>"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<user>"),
            // Collections are often named after characters; one-word names ("Default") are left, as they are words of other lines too.
            .. _penumbra.Ipc.Available
                ? _penumbra.Ipc.CollectionsOnFramework().Values.Where(name => name.Contains(' ')).Select(name => (name, "<collection>")) : [],
            .. objects.OfType<Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter>()
                .Select(actor => (actor.Name.TextValue, "<character>")),
        ]);
    }

    /// <summary> A window's Tour button: starts its tour (or goes on with it after a pause), lit while it runs. </summary>
    private LinkUi.HeaderAction TourAction(string key, string target, Func<bool>? marks = null) => TourAction(() => key, target, marks);

    /// <summary> As above, for a window whose tour depends on what it shows. </summary>
    private LinkUi.HeaderAction TourAction(Func<string> key, string target, Func<bool>? marks = null)
        => new(Dalamud.Interface.FontAwesomeIcon.Route, "Tour", () =>
            {
                if (_tourRunner.Tour?.Key != key())
                    _tourHints.Start(key());
            }, () => _tourRunner.Tour?.Key == key(),
            (min, max) =>
            {
                if (marks?.Invoke() != false)
                    Ui.Tours.TourTargets.MarkRect(target, min, max);
            });

    /// <summary> The Tours window; the hint at its button has done its job. </summary>
    private void OpenTours()
    {
        _tourOverlay.DismissHint();
        _toursWindow.Open();
    }

    private void OpenSetupFromSettings()
    {
        _window.Close();
        _setupWindow.Open();
    }

    private void SaveConfiguration()
    {
        lock (_configLock)
            _pi.SavePluginConfig(_config);
    }

    /// <summary>The game thread as the framework gives it.</summary>
    private sealed class FrameworkThread(IFramework framework) : Services.History.IGameThread
    {
        public Task<T> Run<T>(Func<T> work) => framework.RunOnFrameworkThread(work);

        public Task NextFrame() => framework.DelayTicks(1);
    }

    /// <summary>The save history's undo: each source's undoer over its feature's own restore, and the store each source keeps its backups in.</summary>
    private Services.History.PreviewUndoer? _historyPreview;

    private Services.History.HistoryUndo BuildHistoryUndo(IFramework framework)
    {
        const string recheck = "Try again";
        var writer = _penumbra.Previews;
        // Each backup as its store lists it, so the restore marks the backups it takes with when the ones it put back were made.
        List<(Services.PreviewMods.PreviewSource Source, ManagedBackup Backup)> Listed(IReadOnlyList<(Services.PreviewMods.PreviewSource Source, ManagedBackup Backup)> pairs)
            => [.. pairs.Select(pair => (pair.Source, writer.ManagedBackupsFor(pair.Source)
                .FirstOrDefault(listed => listed.TargetId == pair.Backup.TargetId && listed.Name == pair.Backup.Name) ?? pair.Backup))];
        var preview = new Services.History.PreviewUndoer(
            pairs => writer.CheckPreviewSourcesAsync(pairs, recheck),
            async pairs =>
            {
                // Object 0 is the player: the restore redraws what the player owns.
                var warnings = await writer.RestorePreviewSourcesAsync(Listed(pairs), 0, recheck).ConfigureAwait(false);
                foreach (var warning in warnings)
                    _log.Warning($"Save history undo: {warning}");
                return warnings;
            },
            Services.History.HistoryImport.HashFile,
            writer.CheckAddedFilesAsync,
            async (added, at) =>
            {
                var warnings = await writer.UndoAddedFilesAsync(added, at, 0).ConfigureAwait(false);
                foreach (var warning in warnings)
                    _log.Warning($"Save history undo: {warning}");
                return warnings;
            });

        _historyPreview = preview;
        var models = _penumbra.ModelBackups;
        var model = new Services.History.ModelUndoer(async (restore, warnings) =>
        {
            var result = await models.RestoreSourceBackupAsync(restore.ModDirectory, restore.FilePath, restore.ModFolder, restore.RelativePath, restore.GamePath,
                restore.BackupName, restore.BackupTargetId, restore.ModStableId, restore.BackupHash).ConfigureAwait(false);
            Services.History.HistoryUndoers.Warn(warnings, result.Warnings);
            return result.Success ? null : result.Message;
        }, async restore =>
        {
            // The restore's first refusal: the mod is no longer registered, or the file isn't in it.
            var resolved = await _penumbra.Sources.ResolveSourceModTargetAsync(restore.ModDirectory, restore.FilePath, restore.ModFolder, restore.RelativePath,
                restore.ModStableId).ConfigureAwait(false);
            return resolved.Target is null ? resolved.Error ?? "The original Penumbra mod is no longer available." : null;
        });

        var textures = _textures;
        var mainStore = _backups;
        // The session's restore normalises a texture's mip table: a backup that changes under it goes back byte for byte instead.
        bool KeepsBytes(Services.History.HistorySave save)
        {
            try
            {
                var bytes = File.ReadAllBytes(mainStore.Resolve(save.BackupTargetId, save.BackupName));
                return TextureFiles.KeepsBytes(bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
        var texture = new Services.History.TextureSessionUndoer(id => textures.Sessions.FirstOrDefault(session => session.Id == id), textures.IsClaimed,
            textures.RestoreVersionAsync, textures.UndoReplaceAsync, TextureEditService.CanUndoReplace, KeepsBytes, preview, Services.History.HistoryImport.HashFile);

        var compression = _compression;
        var compressionUndo = new Services.History.CompressionUndoer(compression.RestoreRunAsync, (files, overwrite) => compression.RestoreFilesAsync(files, overwrite),
            compression.RunRefusal);
        var refit = new Services.History.RefitUndoer(compression.RestoreRefitGroupAsync, compression.RefitRefusal);

        // A heels fix goes back as a preview save, with the heels service told around it, from any button.
        var heels = _heels;
        var heelsUndo = new Services.History.HeelsUndoer(preview, () => heels.HistoryUndoBlock, heels.HistoryUndoStarting);
        // Added body parts too, then the on/off options they came with.
        var bodyParts = _bodyParts;
        var bodyPartsUndo = new Services.History.BodyPartsUndoer(preview, () => bodyParts.HistoryUndoBlock, bodyParts.HistoryUndoStarting, bodyParts.UndoTogglesAsync);

        // A Mod Browser row's mod after Penumbra renamed its folder: the one folder in Penumbra's mod folder whose meta.json has its id (none
        // when several do). Read only when the row's own folder is gone, off the framework thread.
        var modsIpc = _penumbra.Ipc;
        string? ModFolderOf(Guid id)
        {
            var mods = framework.RunOnFrameworkThread(() => modsIpc.GetModDirectory()).GetAwaiter().GetResult();
            if (string.IsNullOrEmpty(mods) || !Directory.Exists(mods))
                return null;
            var found = Directory.EnumerateDirectories(mods).Where(folder => Services.PenumbraMods.ModMetadata.ReadModStableIdentifier(folder) == id).Take(2).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        // A single save by its journal, a Save every actor row by its batch. One kept only for its layers has expired.
        var animations = _animations;
        Models.AnimationEditJournal? Journal(Services.History.HistoryEntry entry)
            => animations?.Recovery.FirstOrDefault(journal => !journal.LayersOnly && journal.Id.ToString("N") == entry.Record);
        Guid? Batch(Services.History.HistoryEntry entry)
            => entry.Source == Services.History.HistorySource.AnimationBatch && Guid.TryParseExact(entry.Record, "N", out var batch) ? batch : null;
        // The saves the entry undoes: the batch's, or the one by its journal.
        IReadOnlyList<Models.AnimationEditJournal> Saves(Services.History.HistoryEntry entry)
            => animations is null ? []
                : Batch(entry) is { } batch ? AnimationEditService.BatchJournals(animations.Recovery, batch)
                : Journal(entry) is { } one ? [one] : [];
        var animation = new Services.History.AnimationUndoer(
            new FrameworkThread(framework),
            entry => animations is null ? "Animation editing is unavailable."
                : animations.Busy ? "Another animation job is running."
                : Batch(entry) is { } batch ? (AnimationEditService.BatchJournals(animations.Recovery, batch).Count > 0 ? null : "These saves have already been undone.")
                : Journal(entry) is null ? "This edit record has expired." : null,
            // The Timeline's own refusals for an open clip these saves wrote; the window is read when asked, as it is made before this runs but may go.
            entry => Saves(entry) is { Count: > 0 } saves ? _timelineWindow?.HistoryUndoBlock(saves) : null,
            // The open clips read again once the undo ends; the saves are kept now, as a batch's are gone after the undo. Says whether those clips have
            // settled, and then what layers came back onto them as unsaved edits, which a later step of the same run drops when it reads them again.
            entry =>
            {
                var saves = Saves(entry);
                IReadOnlyList<Ui.Timeline.TimelineWorkspace> carrying = saves.Count > 0 ? _timelineWindow?.HistoryUndoing(saves) ?? [] : [];
                return new Services.History.OpenClipsUndoing(() => _timelineWindow?.HistoryUndoSettled(saves) ?? true,
                    () => _timelineWindow?.HistoryCarried(carrying) is { } drop
                        ? later => Saves(later) is { Count: > 0 } laterSaves ? drop(laterSaves) : null
                        : null);
            },
            (entry, prepare) =>
            {
                if (animations!.Busy)
                    return null;
                var batch = Batch(entry);
                var journal = batch is null ? Journal(entry) ?? throw new InvalidOperationException("This edit record has expired.") : null;
                prepare();
                return batch is { } id ? animations.UndoBatch(id) : animations.Undo(journal!);
            },
            entry => Batch(entry) is { } batch ? AnimationEditService.BatchJournals(animations!.Recovery, batch).Count == 0
                : Journal(entry)?.State is "Undone" or "FilesUndone",
            () => animations?.Status ?? string.Empty);

        var modBrowser = new Services.History.ModBrowserUndoer(_studio.Backups, () => _studio.CacheRoot, _studio.Reloader,
            // The editor and its check belong to the framework thread; the undo may be on another (inline when already there).
            folder => framework.RunOnFrameworkThread(() => _studio.FlushEditorFor(folder)).GetAwaiter().GetResult(),
            folder => framework.RunOnFrameworkThread(() => _studio.RecheckAfterRestore(folder)).GetAwaiter().GetResult(),
            folder => framework.RunOnFrameworkThread(() => _studio.RestoreBlockFor(folder)).GetAwaiter().GetResult(),
            folder => framework.RunOnFrameworkThread(() => _studio.HoldForRestore(folder)).GetAwaiter().GetResult(),
            folder => framework.RunOnFrameworkThread(() => _studio.ReleaseRestoreHold(folder)).GetAwaiter().GetResult(),
            _studio.RedrawPlayer);
        _studio.RedoRow = (row, folder) => Task.Run<IReadOnlyList<string>>(() =>
        {
            var warnings = new List<string>();
            modBrowser.Redo(row, folder, warnings);
            return warnings;
        });

        // A sound library by its folder in Penumbra's mod folder as it is now, read on the framework thread; its backups are the Mod
        // Browser's copies in the cache by content, as the cache folder is now. Refused while the Sound library window saves it (asked on
        // the framework thread, the window is made after this), and that window reads it again after the undo.
        var penumbraIpc = _penumbra.Ipc;
        var reloader = _studio.Reloader;
        string ModBrowserCopies() => Path.Combine(TextureFiles.CacheRootFor(_config.TextureCacheDirectory), Studio.Services.Backups.ModBackupStore.FolderName);
        var soundLibrary = new Services.History.SoundLibraryUndoer(directory =>
        {
            var mods = Studio.StudioServices.Framework.RunOnFrameworkThread(() => penumbraIpc.GetModDirectory()).GetAwaiter().GetResult();
            var root = string.IsNullOrEmpty(mods) || directory.Length == 0 ? null : Path.Combine(mods, directory);
            return root is not null && Directory.Exists(root) ? root : null;
        }, directory =>
        {
            reloader.Reload(directory);
            _soundLibrary?.HistoryUndone(directory);
        }, ModBrowserCopies,
            directory => framework.RunOnFrameworkThread(() => _soundLibrary?.HistoryUndoBlock(directory)).GetAwaiter().GetResult());

        // Where each source keeps its backups: the main store; the animation saves' own store beside their records (another folder until a
        // cache folder is confirmed); a full path for compression and refits; the Mod Browser's copies in the cache by content, the Sound
        // library's and a physics re-save's too (else where their save put them; an into-mod physics save keeps none).
        var mainBackups = _backups;
        var animationBackups = _animations?.RecoveryBackups;
        static bool InStore(ModelBackupStore? store, Services.History.HistoryFile file)
        {
            if (store is null)
                return false;
            _ = store.Resolve(file.BackupTargetId, file.BackupName);
            return true;
        }
        // As the animation undo resolves a backup: its own store, else the main one that saves from before the move kept theirs in.
        bool InAnimationStores(Services.History.HistoryFile file)
        {
            if (animationBackups is null)
                return false;
            try { return InStore(animationBackups, file); }
            catch (FileNotFoundException) { return InStore(mainBackups, file); }
        }
        bool BackupExists(Services.History.HistoryEntry entry, Services.History.HistoryFile file) => entry.Source switch
        {
            Services.History.HistorySource.Animation or Services.History.HistorySource.AnimationBatch => InAnimationStores(file),
            Services.History.HistorySource.Compression or Services.History.HistorySource.Refit => File.Exists(file.BackupPath),
            Services.History.HistorySource.SoundLibrary or Services.History.HistorySource.Physics => file.BackupPath.Length > 0 &&
                (File.Exists(Path.Combine(ModBrowserCopies(), file.BeforeHash)) || File.Exists(file.BackupPath)),
            Services.History.HistorySource.ModBrowser => File.Exists(Path.Combine(ModBrowserCopies(), file.BeforeHash)),
            _ => InStore(mainBackups, file),
        };

        // A physics save into another mod, or a re-save into a builder mod, through the builder's own undo of its edit; refused while the Physics window works (asked on the
        // framework thread, the window is made after this), and that window drops its own Undo for it after.
        var physics = _physics;
        var physicsUndo = new Services.History.PhysicsUndoer(physics.UndoOwnerRefusalAsync, async edit =>
            {
                var warnings = await physics.UndoOwnerFromHistoryAsync(edit).ConfigureAwait(false);
                await framework.RunOnFrameworkThread(() => _physicsWindow?.HistoryUndone(edit)).ConfigureAwait(false);
                return warnings;
            },
            () => framework.RunOnFrameworkThread(() => _physicsWindow?.HistoryUndoBlock).GetAwaiter().GetResult());

        return new Services.History.HistoryUndo(_history,
            Services.History.HistoryUndoers.Build(preview, model, texture, compressionUndo, refit, animation, modBrowser, soundLibrary, physicsUndo, heelsUndo, bodyPartsUndo),
            // A meta.json that says what a Mod Browser change left it saying is no change, though saves rewrote it since.
            path => string.Equals(Path.GetFileName(path), "meta.json", StringComparison.OrdinalIgnoreCase)
                ? _studio.Backups.HashAs(path) ?? string.Empty : Services.History.HistoryImport.HashFile(path),
            BackupExists, ModFolderOf);
    }

    private static bool MigrateCacheConfiguration(Configuration config)
    {
        if (!string.IsNullOrWhiteSpace(config.TextureCacheDirectory))
            return false;

        if (!string.IsNullOrWhiteSpace(config.TextureCacheRoot))
        {
            try
            {
                var legacyRoot = Path.GetFullPath(config.TextureCacheRoot.Trim().Trim('"'));
                var legacyFolder = Path.GetFileName(legacyRoot);
                config.TextureCacheDirectory =
                    (string.Equals(legacyFolder, TextureFiles.CacheFolder, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(legacyFolder, TextureFiles.LegacyCacheFolder, StringComparison.OrdinalIgnoreCase))
                    ? Path.GetDirectoryName(legacyRoot) ?? Path.GetTempPath()
                    : legacyRoot;
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                config.TextureCacheDirectory = Path.GetTempPath();
            }
        }
        else
        {
            config.TextureCacheDirectory = Path.GetTempPath();
        }

        config.TextureCacheRoot = "";
        return true;
    }

    public void Dispose() => Unload(failedLoad: false);

    /// <summary> Ends everything that started; after a <paramref name="failedLoad"/>, whatever the constructor got to. </summary>
    private void Unload(bool failedLoad)
    {
        // Each step runs even when one before it threw. Lambdas, not method groups, so nothing is looked up outside its step.
        // After a failed load the steps of what never started throw, which is no news.
        var steps = new UnloadSteps((error, message) =>
        {
            if (failedLoad && error is NullReferenceException) return;
            _log.Error(error, message);
        }, message => _log.Debug(message));
        steps.Run("save history import", () => _importStop.Cancel());
        // No more requests from Blender and Painter before any of the services they reach goes.
        steps.Run("export server events", () =>
        {
            _exportServer.ImportFailureReceived -= _window.ReportImportFailure;
            _exportServer.ImportReported -= _window.ReportImport;
            _exportServer.ExportLanded -= _tourExportLanded;
        });
        steps.Run("export server", () => _exportServer.Dispose());
        steps.Run("bridge tools", () => _bridgeTools?.Dispose());
        steps.Run("/ie command", () => _commands.RemoveHandler("/ie"));
        steps.Run("/iesettings command", () => _commands.RemoveHandler("/iesettings"));
        steps.Run("draw handlers", () =>
        {
            _host.Draw -= _materialWindows.AddJoining;
            _host.Draw -= _windowSystem.Draw;
            _host.Draw -= _tourHints.Tick;
            _host.Draw -= _tourVanillaOffer.Tick;
            _host.Draw -= _tourOverlay.Draw;
            _host.Draw -= _materialHighlight.Pump;
            _host.Draw -= _studio.Draw;
            _host.Draw -= _setupWindow.DrawFileDialog;
            _host.Draw -= _toolSetup.DrawFileDialog;
            _host.Draw -= _window.DrawFileDialog;
            _host.Draw -= _timelineWindow.DrawFileDialog;
            _host.Draw -= _physicsWindow.DrawFileDialog;
            _host.Draw -= _settingsWindow.DrawFileDialog;
            _host.Draw -= _cacheFolderWindow.DrawFileDialog;
            _host.Draw -= _soundLibrary.DrawFileDialog;
        });
        steps.Run("open UI events", () =>
        {
            _pi.UiBuilder.OpenMainUi -= OpenMainUi;
            _pi.UiBuilder.OpenConfigUi -= _settingsWindow.Open;
        });
        steps.Run("main windows", () =>
        {
            _windowSystem.RemoveWindow(_window);
            _windowSystem.RemoveWindow(_toursWindow);
            _windowSystem.RemoveWindow(_changelogWindow);
            _windowSystem.RemoveWindow(_setupWindow);
            _windowSystem.RemoveWindow(_settingsWindow);
            _windowSystem.RemoveWindow(_cacheFolderWindow);
        });
        steps.Run("Timeline windows", () =>
        {
            _windowSystem.RemoveWindow(_timelineWindow);
            _windowSystem.RemoveWindow(_timelineWindow.Bones);
            _windowSystem.RemoveWindow(_timelineWindow.Poses);
            _windowSystem.RemoveWindow(_timelineWindow.ModPresets);
            _windowSystem.RemoveWindow(_timelineWindow.Overlay);
            _windowSystem.RemoveWindow(_gposeTimelineIcon);
        });
        steps.Run("physics, texture and sound windows", () =>
        {
            _windowSystem.RemoveWindow(_physicsWindow.Overlay);
            _windowSystem.RemoveWindow(_physicsWindow);
            _windowSystem.RemoveWindow(_textureEditor);
            _windowSystem.RemoveWindow(_soundLibrary);
        });
        // Despawns the partners and undoes their links while Penumbra, Glamourer and Customize+ are still there.
        steps.Run("partners", () => _partners.Dispose());
        steps.Run("actor spawner", () => _actorSpawner.Dispose());
        steps.Run("animation recorder", () => _recorder.Dispose());
        // The window first, then the live display (puts the clip's own motion back), playback (puts the
        // GPose actor back), the preview (removes its temporary mod) and the catalog; all of them before
        // Penumbra goes away.
        steps.Run("Timeline", () => _timelineWindow.Dispose());
        // Stops the Sound library window's conversions and link imports, before the sound tools go.
        steps.Run("sound library", () => _soundLibrary.Dispose());
        // Removes the item effect preview, before Penumbra and the sound player go.
        steps.Run("item effects", () => _itemEffects.Dispose());
        // Its preview's temporary mod too.
        steps.Run("model parts", () => _modelParts.Dispose());
        // The partner workspaces' Live, playback and preview, each putting back what it changed.
        steps.Run("partner workspaces", () => _workspaceServices.Dispose());
        steps.Run("live motion display", () => _motionDisplay?.Dispose());
        steps.Run("animation playback", () => _animationPlayback.Dispose());
        steps.Run("sound player", () => _soundPlayer.Dispose());
        steps.Run("sound tools setup", () => _settingsWindow.StopSoundTools());
        steps.Run("sound tools", () => _soundTools.Dispose());
        steps.Run("animation preview", () => _animationPreview.Dispose());
        steps.Run("Timeline catalog", () => _timelineCatalog.Dispose());
        steps.Run("extra cache cleanup", () => _textures.AdditionalCacheCleanup = null);
        steps.Run("game file export", () => _gameExport.Dispose());
        steps.Run("main window events", () => _window.ModelSent -= _tourModelSent);
        steps.Run("main window", () => _window.Dispose());
        // Puts the edited texture back on the character and lets go of its session, before the texture service goes.
        steps.Run("Texture Editor", () => _textureEditor.Dispose());
        steps.Run("build events", () => _studio.Builds.Finished -= _tourBuildFinished);
        // Writes what the open mods and the modpack still have pending.
        steps.Run("Mod Browser", () => _studio.Dispose());
        steps.Run("texture compression", () => _compression.Dispose());
        steps.Run("heels", () => _heels.Dispose());
        steps.Run("body parts", () => _bodyParts.Dispose());
        steps.Run("face asymmetry", () => _faceAsymmetry.Dispose());
        // Removes the physics preview's temporary mod, so it goes before Penumbra.
        steps.Run("physics window", () => _physicsWindow.Dispose());
        // The Material windows leave the window system and their previews' temporary mods go, before Penumbra too.
        steps.Run("material highlight", () => _materialHighlight.Dispose());
        steps.Run("material windows", () => _materialWindows.Dispose());
        steps.Run("material keys", () => _materialKeys.Dispose());
        steps.Run("physics", () => _physics.Dispose());
        steps.Run("head tracking", () => _headTracking.Dispose());
        steps.Run("game files", () => _gameFiles.Dispose());
        steps.Run("texture file events", () => _textures.FileChanged -= _previews.Invalidate);
        steps.Run("previews", () => _previews.Dispose());
        steps.Run("On Screen", () => _onScreen.Dispose());
        steps.Run("animation editing", () => _animations?.Dispose());
        steps.Run("Painter jobs", () => _painterJobs.Dispose());
        steps.Run("texture editing", () => _textures.Dispose());
        steps.Run("export contexts", () => _contexts.Dispose());
        steps.Run("Blender client", () => _blender.Dispose());
        steps.Run("Penumbra", () => _penumbra.Dispose());
        // After everything that adds to it: a save still running can't write over the next load's history.
        steps.Run("save history", () => _history?.Close());
        // A load that failed may not have read the settings, and has changed none worth keeping.
        if (!failedLoad)
            steps.Run("settings", SaveConfiguration);
        // Last, after every draw handler and window is gone.
        steps.Run("LinkUi host", () => _host.Dispose());
    }
}
