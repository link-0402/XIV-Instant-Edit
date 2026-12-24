using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using InstantEdit.Services;
using InstantEdit.Services.Setup;

namespace InstantEdit.Ui;

/// <summary>Guided setup for the shared cache and the external tools used by XIV Instant Edit.</summary>
public sealed class FirstTimeSetupWindow : LinkUi.ToolWindow
{
    private const int WelcomeStep = 0;
    private const int CacheStep = 1;
    private const int BlenderStep = 2;
    private const int MagicFitStep = 3;
    private const int TextureStep = 4;
    private const int PainterStep = 5;
    private static readonly string[] StepNames = ["Welcome", "Cache", "Blender", "Magic Fit", "Textures", "Painter"];

    private sealed record PluginCheck(string Name, bool Required, bool Ready, string State, string Purpose);

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly Action _requestCacheSynchronization;
    private readonly Action _openMainWindow;
    private readonly IDalamudPluginInterface _pi;
    private readonly IPluginLog _log;
    private readonly ToolSetupViews _tools;
    private readonly Action _openCacheFolder;
    private readonly FileDialogManager _fileDialog = new();
    private int _step;
    private string _cacheDirectory = string.Empty;
    // Why the cache folder is refused (CacheFolderRules.Problem), checked only when the folder changes.
    private string? _cacheProblem;
    private bool _cacheEdited;
    private IReadOnlyList<string> _tempRoots = [];
    // Penumbra's mod folder, read on the framework thread once per opening until Penumbra answers.
    private readonly ModDirectoryPoll _modDirectory;
    private const string WaitingForPenumbra = "Waiting for Penumbra.";
    private string _textureEditorPath = string.Empty;
    private string _error = string.Empty;
    private IReadOnlyList<PluginCheck> _plugins = [];
    private DateTime _pluginsChecked = DateTime.MinValue;

    internal FirstTimeSetupWindow(
        Configuration config,
        Action saveConfig,
        Action requestCacheSynchronization,
        Action openMainWindow,
        IDalamudPluginInterface pi,
        ToolSetupViews tools,
        IPluginLog log,
        Func<Task<string?>> readModDirectory,
        Action openCacheFolder)
        : base("XIV Instant Edit Setup##FirstTimeSetup", ImGuiWindowFlags.NoCollapse)
    {
        _config = config;
        _saveConfig = saveConfig;
        _requestCacheSynchronization = requestCacheSynchronization;
        _openMainWindow = openMainWindow;
        _pi = pi;
        _tools = tools;
        _log = log;
        _modDirectory = new ModDirectoryPoll(readModDirectory);
        _openCacheFolder = openCacheFolder;

        Size = new Vector2(640, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 420),
            MaximumSize = new Vector2(1000, 900),
        };
    }

    public void Open()
    {
        _tempRoots = CacheFolderRules.TempRoots();
        _cacheEdited = false;
        _modDirectory.Restart();
        // The suggestion without Penumbra's folder until it arrives (ApplyModDirectory).
        SetCacheDirectory(CacheFolderRules.SetupPrefill(_config.TextureCacheDirectory, _config.PendingCacheDirectory, null, LocalAppData, _tempRoots));
        _textureEditorPath = _config.TextureEditorPath;
        _step = WelcomeStep;
        _error = string.Empty;
        _pluginsChecked = DateTime.MinValue;
        _tools.Refresh();
        IsOpen = true;
    }

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Once Penumbra's folder is known: the suggestion uses it unless the folder was changed, and the folder is checked against it.</summary>
    private void ApplyModDirectory()
        => SetCacheDirectory(_cacheEdited ? _cacheDirectory
            : CacheFolderRules.SetupPrefill(_config.TextureCacheDirectory, _config.PendingCacheDirectory, _modDirectory.Directory, LocalAppData, _tempRoots));

    /// <summary>Sets the cache folder and checks it: only when it changes, since the check reads the disk.</summary>
    private void SetCacheDirectory(string path)
    {
        _cacheDirectory = path.Trim().Trim('"');
        _cacheProblem = CacheFolderRules.Problem(_cacheDirectory, _tempRoots, _modDirectory.Directory, _config.TextureCacheDirectory);
    }

    /// <summary>Why the cache step can't be left: Penumbra's folder isn't known yet, or the folder's problem.</summary>
    private string? CacheRefusal => !_modDirectory.Known ? WaitingForPenumbra : _cacheProblem;

    protected override void DrawContent()
    {
        if (_modDirectory.Poll(DateTime.UtcNow))
            ApplyModDirectory();
        ImGui.TextColored(Theme.Accent, "XIV INSTANT EDIT");
        ImGui.TextColored(Theme.Muted, "First-time setup");
        ImGui.Spacing();
        DrawProgress();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // The footer stays put; long steps scroll above it.
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 3 +
                     (_error.Length > 0 ? Lu.BannerHeight(_error, LinkUi.Severity.Error) +ImGui.GetStyle().ItemSpacing.Y : 0);
        using (var body = ImRaii.Child("##setup-step", new Vector2(0, -footer)))
        {
            if (body.Success)
            {
                switch (_step)
                {
                    case WelcomeStep: DrawWelcomeStep(); break;
                    case CacheStep: DrawCacheStep(); break;
                    case BlenderStep: DrawBlenderStep(); break;
                    case MagicFitStep: DrawMagicFitStep(); break;
                    case TextureStep: DrawTextureStep(); break;
                    default: DrawPainterStep(); break;
                }
            }
        }

        if (_error.Length > 0)
            Lu.Banner("##setup-error", LinkUi.Severity.Error, _error);
        ImGui.Separator();
        ImGui.Spacing();
        DrawFooter();
    }

    public void DrawFileDialog() => _fileDialog.Draw();

    private void DrawProgress()
    {
        for (var i = 0; i < StepNames.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, Theme.Scaled(14));
            var colour = i == _step ? Theme.Accent : i < _step ? Theme.Label : Theme.Inactive;
            ImGui.TextColored(colour, $"{(i <= _step ? "●" : "○")} {StepNames[i]}");
        }
    }

    private static void DrawHeading(string heading, string description)
    {
        ImGui.TextColored(Theme.Accent, heading);
        ImGui.TextWrapped(description);
        ImGui.Spacing();
    }

    private void DrawWelcomeStep()
    {
        DrawHeading(
            "Welcome to XIV Instant Edit",
            "Instant Edit sends the models, textures and animations you see in game to your editing " +
            "software and puts your changes straight back into Penumbra mods.");

        ImGui.BulletText("Models: edit what your character wears, or any game model, in Blender and export it back in one click.");
        ImGui.BulletText("Textures: edit them in any image editor that saves TGA files, or paint them on the model in Substance Painter.");
        ImGui.BulletText("Animations: edit them in the Timeline, repair their skeletons, or send them to Blender.");
        ImGui.BulletText("Game Files: browse the game's own models and export their files.");
        ImGui.Spacing();

        Lu.SectionHeader("Plugins");
        foreach (var plugin in PluginChecks())
        {
            var colour = plugin.Ready ? Theme.Online : plugin.Required ? Theme.Offline : Theme.Inactive;
            Lu.StatusDot(plugin.Name, colour, plugin.State);
            ImGui.SameLine(0, Theme.Gap);
            Lu.Hint((plugin.Required ? "Required. " : "Optional. ") + plugin.Purpose);
        }
        ImGui.Spacing();
        Lu.HintWrapped("Next, choose a cache folder and set up Blender, Magic Fit, your image editor and Substance Painter. Everything but the cache can be skipped.");
    }

    /// <summary> Penumbra and Glamourer, looked up at most every two seconds. </summary>
    private IReadOnlyList<PluginCheck> PluginChecks()
    {
        if (DateTime.UtcNow - _pluginsChecked < TimeSpan.FromSeconds(2))
            return _plugins;
        _pluginsChecked = DateTime.UtcNow;
        var installed = new Dictionary<string, (bool Loaded, string Version)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var plugin in _pi.InstalledPlugins)
                installed[plugin.InternalName] = (plugin.IsLoaded, plugin.Version.ToString());
        }
        catch (Exception error)
        {
            _log.Debug($"Could not list installed plugins: {error.Message}");
        }

        _plugins =
        [
            Check("Penumbra", true, "Reads modded files and writes your edits back into mods."),
            Check("Glamourer", false, "Refreshes On Screen when your appearance changes."),
        ];
        return _plugins;

        PluginCheck Check(string name, bool required, string purpose)
            => installed.TryGetValue(name, out var found)
                ? new PluginCheck(name, required, found.Loaded, found.Loaded ? $"loaded ({found.Version})" : "installed but not enabled", purpose)
                : new PluginCheck(name, required, false, "not installed", purpose);
    }

    private void DrawCacheStep()
    {
        DrawHeading(
            "Choose a cache location",
            "Model and texture working files are kept here. An XIV Instant Edit folder is created inside it.");

        ImGui.Text("Cache base folder");
        ImGui.SetNextItemWidth(-1);
        var cacheDirectory = _cacheDirectory;
        if (ImGui.InputTextWithHint("##setup-cache-directory", "For example: D:\\XIV\\InstantEdit", ref cacheDirectory, 4096))
        {
            _cacheEdited = true;
            SetCacheDirectory(cacheDirectory);
        }
        if (_cacheProblem is not null)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Error, _cacheProblem);
        }
        if (!_modDirectory.Known)
            Lu.HintWrapped(WaitingForPenumbra);

        if (ImGui.Button("Browse"))
        {
            _fileDialog.OpenFolderDialog(
                "Choose cache base folder",
                (success, path) =>
                {
                    if (!success)
                        return;
                    _cacheEdited = true;
                    SetCacheDirectory(path);
                },
                ExistingDirectoryOrCurrent(_cacheDirectory),
                true);
        }
        ImGui.SameLine();
        if (ImGui.Button("Use the default"))
        {
            _cacheEdited = true;
            SetCacheDirectory(LocalAppData);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Your local app data folder, on the Windows drive.");
        ImGui.SameLine();
        Lu.Hint("The base folder may already contain other files.");
        ImGui.Spacing();
        var managedCachePath = ManagedCachePathFor(_cacheDirectory);
        if (managedCachePath is not null)
        {
            ImGui.TextColored(Theme.Label, "Managed cache folder");
            ImGui.TextWrapped(managedCachePath);
            ImGui.Spacing();
        }
        Lu.HintWrapped("Pick a drive with a few GB free.");
    }

    private void DrawBlenderStep()
    {
        DrawHeading(
            "Set up Blender for model editing",
            "Needs Blender 4.5 or newer with the XIV Instant Edit add-on. Skip this if you only edit textures or animations.");
        _tools.DrawBlender();
    }

    private void DrawMagicFitStep()
    {
        DrawHeading(
            "Add Magic Fit to Blender (optional)",
            $"Weight transfer, body fit and resizing in Blender. Needs Blender {BlenderSetup.MagicFitMinimumVersion} or newer.");
        _tools.DrawMagicFit();
    }

    private void DrawTextureStep()
    {
        DrawHeading(
            "Choose a texture editor (optional)",
            "Textures open as TGA files in this editor. Save them in place and the game updates. Leave empty if you only edit models.");
        _tools.DrawTextureEditors(_textureEditorPath, path => _textureEditorPath = path);
    }

    private void DrawPainterStep()
    {
        DrawHeading(
            "Paint in Substance Painter (optional)",
            "Needs Substance 3D Painter 10.0.1 or newer. Paint On Screen models and send the textures back to the game.");
        _tools.DrawPainter(advanced: false);
    }

    private void DrawFooter()
    {
        if (ImGui.Button("Close"))
            IsOpen = false;

        if (_step > WelcomeStep)
        {
            ImGui.SameLine();
            if (ImGui.Button("Back"))
            {
                _step--;
                _error = string.Empty;
            }
        }

        ImGui.SameLine();
        if (_step == PainterStep)
        {
            if (ImGui.Button("Finish", new Vector2(Theme.Scaled(92), 0)))
                Finish();
        }
        else if (ImGui.Button(_step is BlenderStep or MagicFitStep or TextureStep ? "Next (or skip)" : "Next", new Vector2(Theme.Scaled(_step is BlenderStep or MagicFitStep or TextureStep ? 120 : 72), 0)))
        {
            _error = _step == CacheStep ? CacheRefusal ?? string.Empty : string.Empty;
            if (_error.Length == 0)
                _step++;
        }
    }

    private void Finish()
    {
        _error = string.Empty;
        if (CacheRefusal is { } refusal)
        {
            _step = CacheStep;
            _error = refusal;
            return;
        }

        var editorPath = _textureEditorPath.Trim().Trim('"');
        if (editorPath.Length > 0 && !TextureEditService.TryValidateEditorPath(editorPath, out var editorError))
        {
            _step = TextureStep;
            _error = editorError;
            return;
        }

        string normalizedCacheDirectory;
        try
        {
            normalizedCacheDirectory = Path.GetFullPath(_cacheDirectory);
            _ = TextureFiles.EnsureCacheRoot(normalizedCacheDirectory);
        }
        catch (Exception error)
        {
            _log.Warning(error, "First-time setup could not create the XIV Instant Edit cache.");
            _step = CacheStep;
            _error = $"The cache could not be created: {error.Message}";
            return;
        }

        // A cache that holds no files yet (a fresh install) is used at once; one that does moves when Instant Edit next starts.
        var choice = CacheFolderRules.Choose(_config.TextureCacheDirectory, normalizedCacheDirectory, _config.CacheFolderConfirmed,
            _config.PreviousCacheDirectories, useAtOnce: !_config.CacheFolderConfirmed && !CacheFolderRules.HoldsFiles(_config.TextureCacheDirectory));
        var usedAtOnce = !string.Equals(choice.CacheDirectory, _config.TextureCacheDirectory, StringComparison.OrdinalIgnoreCase);
        _config.TextureCacheDirectory = choice.CacheDirectory;
        _config.PendingCacheDirectory = choice.Pending;
        _config.CacheFolderConfirmed = choice.Confirmed;
        _config.PreviousCacheDirectories = [.. choice.Previous];
        _config.TextureEditorPath = editorPath;
        _config.FirstTimeSetupCompleted = true;
        // A fresh install has nothing new to read: the changelog opens from the next update on.
        _config.LastSeenChangelogVersion = BlenderClient.CurrentPluginVersion;
        _saveConfig();
        try { _requestCacheSynchronization(); }
        catch (Exception error) { _log.Debug(error.Message); }
        IsOpen = false;
        _openMainWindow();
        // The Cache folder window says to reload: to finish the move, or for what opened at start to use the new folder.
        if (choice.Pending.Length > 0 || usedAtOnce)
            _openCacheFolder();
    }

    internal static string ExistingDirectoryOrCurrent(string path)
    {
        try
        {
            if (Directory.Exists(path))
                return path;

            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                return parent;
        }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }

        return Environment.CurrentDirectory;
    }

    private static string? ManagedCachePathFor(string path)
    {
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0)
            return null;

        try
        {
            return Path.GetFullPath(Path.Combine(trimmed, TextureFiles.CacheFolder));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
