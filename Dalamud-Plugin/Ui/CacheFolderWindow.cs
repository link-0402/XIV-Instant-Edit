using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using InstantEdit.Services;

namespace InstantEdit.Ui;

/// <summary>Chooses a cache folder outside temp. The move runs when Instant Edit next starts.</summary>
public sealed class CacheFolderWindow : LinkUi.ToolWindow
{
    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly Func<string> _moveReport;
    private readonly Func<bool> _hasTextureSessions;
    private readonly Func<bool> _changedSinceStart;
    private readonly FileDialogManager _fileDialog = new();
    private IReadOnlyList<string> _tempRoots = [];
    // Penumbra's mod folder, read on the framework thread once per opening until Penumbra answers; the field is filled then.
    private readonly ModDirectoryPoll _modDirectory;
    private bool _edited;
    private string _path = "";
    private string? _problem;

    internal CacheFolderWindow(Configuration config, Action saveConfig, Func<Task<string?>> readModDirectory, Func<string> moveReport,
        Func<bool> hasTextureSessions, Func<bool> changedSinceStart)
        : base("Cache folder##CacheFolder", ImGuiWindowFlags.NoCollapse)
    {
        _config = config;
        _saveConfig = saveConfig;
        _modDirectory = new ModDirectoryPoll(readModDirectory);
        _moveReport = moveReport;
        _hasTextureSessions = hasTextureSessions;
        _changedSinceStart = changedSinceStart;

        Size = new Vector2(560, 280);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(460, 220),
            MaximumSize = new Vector2(1000, 900),
        };
    }

    public void Open() => IsOpen = true;

    public void DrawFileDialog() => _fileDialog.Draw();

    public override void OnOpen()
    {
        if (!_config.CacheFolderAsked)
        {
            _config.CacheFolderAsked = true;
            _saveConfig();
        }
        _tempRoots = CacheFolderRules.TempRoots();
        _edited = false;
        _modDirectory.Restart();
        _path = "";
        _problem = null;
    }

    protected override void DrawContent()
    {
        if (_modDirectory.Poll(DateTime.UtcNow))
            ApplyModDirectory();
        ImGui.TextWrapped("Backups and working files are kept here. Temp folders get emptied, so choose another one.");
        ImGui.Spacing();
        var report = _moveReport();
        if (report.Length > 0)
        {
            Lu.Banner("##cache-folder-report", LinkUi.Severity.Warning, report);
            ImGui.Spacing();
        }

        const string browse = "Browse";
        var style = ImGui.GetStyle();
        ImGui.SetNextItemWidth(-(ImGui.CalcTextSize(browse).X + style.FramePadding.X * 2 + style.ItemSpacing.X));
        var path = _path;
        if (ImGui.InputText("##cache-folder-path", ref path, 4096))
        {
            _edited = true;
            SetPath(path);
        }
        ImGui.SameLine();
        if (ImGui.Button(browse))
            _fileDialog.OpenFolderDialog("Choose the cache folder", (success, chosen) =>
                {
                    if (!success)
                        return;
                    _edited = true;
                    SetPath(chosen);
                },
                FirstTimeSetupWindow.ExistingDirectoryOrCurrent(_path), true);
        if (_problem is not null)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Error, _problem);
        }
        if (_hasTextureSessions())
            Lu.HintWrapped("Open texture sessions move too. Reopen their TGA files afterwards.");
        // Penumbra's folder must be known before a folder can be checked against it.
        if (!_modDirectory.Known)
            Lu.HintWrapped("Waiting for Penumbra.");
        ImGui.Spacing();

        using (ImRaii.Disabled(!_modDirectory.Known || _problem is not null))
        {
            if (ImGui.Button("Move here"))
                Move();
        }
        ImGui.SameLine();
        if (ImGui.Button("Later"))
        {
            _config.CacheFolderAsked = true;
            _saveConfig();
            IsOpen = false;
        }
        if (_config.PendingCacheDirectory.Length > 0)
            ImGui.TextColored(Theme.Accent, "Reload Instant Edit to finish moving.");
        // First-time setup used a fresh cache folder at once; what opened at start still uses the old one.
        else if (_changedSinceStart())
            ImGui.TextColored(Theme.Accent, "Reload Instant Edit to use the new folder.");
    }

    /// <summary>
    /// Once Penumbra's folder is known: the field starts with the waiting move, the folder setup just started using, or the
    /// suggestion, unless something was typed.
    /// </summary>
    private void ApplyModDirectory()
        => SetPath(_edited ? _path : CacheFolderRules.WindowPrefill(_config.TextureCacheDirectory, _config.PendingCacheDirectory, _changedSinceStart(),
            _modDirectory.Directory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), _tempRoots));

    /// <summary>Sets the field and checks it: only when it changes, since the check reads the disk.</summary>
    private void SetPath(string path)
    {
        _path = path.Trim().Trim('"');
        _problem = CacheFolderRules.Problem(_path, _tempRoots, _modDirectory.Directory, _config.TextureCacheDirectory);
    }

    private void Move()
    {
        string chosen;
        try { chosen = Path.GetFullPath(_path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        var choice = CacheFolderRules.Choose(_config.TextureCacheDirectory, chosen, _config.CacheFolderConfirmed, _config.PreviousCacheDirectories,
            useAtOnce: false);
        _config.PendingCacheDirectory = choice.Pending;
        _config.CacheFolderAsked = true;
        _saveConfig();
        // The current folder: nothing to move.
        if (choice.Pending.Length == 0)
            IsOpen = false;
    }
}
