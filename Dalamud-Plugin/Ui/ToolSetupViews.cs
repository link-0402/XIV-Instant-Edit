using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Services;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Setup;

namespace InstantEdit.Ui;

/// <summary>
/// Finds Blender, texture editors and Substance Painter on this PC and sets up Instant Edit's
/// add-on, save scripts and plugin in them. First-time setup and Settings draw the same panels.
/// </summary>
internal sealed class ToolSetupViews
{
    private sealed record Detection(
        IReadOnlyList<BlenderInstall> Blenders,
        IReadOnlyDictionary<string, IReadOnlyList<BlenderAddonCopy>> AddonCopies,
        IReadOnlyDictionary<string, IReadOnlyList<BlenderAddonCopy>> MagicFitCopies,
        IReadOnlySet<string> RunningBlenders,
        IReadOnlyList<TextureEditor> Editors,
        IReadOnlyDictionary<string, SaveScriptState> Scripts,
        string PainterExecutable,
        (string Executable, string Version) PainterVersion);

    private sealed record ActionState(bool Busy, FeedbackSeverity Severity, string Message, bool OfferReplace = false);

    private static readonly TimeSpan DetectionInterval = TimeSpan.FromSeconds(5);

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly BlenderClient _blender;
    private readonly IPluginLog _log;
    private readonly FileDialogManager _fileDialog = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, ActionState> _actions = new(StringComparer.OrdinalIgnoreCase);
    private Detection? _detection;
    private DateTime _detectedAt = DateTime.MinValue;
    private bool _detecting;
    private BlenderStatus? _blenderStatus;
    private DateTime _blenderStatusAt = DateTime.MinValue;
    private bool _blenderStatusBusy;
    private string _painterMessage = "";
    private PainterPluginState? _painterPlugin;
    private DateTime _painterPluginChecked = DateTime.MinValue;
    private bool _painterPluginChecking;
    private int? _pendingPainterPort;

    /// <summary> The installed Painter plugin: its version, whether its files are this build's, and its folder. </summary>
    private sealed record PainterPluginState(string Installed, bool FilesMatch, string Folder);

    public ToolSetupViews(Configuration config, Action saveConfig, BlenderClient blender, IPluginLog log)
    {
        _config = config;
        _saveConfig = saveConfig;
        _blender = blender;
        _log = log;
    }

    public void DrawFileDialog() => _fileDialog.Draw();

    /// <summary> Searches again on the next draw, for example when a window opens. </summary>
    public void Refresh()
    {
        lock (_lock)
        {
            _detectedAt = DateTime.MinValue;
            _painterPluginChecked = DateTime.MinValue;
        }
        _blenderStatusAt = DateTime.MinValue;
        PainterInstallation.Refresh();
    }

    /// <summary>
    /// The installed Painter plugin as last read, or null before the first read. It is read again in
    /// the background every few seconds: reading it touches files and Painter's log.
    /// </summary>
    private PainterPluginState? PainterPlugin()
    {
        lock (_lock)
        {
            if (_painterPluginChecking || DateTime.UtcNow - _painterPluginChecked < DetectionInterval)
                return _painterPlugin;
            _painterPluginChecking = true;
        }
        _ = Task.Run(() =>
        {
            PainterPluginState? found = null;
            try
            {
                var installed = PainterInstallation.InstalledVersion();
                found = new PainterPluginState(installed, installed.Length > 0 && PainterInstallation.FilesMatch(),
                    PainterInstallation.PluginsDirectory);
            }
            catch (Exception error)
            {
                _log.Warning(error, "Could not check the Substance Painter plugin.");
            }
            finally
            {
                lock (_lock)
                {
                    if (found is not null)
                        _painterPlugin = found;
                    _painterPluginChecked = DateTime.UtcNow;
                    _painterPluginChecking = false;
                }
            }
        });
        lock (_lock)
            return _painterPlugin;
    }

    // ---- Detection -------------------------------------------------------------------------

    /// <summary> The last search's findings; starts a new search in the background when they're stale. </summary>
    private Detection? CurrentDetection()
    {
        lock (_lock)
        {
            if (_detecting || DateTime.UtcNow - _detectedAt < DetectionInterval)
                return _detection;
            _detecting = true;
        }
        var addedBlenders = _config.BlenderExecutables.ToArray();
        var configuredPainter = _config.PainterExecutablePath;
        _ = Task.Run(() =>
        {
            Detection? found = null;
            try
            {
                var blenders = BlenderSetup.Detect(addedBlenders);
                var editors = TextureEditorSetup.Detect();
                PainterInstallation.Refresh();
                var painter = PainterInstallation.DetectExecutable();
                var effectivePainter = configuredPainter.Length > 0 ? configuredPainter : painter;
                found = new Detection(
                    blenders,
                    blenders.ToDictionary(install => install.Executable, install => BlenderSetup.InstalledCopies(install), StringComparer.OrdinalIgnoreCase),
                    blenders.ToDictionary(install => install.Executable, install => BlenderSetup.InstalledCopies(install, BlenderSetup.MagicFitPackage), StringComparer.OrdinalIgnoreCase),
                    blenders.Where(BlenderSetup.IsRunning).Select(install => install.Executable).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    editors,
                    editors.ToDictionary(editor => editor.Executable, editor => TextureEditorSetup.ScriptState(editor), StringComparer.OrdinalIgnoreCase),
                    painter,
                    (effectivePainter, File.Exists(effectivePainter) ? InstalledSoftware.FileProductVersion(effectivePainter) : ""));
            }
            catch (Exception error)
            {
                _log.Warning(error, "Could not search for Blender, texture editors and Substance Painter.");
            }
            finally
            {
                lock (_lock)
                {
                    if (found is not null)
                        _detection = found;
                    _detectedAt = DateTime.UtcNow;
                    _detecting = false;
                }
            }
        });
        lock (_lock)
            return _detection;
    }

    private ActionState? Action(string key)
    {
        lock (_lock)
            return _actions.GetValueOrDefault(key);
    }

    private bool Busy(string key) => Action(key)?.Busy == true;

    /// <summary> Runs an install in the background and keeps its outcome to show under the item. </summary>
    private void Run(string key, Func<Task<ActionState>> work)
    {
        lock (_lock)
        {
            if (_actions.TryGetValue(key, out var running) && running.Busy)
                return;
            _actions[key] = new ActionState(true, FeedbackSeverity.Info, "");
        }
        _ = Task.Run(async () =>
        {
            ActionState outcome;
            try
            {
                outcome = await work().ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                              or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                outcome = new ActionState(false, FeedbackSeverity.Error, error.Message);
            }
            catch (Exception error)
            {
                _log.Error(error, "Tool setup failed.");
                outcome = new ActionState(false, FeedbackSeverity.Error, error.Message);
            }
            lock (_lock)
            {
                _actions[key] = outcome;
                _detectedAt = DateTime.MinValue;
            }
            _blenderStatusAt = DateTime.MinValue;
        });
    }

    private void DrawActionMessage(string key)
    {
        var action = Action(key);
        if (action is null || action.Busy || action.Message.Length == 0)
            return;
        Lu.Banner("##tool-action-" + key, action.Severity switch { FeedbackSeverity.Warning => LinkUi.Severity.Warning, FeedbackSeverity.Error => LinkUi.Severity.Error, FeedbackSeverity.Info => LinkUi.Severity.Info, _ => LinkUi.Severity.Success }, action.Message);
    }

    private static void Searching(string what)
    {
        Lu.Spinner();
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        Lu.Hint($"Looking for {what}");
    }

    // ---- Blender ---------------------------------------------------------------------------

    /// <summary> Blender installs with the add-on's state in each, and buttons that set it up from GitHub. </summary>
    public void DrawBlender()
    {
        DrawBlenderConnection();
        ImGui.Spacing();
        var detection = CurrentDetection();
        if (detection is null)
        {
            Searching("Blender");
            return;
        }

        if (detection.Blenders.Count == 0)
            Lu.Banner("##blender-none", LinkUi.Severity.Warning,
                "Blender not found. Install Blender 4.5 or newer from blender.org or Steam; it appears here once installed.");
        foreach (var install in detection.Blenders)
        {
            using var id = ImRaii.PushId(install.Executable);
            DrawBlenderInstall(install, detection.AddonCopies.GetValueOrDefault(install.Executable) ?? [],
                detection.RunningBlenders.Contains(install.Executable));
            ImGui.Spacing();
        }

        if (ImGui.Button("Add Blender manually"))
        {
            var start = detection.Blenders.Count > 0
                ? Path.GetDirectoryName(Path.GetDirectoryName(detection.Blenders[0].Executable)!)!
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            _fileDialog.OpenFileDialog("Choose blender.exe", "Blender{.exe}", (success, files) =>
            {
                if (!success || files.Count == 0)
                    return;
                var (install, error) = BlenderSetup.FromExecutable(files[0], true);
                lock (_lock)
                    _actions["blender:add"] = new ActionState(false, install is null ? FeedbackSeverity.Error : FeedbackSeverity.Success,
                        install is null ? error : $"Added Blender {install.Version}.");
                if (install is not null && !_config.BlenderExecutables.Any(path => InstalledSoftware.SamePath(path, install.Executable)))
                {
                    _config.BlenderExecutables.Add(install.Executable);
                    _saveConfig();
                }
                Refresh();
            }, 1, start, true);
        }
        ImGui.SameLine();
        Lu.Hint("For example, Blender unpacked from a ZIP.");
        DrawActionMessage("blender:add");
        ImGui.Spacing();

        Lu.HintWrapped("Adds the XIV Instant Edit repository to Blender and enables " +
                            "Allow Online Access so Blender offers add-on updates at startup.");
        if (ImGui.SmallButton("Copy repository URL"))
            ImGui.SetClipboardText(BlenderSetup.RepositoryUrl);
        ImGui.SameLine();
        Lu.Hint("To add it manually: Edit > Preferences > Get Extensions > Repositories > + > Add Remote Repository.");
    }

    private void DrawBlenderConnection()
    {
        if (!_blenderStatusBusy && DateTime.UtcNow - _blenderStatusAt > TimeSpan.FromSeconds(3))
        {
            _blenderStatusBusy = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    _blenderStatus = await _blender.GetStatusAsync(_config.BlenderPort, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    _log.Debug(error.Message);
                    _blenderStatus = new BlenderStatus(false, null);
                }
                finally
                {
                    _blenderStatusAt = DateTime.UtcNow;
                    _blenderStatusBusy = false;
                }
            });
        }

        var minimum = ComponentVersions.BlenderAddonMinimum;
        switch (_blenderStatus?.Classify(minimum))
        {
            case BlenderConnectionState.Online:
                Lu.StatusDot("Blender", Theme.Online, $"connected, add-on {_blenderStatus!.AddonVersion}");
                break;
            case BlenderConnectionState.VersionMismatch:
                Lu.StatusDot("Blender", Theme.Mismatch,
                    $"connected, but the add-on is {_blenderStatus!.AddonVersion ?? "an older version"}; Instant Edit needs {minimum} or newer. Update it below.");
                break;
            default:
                Lu.StatusDot("Blender", Theme.Offline, "not connected. Start Blender once the add-on is installed.");
                break;
        }
    }

    private void DrawBlenderHeader(BlenderInstall install)
    {
        ImGui.TextColored(Theme.Text, $"Blender {install.Version}");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Hint, Path.GetDirectoryName(install.Executable) ?? install.Executable);
        if (install.AddedByHand)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Remove from list"))
            {
                _config.BlenderExecutables.RemoveAll(path => InstalledSoftware.SamePath(path, install.Executable));
                _saveConfig();
                Refresh();
            }
        }
    }

    private void DrawBlenderInstall(BlenderInstall install, IReadOnlyList<BlenderAddonCopy> copies, bool running)
    {
        DrawBlenderHeader(install);
        if (BlenderSetup.UnsupportedReason(install) is { Length: > 0 } unsupported)
        {
            ImGui.TextColored(Theme.Mismatch, "●");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, unsupported);
            return;
        }

        var minimum = ComponentVersions.BlenderAddonMinimum;
        var latest = ComponentVersions.BlenderAddonLatest;
        var online = copies.FirstOrDefault(copy => !copy.FromFile);
        var fromFile = copies.FirstOrDefault(copy => copy.FromFile);
        if (online is not null)
        {
            var current = ComponentVersions.Satisfies(online.Version, minimum);
            ImGui.TextColored(current ? Theme.Success : Theme.Mismatch, current ? "✓" : "●");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, current
                ? $"Add-on {online.Version}, updates from GitHub."
                : $"Add-on {online.Version} from GitHub; Instant Edit needs {minimum} or newer.");
        }
        else if (fromFile is not null)
        {
            ImGui.TextColored(Theme.Mismatch, "●");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, $"Add-on {fromFile.Version} installed from a file, so it won't update automatically.");
        }
        else
        {
            ImGui.TextColored(Theme.Inactive, "○");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, "Add-on not installed.");
        }
        if (online is not null && fromFile is not null)
            Lu.Hint($"A second copy ({fromFile.Version}, from a file) is also installed; only one can be enabled.");

        var key = "blender:" + install.Executable;
        var action = Action(key);
        // Two background Blenders saving the same preferences would lose one repository.
        var busy = action?.Busy == true || Busy(MagicFitKey(install));
        // A copy from a file clashes with the GitHub one, so switching replaces it.
        var replace = (online is null && fromFile is not null) || action?.OfferReplace == true;
        var label = online is null
            ? fromFile is null ? "Install add-on" : "Switch add-on to GitHub"
            : BlenderAddonLabels.ButtonLabel(online.Version);
        if (action?.OfferReplace == true)
            label = "Replace the other copy";
        using (ImRaii.Disabled(busy || running))
        {
            if (ImGui.Button(label))
                Run(key, async () =>
                {
                    var result = await BlenderSetup.InstallAsync(install, replace).ConfigureAwait(false);
                    if (!result.Ok)
                        return new ActionState(false, FeedbackSeverity.Error, result.Error,
                            OfferReplace: !replace && result.OtherCopies.Count > 0);
                    var message = $"Installed add-on {result.InstalledVersion} in Blender {install.Version}, with update checks at startup.";
                    if (ComponentVersions.IsOlder(result.InstalledVersion, latest))
                        message += $" GitHub doesn't have {latest} yet; Blender will offer it once published.";
                    return new ActionState(false, FeedbackSeverity.Success, message + " Start Blender to use it.");
                });
        }
        if (replace && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Removes the add-on installed from a file, then installs it from GitHub.");
        ImGui.SameLine();
        using (ImRaii.Disabled(busy || running))
        {
            if (ImGui.Button("Start Blender"))
            {
                try { BlenderSetup.Start(install); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    lock (_lock)
                        _actions[key] = new ActionState(false, FeedbackSeverity.Error, "Could not start Blender: " + error.Message);
                }
                Refresh();
            }
        }
        ImGui.SameLine();
        if (busy)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            Lu.Hint("Installing from GitHub");
        }
        else if (running)
        {
            ImGui.AlignTextToFramePadding();
            Lu.Hint("Close this Blender to install or update the add-on.");
        }
        DrawActionMessage(key);
    }

    // ---- Magic Fit -------------------------------------------------------------------------

    private static string MagicFitKey(BlenderInstall install) => "magicfit:" + install.Executable;

    /// <summary> Each Blender with Magic Fit's state in it, and buttons that set it up from Magic Fit's own GitHub repository. </summary>
    public void DrawMagicFit()
    {
        var detection = CurrentDetection();
        if (detection is null)
        {
            Searching("Blender");
            return;
        }

        if (detection.Blenders.Count == 0)
            Lu.Banner("##magicfit-none", LinkUi.Severity.Warning,
                $"Blender not found. Magic Fit needs Blender {BlenderSetup.MagicFitMinimumVersion} or newer.");
        foreach (var install in detection.Blenders)
        {
            using var id = ImRaii.PushId("magicfit:" + install.Executable);
            DrawMagicFitInstall(install, detection.MagicFitCopies.GetValueOrDefault(install.Executable) ?? [],
                detection.RunningBlenders.Contains(install.Executable));
            ImGui.Spacing();
        }

        Lu.HintWrapped("Adds the Magic Fit repository to Blender and enables Allow Online " +
                            "Access so Blender offers Magic Fit updates at startup.");
        if (ImGui.SmallButton("Copy repository URL##magicfit"))
            ImGui.SetClipboardText(BlenderSetup.MagicFitRepositoryUrl);
    }

    private void DrawMagicFitInstall(BlenderInstall install, IReadOnlyList<BlenderAddonCopy> copies, bool running)
    {
        DrawBlenderHeader(install);
        if (BlenderSetup.MagicFitUnsupportedReason(install) is { Length: > 0 } unsupported)
        {
            ImGui.TextColored(Theme.Mismatch, "●");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, unsupported);
            return;
        }

        var online = copies.FirstOrDefault(copy => !copy.FromFile);
        var fromFile = copies.FirstOrDefault(copy => copy.FromFile);
        if (online is not null)
        {
            ImGui.TextColored(Theme.Success, "✓");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, $"Magic Fit {online.Version}, updates from GitHub.");
        }
        else if (fromFile is not null)
        {
            ImGui.TextColored(Theme.Mismatch, "●");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, $"Magic Fit {fromFile.Version} installed from a file, so it won't update automatically.");
        }
        else
        {
            ImGui.TextColored(Theme.Inactive, "○");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, "Magic Fit not installed.");
        }

        var key = MagicFitKey(install);
        var action = Action(key);
        var busy = action?.Busy == true || Busy("blender:" + install.Executable);
        var replace = (online is null && fromFile is not null) || action?.OfferReplace == true;
        var label = action?.OfferReplace == true ? "Replace the other copy"
            : online is not null ? "Update Magic Fit"
            : fromFile is not null ? "Switch Magic Fit to GitHub"
            : "Install Magic Fit";
        using (ImRaii.Disabled(busy || running))
        {
            if (ImGui.Button(label))
                Run(key, async () =>
                {
                    var result = await BlenderSetup.InstallAsync(install, replace, BlenderSetup.MagicFitPackage).ConfigureAwait(false);
                    if (!result.Ok)
                        return new ActionState(false, FeedbackSeverity.Error, result.Error,
                            OfferReplace: !replace && result.OtherCopies.Count > 0);
                    return new ActionState(false, FeedbackSeverity.Success,
                        $"Installed Magic Fit {result.InstalledVersion} in Blender {install.Version}, with update checks at startup. Start Blender to use it.");
                });
        }
        if (replace && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Removes the copy of Magic Fit installed from a file, then installs it from GitHub.");
        ImGui.SameLine();
        if (busy)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            Lu.Hint("Installing from GitHub, about 32 MB");
        }
        else if (running)
        {
            ImGui.AlignTextToFramePadding();
            Lu.Hint("Close this Blender to install or update Magic Fit.");
        }
        DrawActionMessage(key);
    }

    // ---- Texture editors -------------------------------------------------------------------

    /// <summary>
    /// The texture editor path, with the editors found on this PC to pick from and their save
    /// scripts to install. <paramref name="setPath"/> receives a trimmed path.
    /// </summary>
    public void DrawTextureEditors(string path, Action<string> setPath)
    {
        ImGui.Text("Texture editor program");
        var edited = path;
        ImGui.SetNextItemWidth(-Theme.Scaled(80));
        if (ImGui.InputTextWithHint("##texture-editor-path", "Full path to Photoshop.exe or another TGA editor", ref edited, 2048))
            setPath(edited.Trim().Trim('"'));
        ImGui.SameLine();
        if (ImGui.Button("Browse##texture-editor"))
        {
            var start = Directory.Exists(Path.GetDirectoryName(path) ?? "") ? Path.GetDirectoryName(path)! : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            _fileDialog.OpenFileDialog("Choose the texture editor", "Programs{.exe}", (success, files) =>
            {
                if (success && files.Count > 0)
                    setPath(files[0]);
            }, 1, start, true);
        }
        if (path.Length > 0 && !TextureEditService.TryValidateEditorPath(path, out var error))
            ImGui.TextColored(Theme.Error, error);

        ImGui.Spacing();
        var detection = CurrentDetection();
        if (detection is null)
        {
            Searching("texture editors");
            return;
        }
        if (detection.Editors.Count == 0)
        {
            Lu.HintWrapped("Photoshop, GIMP, Krita or Paint.NET not found. Any editor that saves 32-bit TGA files works; choose its program above.");
            return;
        }

        Lu.SectionHeader("Found on this PC");
        foreach (var editor in detection.Editors)
        {
            using var id = ImRaii.PushId(editor.Executable);
            var selected = path.Length > 0 && InstalledSoftware.SamePath(path, editor.Executable);
            if (ImGui.RadioButton(editor.Name, selected))
                setPath(editor.Executable);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(editor.Executable);
            ImGui.SameLine(Theme.Scaled(220));
            DrawSaveScripts(editor, detection.Scripts.GetValueOrDefault(editor.Executable));
            DrawActionMessage("editor:" + editor.Executable);
        }
        ImGui.Spacing();
        Lu.HintWrapped("SaveFlattenedTGA saves the texture as a flattened 32-bit TGA in one step, keeping your layers. SaveFlattenedTGAVariant saves it as a new variant.");
        Lu.HintWrapped("Assign a keyboard shortcut to both in your editor: Edit > Keyboard Shortcuts in " +
                            "Photoshop and GIMP, or Settings > Configure Krita > Keyboard Shortcuts in Krita.");
    }

    private void DrawSaveScripts(TextureEditor editor, SaveScriptState state)
    {
        var key = "editor:" + editor.Executable;
        if (editor.Unsupported.Length > 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Mismatch, editor.Unsupported);
            return;
        }
        if (state == SaveScriptState.NotNeeded)
        {
            ImGui.AlignTextToFramePadding();
            Lu.Hint("Saves flattened TGAs on its own; choose 32-bit when saving.");
            return;
        }
        if (state == SaveScriptState.Installed && !Busy(key))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Success, "✓");
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.TextColored(Theme.Muted, "Save scripts installed.");
            return;
        }
        using (ImRaii.Disabled(Busy(key)))
        {
            if (ImGui.Button(state == SaveScriptState.Outdated ? "Update save scripts" : "Install save scripts"))
                Run(key, async () => new ActionState(false, FeedbackSeverity.Success,
                    await TextureEditorSetup.InstallScriptsAsync(editor).ConfigureAwait(false)));
        }
        if (editor.Kind == TextureEditorKind.Photoshop && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip($"Photoshop only reads scripts from {editor.ScriptFolder}.\nWindows will ask for administrator permission to copy them there.");
        if (Busy(key))
        {
            ImGui.SameLine();
            Lu.Spinner();
        }
    }

    // ---- Substance Painter -----------------------------------------------------------------

    /// <summary> The Painter integration switch, where Painter was found, and the plugin install. <paramref name="advanced"/> adds an executable override; Settings draws the port with <see cref="DrawPainterPort"/>. </summary>
    public void DrawPainter(bool advanced)
    {
        var enabled = _config.PainterIntegrationEnabled;
        if (ImGui.Checkbox("Paint textures in Substance Painter", ref enabled)) { _config.PainterIntegrationEnabled = enabled; _saveConfig(); }
        Lu.Hint("Adds a paint-roller action to On Screen models, Paint my skin to Quick Actions, a Painter status dot, and Painter projects under Sessions.");

        var detection = CurrentDetection();
        var configured = _config.PainterExecutablePath;
        if (configured.Length > 0)
            Lu.StatusDot("Painter", File.Exists(configured) ? Theme.Online : Theme.Offline,
                File.Exists(configured) ? configured : "the program set below doesn't exist");
        else if (detection is null)
            Searching("Substance Painter");
        else if (detection.PainterExecutable.Length > 0)
            Lu.StatusDot("Painter", Theme.Online, "found at " + detection.PainterExecutable);
        else
            Lu.StatusDot("Painter", Theme.Offline, $"not found. Needs version {PainterInstallation.MinimumVersion} or newer from Adobe or Steam.");

        // The version belongs to the Painter shown above once the search has caught up with the setting.
        var effective = configured.Length > 0 ? configured : detection?.PainterExecutable ?? "";
        var version = detection?.PainterVersion is { } known && InstalledSoftware.SamePath(known.Executable, effective) ? known.Version : "";
        var tooOld = PainterInstallation.TooOld(version);
        if (tooOld)
            Lu.Banner("##painter-too-old", LinkUi.Severity.Warning,
                $"This Painter is version {version}; Instant Edit needs {PainterInstallation.MinimumVersion} or newer. " +
                (advanced ? "Update Painter, or set a newer one below." : "Update Painter, or choose a newer one in Settings."));
        if (!_config.PainterIntegrationEnabled)
            return;

        if (PainterPlugin() is not { } plugin)
            Searching("the Painter plugin");
        else
        {
            var installed = plugin.Installed;
            var latest = ComponentVersions.PainterPluginLatest;
            var upToDate = installed.Length > 0 && plugin.FilesMatch;
            if (!tooOld && ImGui.Button(installed.Length == 0 ? "Install Painter plugin" : upToDate ? "Reinstall Painter plugin" : "Update Painter plugin"))
            {
                try
                {
                    var folder = PainterInstallation.Install(_config.PainterPort, _config.ListenPort);
                    _painterMessage = $"Installed to {folder}. In Painter, enable it once under Python > xiv_instant_edit (restart Painter after an update).";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _painterMessage = "Could not install the Painter plugin: " + e.Message;
                }
                lock (_lock)
                    _painterPluginChecked = DateTime.MinValue;
            }
            if (!tooOld)
                ImGui.SameLine();
            Lu.Hint(installed.Length == 0 ? "Not installed yet."
                : upToDate ? $"Version {installed} is installed."
                : ComponentVersions.IsOlder(installed, latest) ? $"Version {installed} is installed; this build has {latest}. Update it, then restart Painter."
                : $"Version {installed} is installed, but its files don't match this version of Instant Edit. Update it, then restart Painter.");
            Lu.Hint("Plugin folder: " + plugin.Folder);
        }
        if (_painterMessage.Length > 0)
            ImGui.TextWrapped(_painterMessage);
        if (!advanced)
            return;

        var executable = _config.PainterExecutablePath;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##painter-exe", "Painter program (leave empty to use the one found above)", ref executable, 2048))
        { _config.PainterExecutablePath = executable.Trim().Trim('"'); _saveConfig(); }
        Lu.Hint("Used to start Painter when you send a model while it is closed.");
    }

    /// <summary> The port the Painter plugin listens on; a new one is written to the installed plugin once the field is left. </summary>
    public void DrawPainterPort(float width)
    {
        var painterPort = _pendingPainterPort ?? _config.PainterPort;
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputInt("Painter port", ref painterPort, 0, 0)) _pendingPainterPort = painterPort;
        if (ImGui.IsItemDeactivatedAfterEdit() && _pendingPainterPort is { } port)
        {
            _pendingPainterPort = null;
            if (port is > 0 and <= 65535 && port != _config.PainterPort)
            {
                _config.PainterPort = port;
                _saveConfig();
                try { PainterInstallation.UpdatePorts(_config.PainterPort, _config.ListenPort); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Debug(e.Message); }
            }
        }
    }
}
