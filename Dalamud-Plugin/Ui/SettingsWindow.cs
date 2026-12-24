using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui;

/// <summary>Dedicated Dalamud configuration surface; kept separate from model selection.</summary>
public sealed class SettingsWindow : LinkUi.ToolWindow
{
    private enum SettingsTab { General, Editors, Cache, Interface, Advanced }

    // Most important first: who new mods are by, the editors files are handed to, where the files live, display toggles, then ports.
    private static readonly (SettingsTab Tab, string Label)[] Tabs =
    [
        (SettingsTab.General, "General"),
        (SettingsTab.Editors, "Editors"),
        (SettingsTab.Cache, "Cache"),
        (SettingsTab.Interface, "Interface"),
        (SettingsTab.Advanced, "Advanced"),
    ];

    private static readonly string[] TabLabels = [.. Tabs.Select(t => t.Label)];

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly Action _restartExportListener;
    private readonly IPluginLog _log;
    private readonly Action _requestCacheSynchronization;
    private readonly Action _openSetup;
    private readonly ToolSetupViews _tools;
    private readonly string _cacheStartupError;
    private readonly Action _openCacheFolder;
    private readonly Func<string> _cacheMoveReport;
    private string? _cacheTemporaryFor;
    private bool _cacheTemporary;
    private (string For, string Root, string? Error)? _cacheRootShown;
    private (string For, string Root, string? Error)? _pendingRootShown;
    private AnimationEditService? _animations;
    private string? _animationError;
    private DateTime? _savedSkeletonLibrary;
    private DateTime? _savedFaceLibraries;
    private int? _pendingBlenderPort;
    private int? _pendingListenPort;
    private Func<string?>? _listenerProblem;
    private SettingsTab _tab;
    private readonly FileDialogManager _fileDialog = new();
    private Services.Audio.MediaTools? _soundTools;
    private Task? _soundToolsTask;
    private CancellationTokenSource? _soundToolsCancel;
    private volatile string? _soundToolsProgress;
    private string? _soundToolsMessage;
    private bool _soundToolsFailed;
    private Action<string>? _openSoundLibrary;
    // Copy report: the text being gathered, then what it came to.
    private Func<Task<string>>? _report;
    private Task<string>? _reportTask;
    private string _reportNote = "";
    // The sound and effect libraries section: Penumbra's mods, the registered ones' files, and a mod being added (its files read on a worker).
    private sealed record LibraryRead(ImmutableArray<(string Directory, string Name, string Root)> Mods, Dictionary<string, ImmutableDictionary<string, string>> Files);
    private Task<LibraryRead>? _libraryTask;
    private bool _libraryRequested;
    private bool _libraryLoaded;
    private ImmutableArray<(string Directory, string Name, string Root)> _libraryMods = [];
    private readonly Dictionary<string, ImmutableDictionary<string, string>> _libraryFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Sounds, bool Effects, string Text)> _libraryCounts = new(StringComparer.OrdinalIgnoreCase);
    private (string Directory, string Name, InstantEditLibrary? Expressions, Task<ImmutableDictionary<string, string>> Files)? _libraryAdding;
    private string? _libraryError;
    private string _libraryFilter = "";
    // Set on Penumbra's thread when a mod was added, deleted or moved: the list is read again.
    private volatile bool _modsChanged;
    // The expression libraries Instant Edit made (read on a worker), a new library's name while it is typed, and its check once per name.
    private Task<ImmutableArray<InstantEditLibrary>>? _expressionTask;
    private ImmutableArray<InstantEditLibrary>? _expressionLibraries;
    private string? _expressionNewName;
    private bool _expressionFocus;
    private readonly Dictionary<string, string?> _expressionChecks = new(StringComparer.Ordinal);

    internal SettingsWindow(Configuration config, Action saveConfig, Action restartExportListener, IPluginLog log,
        Action requestCacheSynchronization, Action openSetup, ToolSetupViews tools, Action openCacheFolder, Func<string> cacheMoveReport,
        string cacheStartupError = "")
        : base("XIV Instant Edit Settings##Settings")
    {
        _openCacheFolder = openCacheFolder;
        _cacheMoveReport = cacheMoveReport;
        _config = config;
        _saveConfig = saveConfig;
        _restartExportListener = restartExportListener;
        _log = log;
        _requestCacheSynchronization = requestCacheSynchronization;
        _openSetup = openSetup;
        _tools = tools;
        _cacheStartupError = cacheStartupError;
        // A cache that failed to open blocks most features, so Settings opens where it is fixed.
        _tab = cacheStartupError.Length > 0 ? SettingsTab.Cache : SettingsTab.General;

        Size = new Vector2(640, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 380),
            MaximumSize = new Vector2(1000, 900),
        };
        AllowPinning = true;
        AllowBackgroundBlur = true;
        RespectCloseHotkey = true;
    }

    public void Open() => IsOpen = true;

    internal void AttachAnimations(AnimationEditService? service, string? error)
    {
        _animations = service;
        _animationError = error;
    }

    internal void AttachSoundTools(Services.Audio.MediaTools tools) => _soundTools = tools;

    /// <summary>Why the listener isn't running, or null, for below its port.</summary>
    internal void AttachListener(Func<string?> problem) => _listenerProblem = problem;

    /// <summary>What Copy report copies, gathered off this thread.</summary>
    internal void AttachReport(Func<Task<string>> report) => _report = report;

    /// <summary>What a library row's Edit button opens: the Sound library window on that library's mod directory.</summary>
    internal void AttachSoundLibrary(Action<string> open) => _openSoundLibrary = open;

    /// <summary>Penumbra added, deleted or moved a mod (on its thread): the library list is read again on the next draw.</summary>
    internal void ModsChanged() => _modsChanged = true;

    /// <summary> Stops a sound tools download or update started here (the plugin unloads). </summary>
    internal void StopSoundTools() => _soundToolsCancel?.Cancel();

    // Before the library is loaded this session, Settings shows when the saved one was built.
    public override void OnOpen()
    {
        _savedSkeletonLibrary = _animations?.SavedSkeletonLibraryUtc();
        _savedFaceLibraries = _animations?.FaceLibraries.SavedUtc();
        _tools.Refresh();
        _libraryRequested = false;
        _expressionNewName = null;
        _reportNote = "";
        if (_soundTools is { } sound && _soundToolsTask is not { IsCompleted: false })
            _ = sound.RefreshAsync(CancellationToken.None).ContinueWith(t => _log.Debug(t.Exception!, "Could not read the sound tools' version."),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    protected override void DrawContent()
    {
        ImGui.TextColored(Theme.Accent, "XIV INSTANT EDIT SETTINGS");
        ImGui.TextColored(Theme.Muted, "Changes are saved as you make them.");
        ImGui.Spacing();
        if (DrawTabs())
            return;
        ImGui.Separator();
        ImGui.Spacing();

        using var body = ImRaii.Child("##settings-tab", Vector2.Zero, false);
        if (!body.Success)
            return;
        switch (_tab)
        {
            case SettingsTab.Cache: DrawCacheTab(); break;
            case SettingsTab.Interface: DrawInterfaceTab(); break;
            case SettingsTab.Editors: DrawEditorsTab(); break;
            case SettingsTab.Advanced: DrawAdvancedTab(); break;
            default: DrawGeneralTab(); break;
        }
    }

    /// <summary> The tab row, with the setup wizard's button at its right edge. Returns true when the wizard was opened instead. </summary>
    private bool DrawTabs()
    {
        var tab = 0;
        for (var i = 0; i < Tabs.Length; i++)
            if (Tabs[i].Tab == _tab)
                tab = i;
        if (Lu.TabStrip("##settings-tabs", TabLabels, ref tab))
            _tab = Tabs[tab].Tab;

        const string setup = "Run setup again";
        ImGui.SameLine();
        var start = ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(setup).X - ImGui.GetStyle().FramePadding.X * 2;
        if (start > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(start);
        var open = ImGui.Button(setup);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Review the cache, Blender, texture editor and Substance Painter setup.");
        if (!open)
            return false;
        IsOpen = false;
        _openSetup();
        return true;
    }

    // ---- General ---------------------------------------------------------------------------

    private void DrawGeneralTab()
    {
        Lu.SectionHeader("New mods");
        Lu.HintWrapped("Added to every new mod Instant Edit creates.");
        ImGui.Spacing();
        var author = _config.Studio.ModAuthor;
        ImGui.SetNextItemWidth(Theme.Scaled(320));
        if (ImGui.InputTextWithHint("Author##new-mod-author", "XIV Instant Edit", ref author, 128))
        {
            _config.Studio.ModAuthor = author;
            Save();
        }
        Lu.Hint("Also used in the Mod Browser's build window.");

        if (_report is null)
            return;
        Divider();
        Lu.SectionHeader("Help");
        Lu.HintWrapped("Copies versions, settings and recent errors to paste into a bug report. Folders and your name are left out.");
        ImGui.Spacing();
        if (_reportTask is { IsCompleted: true } done)
        {
            _reportTask = null;
            if (done.IsCompletedSuccessfully)
                ImGui.SetClipboardText(done.Result);
            else
                _log.Warning(done.Exception!, "Could not make the report.");
            _reportNote = done.IsCompletedSuccessfully ? "Copied." : "Could not make the report.";
        }
        using (ImRaii.Disabled(_reportTask != null))
            if (ImGui.Button("Copy report"))
            {
                _reportNote = "";
                _reportTask = _report();
            }
        if (_reportNote.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Muted, _reportNote);
        }
    }

    // ---- Editors ---------------------------------------------------------------------------

    private void DrawEditorsTab()
    {
        Lu.SectionHeader("Blender", "model editing");
        Lu.HintWrapped("Needs Blender with the XIV Instant Edit add-on. Quick Export saves back to the original Penumbra mod.");
        ImGui.Spacing();
        _tools.DrawBlender();

        Divider();
        Lu.SectionHeader("Magic Fit", "optional");
        Lu.HintWrapped("Weight transfer, body fit and resizing in Blender.");
        ImGui.Spacing();
        _tools.DrawMagicFit();

        Divider();
        Lu.SectionHeader("Texture editor", "texture editing");
        Lu.HintWrapped("Open a texture in your editor and save it to update the game.");
        ImGui.Spacing();
        _tools.DrawTextureEditors(_config.TextureEditorPath, path => { _config.TextureEditorPath = path; Save(); });

        Divider();
        Lu.SectionHeader("Substance Painter", "optional");
        _tools.DrawPainter(advanced: true);

        if (_soundTools is not { } sound)
            return;
        Divider();
        Lu.SectionHeader("Sound tools", "sounds from links");
        Lu.HintWrapped("yt-dlp and ffmpeg turn YouTube links and audio or video files into game sounds.");
        ImGui.Spacing();
        DrawSoundTools(sound);
    }

    /// <summary> Whether the sound tools are installed, with Download, Update and Remove, and links to both projects. </summary>
    private void DrawSoundTools(Services.Audio.MediaTools sound)
    {
        if (_soundToolsTask is { IsCompleted: true } done)
        {
            _soundToolsTask = null;
            _soundToolsCancel?.Dispose();
            _soundToolsCancel = null;
            _soundToolsFailed = done.IsFaulted;
            _soundToolsMessage = done.IsCanceled || done.Exception?.InnerException is OperationCanceledException ? null
                : done.Exception is { } error ? Timeline.TimelineSession.ErrorText(error) : _soundToolsMessage;
            _ = sound.RefreshAsync(CancellationToken.None).ContinueWith(t => _log.Debug(t.Exception!, "Could not read the sound tools' version."),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        var running = _soundToolsTask != null;
        var status = sound.Status;
        if (running)
            Lu.StatusDot("Sound tools", Theme.Offline, _soundToolsProgress ?? "working");
        else if (status.Installed)
            Lu.StatusDot("Sound tools", Theme.Online, status.YtDlpVersion is { } version ? $"installed, yt-dlp {version}" : "installed");
        else
        {
            Lu.StatusDot("Sound tools", Theme.Offline, "not installed");
            Lu.HintWrapped("Needed for links and files other than .wav, .ogg and .scd.");
        }

        if (running)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.Button("Cancel##sound-tools"))
                _soundToolsCancel?.Cancel();
        }
        else if (!status.Installed)
        {
            if (ImGui.Button("Download##sound-tools"))
                StartSoundTools(token => sound.InstallAsync(new SoundToolsProgress(this), token), "Installed.");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("About 230 MB from GitHub.");
        }
        else
        {
            if (ImGui.Button("Update##sound-tools"))
                StartSoundTools(sound.UpdateYtDlpAsync, "yt-dlp is up to date.", "updating yt-dlp");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Downloads the latest yt-dlp. It also updates once a week.");
            ImGui.SameLine();
            using (ImRaii.Disabled(sound.Busy))
            {
                if (ImGui.Button("Remove##sound-tools"))
                {
                    try
                    {
                        sound.Remove();
                        _soundToolsFailed = false;
                        _soundToolsMessage = "Removed.";
                    }
                    catch (IOException e)
                    {
                        _soundToolsFailed = true;
                        _soundToolsMessage = e.Message;
                    }
                }
            }
        }
        if (_soundToolsMessage != null)
            ImGui.TextColored(_soundToolsFailed ? Theme.Warning : Theme.Muted, _soundToolsMessage);

        ImGui.TextColored(Theme.Hint, "Projects:");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton("yt-dlp##sound-tools-link"))
            Dalamud.Utility.Util.OpenLink("https://github.com/yt-dlp/yt-dlp");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton("ffmpeg (GPL)##sound-tools-link"))
            Dalamud.Utility.Util.OpenLink("https://github.com/yt-dlp/FFmpeg-Builds");
    }

    private void StartSoundTools(Func<CancellationToken, Task> work, string doneMessage, string? phase = null)
    {
        _soundToolsMessage = null;
        _soundToolsFailed = false;
        _soundToolsProgress = phase;
        _soundToolsCancel = new CancellationTokenSource();
        var token = _soundToolsCancel.Token;
        _soundToolsTask = Task.Run(async () =>
        {
            await work(token).ConfigureAwait(false);
            _soundToolsMessage = doneMessage;
        }, token);
    }

    private sealed class SoundToolsProgress(SettingsWindow window) : IProgress<Services.Audio.MediaToolsProgress>
    {
        public void Report(Services.Audio.MediaToolsProgress value) =>
            window._soundToolsProgress = value.Fraction is { } done
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"downloading {value.File} {done * 100:0}%")
                : $"downloading {value.File}";
    }

    // ---- Cache -----------------------------------------------------------------------------

    private void DrawCacheTab()
    {
        if (_cacheStartupError.Length > 0)
        {
            Lu.Banner("##settings-cache-error", LinkUi.Severity.Error,
                $"Could not open the cache at startup: {_cacheStartupError} Choose " +
                "another cache folder or empty this one, then reload Instant Edit.");
            ImGui.Spacing();
        }

        var moveReport = _cacheMoveReport();
        if (moveReport.Length > 0)
        {
            Lu.Banner("##settings-cache-move", LinkUi.Severity.Warning, moveReport);
            ImGui.Spacing();
        }

        Lu.SectionHeader("Cache folder");
        Lu.HintWrapped("Stores backups, models and working texture files.");
        ImGui.Spacing();
        if (CacheIsTemporary())
        {
            Lu.Banner("##settings-cache-temp", LinkUi.Severity.Warning, "The cache is in a temporary folder, where backups can be lost.");
            ImGui.Spacing();
        }
        // The folder changes only through the Cache folder window, which moves it when Instant Edit next starts.
        var (cacheRoot, cacheError) = CacheRootText(ref _cacheRootShown, _config.TextureCacheDirectory);
        if (cacheError is null)
            ImGui.TextWrapped(cacheRoot);
        else
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Error, $"Invalid cache folder: {cacheError}");
        }
        if (ImGui.Button("Change"))
            _openCacheFolder();
        if (_config.PendingCacheDirectory.Length > 0)
        {
            var (pendingRoot, pendingError) = CacheRootText(ref _pendingRootShown, _config.PendingCacheDirectory);
            Lu.HintWrapped($"Moves to {(pendingError is null ? pendingRoot : _config.PendingCacheDirectory)} when Instant Edit reloads.");
        }
        ImGui.Spacing();
        var automaticCleanup = _config.AutomaticCacheCleanup;
        if (Toggle("Automatic cache cleanup", ref automaticCleanup,
                "Removes old cache files. Active sessions and unsaved edits are kept."))
        {
            _config.AutomaticCacheCleanup = automaticCleanup;
            Save();
            SynchronizeCache();
        }
        // Model backups, export links and animation edits expire even with the cleanup off, so the days stay settable.
        var cleanupDays = _config.CacheRetentionDays;
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        if (ImGui.SliderInt("Keep for##cache-cleanup-days", ref cleanupDays, Configuration.MinCacheCleanupDays,
                Configuration.MaxCacheCleanupDays, "%d days", ImGuiSliderFlags.AlwaysClamp))
            _config.CacheCleanupDays = Math.Clamp(cleanupDays, Configuration.MinCacheCleanupDays, Configuration.MaxCacheCleanupDays);
        // Saved once the slider is let go, not for every day dragged past.
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            Save();
            // Blender sweeps the shared backups folder too, with these days.
            SynchronizeCache();
        }
        Lu.HintWrapped("How long backups, Game Files exports and Timeline Undo edits are kept. A saved animation's layers stay while its file is unchanged.");

        Divider();
        Lu.SectionHeader("Your mods", "animations");
        DrawReadInstalledMods();

        Divider();
        Lu.SectionHeader("Skeleton library", "animations");
        DrawSkeletonLibrary();

        Divider();
        Lu.SectionHeader("Expression sets", "animations");
        DrawFaceLibraries();

        Divider();
        Lu.SectionHeader("Libraries", "animations");
        DrawLibraries();
    }

    /// <summary>Whether the skeleton library and the expression set list may be built from the installed mods (off by default).</summary>
    private void DrawReadInstalledMods()
    {
        Lu.HintWrapped("The Timeline can scan your installed Penumbra mods for skeletons and expression sets.");
        ImGui.Spacing();
        var read = _config.ReadInstalledMods;
        if (Toggle("Read my installed mods", ref read, "Builds the two lists below and saves them in the cache folder."))
        {
            _config.ReadInstalledMods = read;
            Save();
            if (read)
                _animations?.StartModLibraries();
        }
    }

    private const string TurnOnToRebuild = " Turn on Read my installed mods to rebuild it.";

    /// <summary>The expression sets the installed mods add, which the Timeline's face pickers offer when the mod is on.</summary>
    private void DrawFaceLibraries()
    {
        Lu.HintWrapped("Face pickers in the Timeline also list expression sets from your enabled mods.");
        ImGui.Spacing();
        if (_animations is not { } service)
        {
            Lu.Hint(_animationError ?? "Animation features are unavailable.");
            return;
        }
        var status = service.FaceLibraries.Status;
        var read = _config.ReadInstalledMods;
        const string off = "Off. Face pickers show the game's expressions only.";
        if (read)
        {
            using (ImRaii.Disabled(status.State is FaceLibraryState.Loading or FaceLibraryState.Building))
            {
                if (ImGui.Button("Rebuild expression sets"))
                    service.RebuildFaceLibraries();
            }
            ImGui.SameLine();
            Lu.Hint("Use after installing, updating or removing expression mods.");
        }
        switch (status.State)
        {
            case FaceLibraryState.Off:
                Lu.HintWrapped(off);
                break;
            case FaceLibraryState.NotLoaded:
                Lu.HintWrapped(_savedFaceLibraries is { } saved
                    ? $"Saved {saved.ToLocalTime():g}. Loads when you first open a face picker."
                    : read ? "Not built yet. Builds when you first open a face picker, or click Rebuild expression sets." : off);
                break;
            case FaceLibraryState.Loading or FaceLibraryState.Building:
                Lu.HintWrapped(TimelineWindowViews.FaceLibraryNote(status) ?? "");
                break;
            case FaceLibraryState.Ready:
                Lu.HintWrapped(TimelineWindowViews.FaceLibrarySummary(status) + (read ? "" : TurnOnToRebuild));
                if (read && (status.Missing > 0 || status.Changed > 0))
                    Lu.Banner("##face-libraries-stale", LinkUi.Severity.Warning,
                        $"{Sets(status.Missing)} removed and {Sets(status.Changed)} changed since the last build. Rebuild to update.");
                if (status.Error is { } saveError)
                    Lu.Banner("##face-libraries-save", LinkUi.Severity.Warning, saveError);
                break;
            case FaceLibraryState.Failed:
                Lu.Banner("##face-libraries-failed", LinkUi.Severity.Error, $"The last build failed: {status.Error}" +
                    (status.Libraries > 0 ? " The previous list is still in use." : ""));
                break;
        }

        static string Sets(int count) => count == 1 ? "1 set" : $"{count} sets";
    }

    /// <summary>
    /// The mods the Timeline's pickers list the files of, each with Sounds, Effects, Expressions (the one library faces from several
    /// sets are copied into) and Remove; Add a mod below, which also makes a new expression library.
    /// </summary>
    private void DrawLibraries()
    {
        Lu.HintWrapped("Timeline pickers list files from these mods. When saving expressions to a library, copied faces go into the mod ticked for Expressions.");
        ImGui.Spacing();
        if (_animations is not { } service)
        {
            Lu.Hint(_animationError ?? "Animation features are unavailable.");
            return;
        }
        if (!_libraryRequested || _modsChanged && _libraryTask == null && _expressionTask == null)
        {
            _libraryRequested = true;
            _modsChanged = false;
            ReadLibraries(service);
            if (_expressionTask is not { IsCompleted: false })
                _expressionTask = service.InstantEditLibrariesAsync();
        }
        PollLibraries();
        PollExpressionLibraries();

        var expression = _config.ExpressionLibrary;
        var made = _expressionLibraries ?? [];
        var auto = made.FirstOrDefault(library => library.Marker.Automatic);
        var libraries = TimelineLibraries.WithExpressionLibrary(_config.SoundEffectLibraries, expression);
        if (libraries.Count == 0 && _expressionNewName == null)
            Lu.Hint("No libraries yet.");
        var remove = -1;
        (int Index, bool Tick, InstantEditLibrary? Library)? expressionClick = null;
        var style = ImGui.GetStyle();
        var button = ImGui.GetFrameHeight();
        for (var index = 0; index < libraries.Count; index++)
        {
            var setting = libraries[index];
            using var id = ImRaii.PushId(index);
            var live = _libraryLoaded ? _libraryMods.FirstOrDefault(mod => string.Equals(mod.Directory, setting.ModDirectory, StringComparison.OrdinalIgnoreCase)) : default;
            var installed = !_libraryLoaded || live.Directory != null;
            var library = made.FirstOrDefault(other => string.Equals(other.ModDirectory, setting.ModDirectory, StringComparison.OrdinalIgnoreCase));
            var ticked = TimelineLibraries.ExpressionTicked(expression, setting.ModDirectory, auto?.ModDirectory);
            // A new library no save has made yet: only its name, with Expressions ticked.
            var waiting = ticked && expression.New && !installed && library == null;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(TimelineLibraries.DisplayName(live.Name, setting.Name, setting.ModDirectory));
            ImGui.SameLine(Theme.Scaled(200));
            if (waiting)
            {
                using (ImRaii.Disabled())
                {
                    var off = false;
                    Lu.Checkbox("Sounds##library-sounds", ref off);
                    ImGui.SameLine();
                    Lu.Checkbox("Effects##library-effects", ref off);
                }
                ImGui.SameLine();
                var on = true;
                if (Lu.Checkbox("Expressions##library-expressions", ref on))
                    expressionClick = (index, false, null);
            }
            else if (!installed)
                ImGui.TextColored(Theme.Warning, "Not installed");
            else
            {
                var sounds = setting.Sounds;
                var effects = setting.Effects;
                var changed = Lu.Checkbox("Sounds##library-sounds", ref sounds);
                ImGui.SameLine();
                changed |= Lu.Checkbox("Effects##library-effects", ref effects);
                if (changed)
                {
                    var next = new TimelineLibrarySetting { ModDirectory = setting.ModDirectory, Name = setting.Name, Sounds = sounds, Effects = effects };
                    _config.SoundEffectLibraries = [.. libraries.Select((other, at) => at == index ? next : other)];
                    Save();
                }
                ImGui.SameLine();
                var on = ticked;
                using (ImRaii.Disabled(library == null && !ticked))
                {
                    if (Lu.Checkbox("Expressions##library-expressions", ref on))
                        expressionClick = (index, on, library);
                }
                if (library == null && !ticked && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip("Only available for expression libraries created by Instant Edit.");
                ImGui.SameLine();
                ImGui.TextColored(Theme.Muted, library != null && !setting.Sounds && !setting.Effects ? $"Plays as {library.Marker.Pack}" : LibraryCount(setting));
            }
            // A library with Sounds ticked opens in the Sound library window.
            if (_openSoundLibrary != null && setting.Sounds && _libraryLoaded && live.Directory != null)
            {
                var edit = ImGui.CalcTextSize("Edit").X + style.FramePadding.X * 2;
                ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - button - edit - style.ItemSpacing.X * 2);
                if (ImGui.Button("Edit##library-edit"))
                    _openSoundLibrary(setting.ModDirectory);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Add, edit or remove sounds in this library.");
            }
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - button - style.ItemSpacing.X);
            if (Lu.GhostIconButton("##library-remove", FontAwesomeIcon.Trash, "Remove from list", size: new Vector2(button)))
                remove = index;
            // The ticked library saves can't use as it is: a new one's name (or what is wrong with it), on a line of its own under the ticks.
            if (ticked && library == null && (waiting || installed) && _expressionLibraries != null)
            {
                ImGui.SetCursorPosX(Theme.Scaled(200));
                if (!expression.New)
                    ImGui.TextColored(Theme.Warning, "Not an expression library created by Instant Edit.");
                else
                    DrawNewLibraryNote(service, setting.ModDirectory, made);
            }
        }
        if (remove >= 0)
        {
            var directory = libraries[remove].ModDirectory;
            _config.SoundEffectLibraries = [.. libraries.Where((_, at) => at != remove)];
            _config.ExpressionLibrary = TimelineLibraries.WithoutExpressionRow(expression, directory);
            Save();
        }
        else if (expressionClick is { } click)
        {
            var row = libraries[click.Index];
            ChooseExpressionLibrary(libraries, click is { Tick: true, Library: { } chosen }
                ? TimelineLibraries.ExpressionChosen(chosen.ModDirectory, chosen.Marker.Name, chosen.Marker.Automatic)
                : TimelineLibraries.WithoutExpressionRow(expression, row.ModDirectory));
        }

        if (_expressionNewName != null)
            DrawNewLibraryName(service, made);
        if (expression.ModDirectory.Length == 0 && _expressionLibraries != null && _expressionNewName == null &&
            !libraries.Any(row => string.Equals(row.ModDirectory, auto?.ModDirectory, StringComparison.OrdinalIgnoreCase)))
            Lu.HintWrapped(auto != null ? $"Faces from multiple sets are saved to {auto.Marker.Name}."
                : $"Faces from multiple sets are saved to {FaceLibraryMod.AutoLibraryName}, created on the next save that mixes sets.");

        ImGui.Spacing();
        DrawLibraryAdd();
        if (_libraryTask != null || _libraryAdding != null || _expressionTask != null)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            Lu.Hint(_libraryAdding != null ? "Reading the mod" : "Reading the mod list");
        }
        if (_libraryError != null)
            ImGui.TextColored(Theme.Warning, _libraryError);
    }

    /// <summary>Takes in the expression libraries Instant Edit made once they are read.</summary>
    private void PollExpressionLibraries()
    {
        if (_expressionTask is not { IsCompleted: true } read)
            return;
        _expressionTask = null;
        if (!read.IsCompletedSuccessfully)
            _log.Debug(read.Exception!, "Could not read the expression libraries.");
        _expressionLibraries = read.IsCompletedSuccessfully ? read.Result : [];
        _expressionChecks.Clear();
    }

    /// <summary>Makes <paramref name="next"/> the expression library, with <paramref name="rows"/> as the list (a new library not made yet leaves it when another is chosen).</summary>
    private void ChooseExpressionLibrary(IReadOnlyList<TimelineLibrarySetting> rows, ExpressionLibrarySetting next)
    {
        var made = _expressionLibraries ?? [];
        _config.SoundEffectLibraries = [.. TimelineLibraries.ExpressionMoved(rows, _config.ExpressionLibrary, next,
            directory => made.Any(library => string.Equals(library.ModDirectory, directory, StringComparison.OrdinalIgnoreCase)))];
        _config.ExpressionLibrary = next;
        Save();
    }

    /// <summary>Why a new expression library can't be named <paramref name="name"/>, or null; checked once per name until the lists are read again.</summary>
    private string? NewLibraryProblem(AnimationEditService service, string name, ImmutableArray<InstantEditLibrary> made)
    {
        if (!_expressionChecks.TryGetValue(name, out var problem))
            _expressionChecks[name] = problem = _libraryMods.Any(mod => string.Equals(mod.Directory, name, StringComparison.OrdinalIgnoreCase))
                ? "Another mod has that folder name." : service.NewLibraryProblem(name, made);
        return problem;
    }

    /// <summary>A new library's note on its row: what is wrong with its name, or when it is made and the pack it plays as.</summary>
    private void DrawNewLibraryNote(AnimationEditService service, string name, ImmutableArray<InstantEditLibrary> made)
    {
        if (NewLibraryProblem(service, name, made) is { } problem)
            ImGui.TextColored(Theme.Warning, problem);
        else
            ImGui.TextColored(Theme.Muted, $"Created on the next save that mixes sets. Plays as {FaceLibraryMod.PackName(name)}.");
    }

    /// <summary>The name field New expression library opens; the name is taken once the field is let go, and an empty one closes it.</summary>
    private void DrawNewLibraryName(AnimationEditService service, ImmutableArray<InstantEditLibrary> made)
    {
        ImGui.SetNextItemWidth(Theme.Scaled(190));
        if (_expressionFocus)
        {
            ImGui.SetKeyboardFocusHere();
            _expressionFocus = false;
        }
        var name = _expressionNewName ?? "";
        if (ImGui.InputTextWithHint("##expression-library-name", "Library name", ref name, 64))
            _expressionNewName = PathRules.PlainDashes(name);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Name for the new expression library.");
        var done = ImGui.IsItemDeactivated();
        ImGui.SameLine(0, Theme.Gap);
        var typed = (_expressionNewName ?? "").Trim();
        if (typed.Length == 0)
            Lu.Hint("Enter a name for the new library.");
        else if (made.Any(library => SameLibrary(library, typed)))
            Lu.Hint("Adds this existing library.");
        else if (NewLibraryProblem(service, typed, made) is { } problem)
            ImGui.TextColored(Theme.Warning, problem);
        else
            Lu.Hint($"Plays as {FaceLibraryMod.PackName(typed)}.");
        if (done)
            StoreNewExpressionLibrary(service, made);
    }

    private static bool SameLibrary(InstantEditLibrary library, string name) =>
        string.Equals(library.ModDirectory, name, StringComparison.OrdinalIgnoreCase) || string.Equals(library.Marker.Name, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the typed new library name: an installed library's name adds and ticks that library; an empty one closes the field;
    /// a refused one keeps it open, so saves keep the library they had.
    /// </summary>
    private void StoreNewExpressionLibrary(AnimationEditService service, ImmutableArray<InstantEditLibrary> made)
    {
        var name = (_expressionNewName ?? "").Trim();
        if (name.Length == 0)
        {
            _expressionNewName = null;
            return;
        }
        var rows = TimelineLibraries.WithExpressionLibrary(_config.SoundEffectLibraries, _config.ExpressionLibrary);
        if (made.FirstOrDefault(library => SameLibrary(library, name)) is { } existing)
        {
            _expressionNewName = null;
            ChooseExpressionLibrary(TimelineLibraries.Added(rows, existing.ModDirectory, existing.Marker.Name, ImmutableDictionary<string, string>.Empty, true),
                TimelineLibraries.ExpressionChosen(existing.ModDirectory, existing.Marker.Name, existing.Marker.Automatic));
        }
        else if (NewLibraryProblem(service, name, made) == null)
        {
            _expressionNewName = null;
            ChooseExpressionLibrary(TimelineLibraries.Added(rows, name, name, ImmutableDictionary<string, string>.Empty, true),
                new ExpressionLibrarySetting { ModDirectory = name, Name = name, New = true });
        }
    }

    /// <summary>"84 sounds, 40 effects" for a registered mod, worked out again only when its ticks or files change.</summary>
    private string LibraryCount(TimelineLibrarySetting setting)
    {
        if (!_libraryFiles.TryGetValue(setting.ModDirectory, out var files))
            return _libraryTask != null || _libraryAdding != null ? "" : "No sounds or effects";
        if (!_libraryCounts.TryGetValue(setting.ModDirectory, out var cached) || cached.Sounds != setting.Sounds || cached.Effects != setting.Effects)
            _libraryCounts[setting.ModDirectory] = cached = (setting.Sounds, setting.Effects, TimelineLibraries.CountText(setting, files));
        return cached.Text;
    }

    /// <summary>
    /// The Add a mod combo: New expression library, then Penumbra's mods with a search, the TimelinePickers.DrawModChoice pattern.
    /// A mod already on the list shows "(added)".
    /// </summary>
    private void DrawLibraryAdd()
    {
        var libraries = TimelineLibraries.WithExpressionLibrary(_config.SoundEffectLibraries, _config.ExpressionLibrary);
        ImGui.SetNextItemWidth(Theme.Scaled(320));
        using var combo = ImRaii.Combo("Add a mod##library-add", "Choose a mod");
        if (!combo.Success)
        {
            // Wheel-stepping would add mods without a click, so the steps are read and dropped; the wheel stays with the combo while it is hovered.
            _ = LinkUi.ComboWheel.Steps();
            return;
        }
        if (ImGui.Selectable("New expression library", false, _expressionNewName != null ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
        {
            _expressionNewName = "";
            _expressionFocus = true;
        }
        ImGui.Separator();
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##library-mod-filter", "Search mods", ref _libraryFilter, 128);
        var filter = _libraryFilter.Trim();
        var shown = filter.Length == 0 ? _libraryMods : [.. _libraryMods.Where(mod => mod.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                                                                     mod.Directory.Contains(filter, StringComparison.OrdinalIgnoreCase))];
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(shown.Length, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    var mod = shown[index];
                    using var id = ImRaii.PushId(index);
                    var added = libraries.Any(setting => string.Equals(setting.ModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase));
                    if (ImGui.Selectable(added ? $"{mod.Name} (added)" : mod.Name, false, added || _libraryAdding != null ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
                    {
                        _libraryError = null;
                        var root = mod.Root;
                        var expressions = _expressionLibraries?.FirstOrDefault(library => string.Equals(library.ModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase));
                        _libraryAdding = (mod.Directory, mod.Name, expressions, Task.Run(() => TimelineCatalogBuilder.ModFiles(root)));
                    }
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }

    /// <summary>Penumbra's mod list, then each registered mod's files, read on a worker so the window never waits on the disk.</summary>
    private void ReadLibraries(AnimationEditService service)
    {
        if (_libraryTask is { IsCompleted: false })
            return;
        var registered = _config.SoundEffectLibraries.Select(setting => setting.ModDirectory).ToArray();
        var asked = service.InstalledModsAsync();
        _libraryTask = Task.Run(async () =>
        {
            var mods = await asked.ConfigureAwait(false);
            var files = new Dictionary<string, ImmutableDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in mods)
            {
                if (!registered.Contains(mod.Directory, StringComparer.OrdinalIgnoreCase))
                    continue;
                try { files[mod.Directory] = TimelineCatalogBuilder.ModFiles(mod.Root); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Debug(e, $"Could not read the files of {mod.Directory}."); }
            }
            return new LibraryRead(mods, files);
        });
    }

    /// <summary>Takes in the mod list and files once they are read, and registers the mod being added once its files are in.</summary>
    private void PollLibraries()
    {
        if (_libraryTask is { IsCompleted: true } read)
        {
            _libraryTask = null;
            if (read.IsCompletedSuccessfully)
            {
                _libraryMods = read.Result.Mods;
                foreach (var (directory, files) in read.Result.Files)
                    _libraryFiles[directory] = files;
                // The files were read again: so are their counts.
                _libraryCounts.Clear();
                _expressionChecks.Clear();
                _libraryLoaded = true;
                _libraryError = null;
            }
            else
                _libraryError = $"Could not read the mod list. {Timeline.TimelineSession.ErrorText(read.Exception)}";
        }
        if (_libraryAdding is not { } adding || !adding.Files.IsCompleted)
            return;
        _libraryAdding = null;
        if (!adding.Files.IsCompletedSuccessfully)
        {
            _libraryError = $"Could not read {adding.Name}. {Timeline.TimelineSession.ErrorText(adding.Files.Exception)}";
            return;
        }
        var current = TimelineLibraries.WithExpressionLibrary(_config.SoundEffectLibraries, _config.ExpressionLibrary);
        var next = TimelineLibraries.Added(current, adding.Directory, adding.Name, adding.Files.Result, adding.Expressions != null);
        if (ReferenceEquals(next, current))
            return;
        _libraryFiles[adding.Directory] = adding.Files.Result;
        _libraryCounts.Remove(adding.Directory);
        // An expression library added is the one faces from several sets go into.
        if (adding.Expressions is { } library)
            ChooseExpressionLibrary(next, TimelineLibraries.ExpressionChosen(library.ModDirectory, library.Marker.Name, library.Marker.Automatic));
        else
        {
            _config.SoundEffectLibraries = [.. next];
            Save();
        }
    }

    /// <summary>The library of the installed mods' full skeletons, each once, that animations are matched against.</summary>
    private void DrawSkeletonLibrary()
    {
        Lu.HintWrapped("Matches animations to skeletons found in your Penumbra mods.");
        ImGui.Spacing();
        var service = _animations;
        if (service is null)
        {
            Lu.Hint(_animationError ?? "Animation features are unavailable.");
            return;
        }
        var library = service.SkeletonLibrary;
        var read = _config.ReadInstalledMods;
        const string off = "Off. Animations match the game's skeletons and your collection only.";
        if (read)
        {
            var working = library.State is SkeletonLibraryState.Loading or SkeletonLibraryState.Building;
            using (ImRaii.Disabled(working))
            {
                if (ImGui.Button("Rebuild skeleton library"))
                    service.RebuildSkeletonLibrary();
            }
            ImGui.SameLine();
            Lu.Hint("Use after installing, updating or removing skeleton mods.");
        }
        switch (library.State)
        {
            case SkeletonLibraryState.Off:
                Lu.HintWrapped(off);
                break;
            case SkeletonLibraryState.NotLoaded:
                Lu.HintWrapped(_savedSkeletonLibrary is { } saved
                    ? $"Saved {saved.ToLocalTime():g}. Loads the first time an animation is matched."
                    : read ? "Not built yet. Builds the first time an animation is matched, or click Rebuild skeleton library." : off);
                break;
            case SkeletonLibraryState.Loading:
                Lu.HintWrapped("Loading the saved library");
                break;
            case SkeletonLibraryState.Building:
                Lu.HintWrapped(library.Total == 0
                    ? "Building: looking for skeletons in your mods"
                    : $"Building: {library.Progress} of {library.Total} skeleton files read. Animations will match once finished.");
                break;
            case SkeletonLibraryState.Ready:
                Lu.HintWrapped($"{library.Skeletons} skeletons from {library.Files} files, built {library.BuiltUtc?.ToLocalTime():g}." +
                                    (read ? "" : TurnOnToRebuild));
                if (read && (library.Missing > 0 || library.Changed > 0))
                    Lu.Banner("##skeleton-library-stale", LinkUi.Severity.Warning,
                        $"{Files(library.Missing)} removed and {Files(library.Changed)} changed since the last build. Rebuild to update.");
                if (library.Error is { } saveError)
                    Lu.Banner("##skeleton-library-save", LinkUi.Severity.Warning, saveError);
                break;
            case SkeletonLibraryState.Failed:
                Lu.Banner("##skeleton-library-failed", LinkUi.Severity.Error,
                    $"The last build failed: {library.Error}" +
                    (library.Skeletons > 0 ? " The previous library is still in use." : ""));
                break;
        }

        static string Files(int count) => count == 1 ? "1 file" : $"{count} files";
    }

    // ---- Interface -------------------------------------------------------------------------

    private void DrawInterfaceTab()
    {
        Lu.SectionHeader("Lists");
        var autoRefresh = _config.AutoRefreshOnScreen;
        if (Toggle("Refresh On Screen automatically", ref autoRefresh,
                "Updates the list when your character's files change."))
        {
            _config.AutoRefreshOnScreen = autoRefresh;
            Save();
        }
        ImGui.Spacing();
        var thumbnails = _config.RenderModelThumbnails;
        if (Toggle("Show model thumbnails on hover", ref thumbnails,
                "Shows a shaded preview of Dawntrail (V6) models on hover. Textures and materials always preview."))
        {
            _config.RenderModelThumbnails = thumbnails;
            Save();
        }

        Divider();
        Lu.SectionHeader("GPose");
        var gposeIcon = _config.ShowGPoseTimelineIcon;
        if (Toggle("Show the Timeline icon in GPose", ref gposeIcon,
                "A small Instant Edit icon at the top left opens the Timeline."))
        {
            _config.ShowGPoseTimelineIcon = gposeIcon;
            Save();
        }


        Divider();
        Lu.SectionHeader("Notifications");
        var showNotifications = _config.ShowNotifications;
        if (Toggle("Show notifications", ref showNotifications,
                "Also shows warnings, errors and results as Dalamud notifications."))
        {
            _config.ShowNotifications = showNotifications;
            Save();
        }

        Divider();
        Lu.SectionHeader("Tours");
        var tourHints = _config.TourHints;
        if (Toggle("Show tour hints on new windows", ref tourHints,
                "A window that has a tour points at it the first time it opens."))
        {
            _config.TourHints = tourHints;
            Save();
        }
        ImGui.Spacing();
        if (ImGui.Button("Reset tours"))
        {
            _config.CompletedTours.Clear();
            _config.HintedTours.Clear();
            Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Every tour shows as not done, and window hints show again.");

        Divider();
        DrawModBrowserSettings();
    }

    /// <summary> The Mod Browser's library, mod windows and build window. </summary>
    private void DrawModBrowserSettings()
    {
        var studio = _config.Studio;
        Lu.SectionHeader("Mod Browser");
        var thumbnails = studio.ShowThumbnails;
        if (Toggle("Show mod images and texture previews", ref thumbnails,
                "Shows images on library tiles and texture previews in mod and build windows."))
        {
            studio.ShowThumbnails = thumbnails;
            Save();
        }
        ImGui.Spacing();

        var scale = studio.TileScale;
        ImGui.SetNextItemWidth(Theme.Scaled(140));
        if (ImGui.SliderFloat("Tile size", ref scale, 0.75f, 1.6f, "%.2fx"))
            studio.TileScale = scale;
        if (ImGui.IsItemDeactivatedAfterEdit())
            Save();
        ImGui.SameLine(0, Theme.Gap);
        var zoom = Studio.Models.Nodes.NodeFit.ClampZoom(studio.NodeZoom);
        ImGui.SetNextItemWidth(Theme.Scaled(140));
        if (ImGui.SliderFloat("Node size", ref zoom, Studio.Models.Nodes.NodeFit.MinZoom, Studio.Models.Nodes.NodeFit.MaxZoom, "%.2fx"))
            studio.NodeZoom = zoom;
        if (ImGui.IsItemDeactivatedAfterEdit())
            Save();
        Lu.Tooltip("Ctrl and the mouse wheel over the nodes also zoom");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Button("Reset pane sizes"))
        {
            studio.ContentsWidth = Theme.DefaultContentsWidth;
            studio.InspectorWidth = Theme.DefaultInspectorWidth;
            studio.BrowserWidth = Theme.DefaultBrowserWidth;
            studio.TileScale = 1f;
            studio.NodeZoom = 1f;
            Save();
        }
    }

    /// <summary> An image path with a browse button. Returns true when it was changed. </summary>
    private bool ImagePath(string label, string id, string value, Action<string> set)
    {
        var path = value;
        ImGui.SetNextItemWidth(Theme.Scaled(320));
        var changed = ImGui.InputTextWithHint(id, "png / jpeg / tga / dds / .tex file", ref path, 1024);
        if (changed)
            set(path);
        if (ImGui.IsItemHovered() && path.Length > 0)
            ImGui.SetTooltip(File.Exists(path) ? path : $"{path}\n\nFile not found.");
        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        using (ImRaii.PushId(id))
        {
            if (ImGui.Button("Browse"))
            {
                _fileDialog.OpenFileDialog($"Choose the {label.ToLowerInvariant()}", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", (success, files) =>
                {
                    if (!success || files.Count == 0)
                        return;
                    set(files[0]);
                    Save();
                }, 1, path.Length > 0 ? Path.GetDirectoryName(path) : null);
            }
            ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
            using (ImRaii.Disabled(path.Length == 0))
            {
                if (ImGui.Button("Clear"))
                {
                    set(string.Empty);
                    changed = true;
                }
            }
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        return changed;
    }

    public void DrawFileDialog()
    {
        _fileDialog.Draw();
    }

    // ---- Advanced --------------------------------------------------------------------------

    private void DrawAdvancedTab()
    {
        Lu.SectionHeader("Ports");
        Lu.HintWrapped("Instant Edit, Blender and Substance Painter communicate over these local ports. " +
                             "Change a port only if another program already uses it.");
        ImGui.Spacing();

        var portWidth = Theme.Scaled(110);
        var blenderPort = _pendingBlenderPort ?? _config.BlenderPort;
        ImGui.SetNextItemWidth(portWidth);
        if (ImGui.InputInt("Blender port", ref blenderPort, 0, 0)) _pendingBlenderPort = blenderPort;
        // Applied once the field is left, like the ports below.
        if (ImGui.IsItemDeactivatedAfterEdit() && _pendingBlenderPort is { } newBlenderPort)
        {
            _pendingBlenderPort = null;
            if (newBlenderPort != _config.BlenderPort)
            {
                _config.BlenderPort = newBlenderPort;
                Save();
            }
        }
        Lu.Hint("Must match Blender Listen Port in the add-on's preferences.");
        ImGui.Spacing();

        var listenPort = _pendingListenPort ?? _config.ListenPort;
        ImGui.SetNextItemWidth(portWidth);
        if (ImGui.InputInt("Listener port", ref listenPort, 0, 0)) _pendingListenPort = listenPort;
        // Restart once the field is left, not for every digit typed on the way to the new port.
        if (ImGui.IsItemDeactivatedAfterEdit() && _pendingListenPort is { } port)
        {
            _pendingListenPort = null;
            if (port != _config.ListenPort)
            {
                _config.ListenPort = port;
                Save();
                RestartListener();
                try { Services.Painter.PainterInstallation.UpdatePorts(_config.PainterPort, _config.ListenPort); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Debug(e.Message); }
            }
        }
        if (_listenerProblem?.Invoke() is { } listenerProblem)
            ImGui.TextColored(Theme.Warning, listenerProblem);
        Lu.Hint("Blender and Substance Painter send their exports back to this port.");
        ImGui.Spacing();

        _tools.DrawPainterPort(portWidth);
        Lu.Hint("The XIV Instant Edit plugin inside Substance Painter listens on this port.");

        Divider();
        Lu.SectionHeader("New hair materials");
        Lu.HintWrapped("A new hair's mask takes its red, green and blue from the base mask. The base normal is only for hair without a diffuse.");
        ImGui.Spacing();
        var studio = _config.Studio;
        if (ImagePath("Base mask", "##hair-base-mask", studio.HairBaseMask, path => studio.HairBaseMask = path))
            Save();
        if (ImagePath("Base normal", "##hair-base-normal", studio.HairBaseNormal, path => studio.HairBaseNormal = path))
            Save();
    }

    // The key box waiting for a key press, by its id; null for none.
    private string? _bindingFor;

    /// <summary>
    /// A key box: click it, then press a key (with any Ctrl, Shift or Alt) to bind it; Esc cancels, the X clears it. Saved at once.
    /// </summary>
    private void DrawKeyBinding(string label, string id, KeyBinding? current, Action<KeyBinding?> set)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(Theme.Scaled(160));
        var waiting = _bindingFor == id;
        if (waiting)
        {
            if (Timeline.ShortcutKeys.Down(Dalamud.Game.ClientState.Keys.VirtualKey.ESCAPE))
                _bindingFor = null;
            else if (Timeline.ShortcutKeys.BindableDown() is { } key)
            {
                var io = ImGui.GetIO();
                set(new KeyBinding(key, io.KeyCtrl, io.KeyShift, io.KeyAlt));
                _bindingFor = null;
                Save();
            }
        }
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning, waiting))
            if (ImGui.Button($"{(waiting ? "Press a key" : current?.ToString() ?? "Not set")}{id}", new Vector2(Theme.Scaled(160), 0)))
                _bindingFor = waiting ? null : id;
        ImGui.SameLine();
        if (Lu.IconButton($"{id}-clear", FontAwesomeIcon.Times, "Clear", current != null))
        {
            set(null);
            Save();
        }
    }

    // ---- Shared ----------------------------------------------------------------------------

    /// <summary> A checkbox with its explanation wrapped under the label. Returns true when it was toggled. </summary>
    private static bool Toggle(string label, ref bool value, string hint)
    {
        var changed = Lu.Checkbox(label, ref value);
        using (ImRaii.PushIndent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X, false))
            Lu.HintWrapped(hint);
        return changed;
    }

    private static void Divider()
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
    }

    /// <summary>Whether the cache folder is in a temp folder; checked again only when the setting changes, since the check reads the disk.</summary>
    private bool CacheIsTemporary()
    {
        var directory = _config.TextureCacheDirectory;
        if (_cacheTemporaryFor != directory)
        {
            _cacheTemporaryFor = directory;
            _cacheTemporary = CacheFolderRules.IsTemporary(directory, CacheFolderRules.TempRoots());
        }
        return _cacheTemporary;
    }

    /// <summary>
    /// A base folder's cache root, or why it is invalid; worked out again only when the setting changes, since the check reads the disk.
    /// </summary>
    private static (string Root, string? Error) CacheRootText(ref (string For, string Root, string? Error)? shown, string directory)
    {
        if (shown is not { } last || last.For != directory)
        {
            try { shown = (directory, TextureFiles.CacheRootFor(directory), null); }
            catch (Exception e) { shown = (directory, "", e.Message); }
        }
        return (shown.Value.Root, shown.Value.Error);
    }

    private void SynchronizeCache()
    {
        try { _requestCacheSynchronization(); }
        catch (Exception e) { _log.Debug(e.Message); }
    }

    private void Save()
    {
        _config.BlenderPort = Math.Clamp(_config.BlenderPort, 1, 65535);
        _config.ListenPort = Math.Clamp(_config.ListenPort, 1, 65535);
        _saveConfig();
    }
    private void RestartListener() { try { _restartExportListener(); } catch (Exception e) { _log.Error(e, "Failed to restart the export listener."); } }
}
