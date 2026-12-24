using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// A new mod made from your own files, for gear, character features, weapons or animations, in the
/// shared frame (<see cref="BuildScreen"/>): the mod the modpack builds and every item in it on the left,
/// Overview · Set-up · Add from game · Build in the middle. Nothing is written into Penumbra until Build;
/// the modpack is kept in the plugin's settings, and the mod a build makes knows nothing of it.
/// </summary>
internal sealed class DraftPage : IScreenPage
{
    private static readonly TimeSpan RevalidateEvery = TimeSpan.FromSeconds(2);
    private const string ConfirmResetId = "Start a new mod?##StudioConfirmReset";

    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly BuildController _builds;
    private readonly PortEditor _editor;
    private readonly PackContents _contents;
    private readonly PackOverview _overview;
    private readonly ItemSetupView _setup;
    private readonly ModelInspector _inspector;
    private readonly BrowsePanel _browse;
    private readonly BuildView _buildView;
    private readonly PackStructureView _structure;
    private readonly AnimationSetupView _animation;
    private readonly DyeableFitPopup _fitPopup;
    private readonly TextureSlotEditor _textures;
    private readonly DraftFilesView _files;
    private readonly SavedPacksMenu _saved;

    private int _validatedRevision = -1;
    private readonly Stopwatch _sinceValidated = new();
    private bool _penumbraAvailable;
    private bool _openReset;
    private BuildBlock _block;
    private string _blockReason = string.Empty;

    public DraftPage(StudioHost host, TextureThumbnailCache thumbnails)
    {
        _host    = host;
        _session = host.Pack;
        _builds  = host.Builds;

        var textures = _textures = new TextureSlotEditor(_session, thumbnails);
        _editor    = new PortEditor(host, _session);
        var nodes  = new SetupNodes(host, _session, thumbnails, textures, _editor);
        _structure = new PackStructureView(_session, nodes, host.GameData);
        var contents = new DraftContentsActions(host, _session, _editor, _structure, thumbnails);
        _contents  = new PackContents(contents);
        _overview  = new PackOverview(_session, contents, new DraftDetails(_session, host.Configuration));
        _setup     = new ItemSetupView(host, _session, _editor, nodes);
        _inspector = new ModelInspector(host, _session, textures, _editor);
        // A Parts group is listed by option only: opening one from a model turns the list to options.
        _inspector.OpenParts = view =>
        {
            if (!contents.ByOption)
                contents.ByOption = true;
            _session.Focus(Target.ForPackGroup(view.Id));
        };
        _browse    = new BrowsePanel(host, _session);
        _buildView = new BuildView(host, _session, _builds);
        _animation = new AnimationSetupView(_session, _editor);
        _fitPopup  = new DyeableFitPopup(_session, thumbnails);
        _files     = new DraftFilesView(host, _session);
        _saved     = new SavedPacksMenu(_session, host.SavedPacks);
    }

    public PortSession Session => _session;

    /// <summary>The item picked on the left when it is an animation: those have a set-up of their own instead of models and materials.</summary>
    private PortItem? AnimationItem => _session.Loaded && _session.CurrentItem is { Animation: not null } item ? item : null;

    private static readonly ScreenView[] ViewList =
    {
        new((int)StageId.ModInfo, "Overview",      FontAwesomeIcon.BoxOpen, "See the mod being built and everything in it at a glance."),
        new((int)StageId.Details, "Set-up",        FontAwesomeIcon.Sitemap, "Set up the selected item by dropping files onto its nodes."),
        new((int)StageId.Browse,  "Add from game", FontAwesomeIcon.Tshirt,  "Find what your files replace, and add it to the modpack."),
        new((int)StageId.Build,   "Build",         FontAwesomeIcon.Hammer,  "Build the mod into Penumbra's mod folder and review the output."),
    };

    // ─────────────────────────────────────────────────────────────────────────
    // Frame
    // ─────────────────────────────────────────────────────────────────────────

    public bool BeginFrame()
    {
        _penumbraAvailable = _host.PenumbraIpc.IsAvailable;
        _session.EnsureLoaded();
        _session.ApplyFinishedFit();
        Revalidate();
        HandleUndoKeys();
        _block = _builds.Blocked(out _blockReason);
        return true;
    }

    /// <summary>
    /// Undo and Redo wait while a build, a fit or Find masks runs, a picked effect is read, a fit's choices are open, or a file
    /// dialog is: what those hand back later would go to the set-up the undo replaced.
    /// </summary>
    private bool UndoBlocked => _builds.IsRunning || _session.AnyFitRunning || _session.PendingDyeableFit != null
                                || _textures.FindingMasks || _editor.ReadingEffect || LocalWidgets.DialogOpen;

    private void StepUndo(bool undo)
    {
        if (UndoBlocked)
            return;
        if (undo) _session.Undo();
        else      _session.Redo();
    }

    /// <summary>Ctrl+Z undoes, Ctrl+Y and Ctrl+Shift+Z redo, while the window has the focus and nothing is held or typed.</summary>
    private void HandleUndoKeys()
    {
        if (_host.Keys is not { } keys || !ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        keys.Claim();
        if (ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        if (keys.Ctrl && keys.Pressed(ImGuiKey.Z, VirtualKey.Z, ctrl: true))
            StepUndo(undo: !keys.Shift);
        else if (keys.Ctrl && keys.Pressed(ImGuiKey.Y, VirtualKey.Y, ctrl: true))
            StepUndo(undo: false);
    }

    /// <summary>Re-runs the validator after edits, and every few seconds for files changing on disk.</summary>
    private void Revalidate()
    {
        if (_session.Revision == _validatedRevision && _sinceValidated.IsRunning && _sinceValidated.Elapsed < RevalidateEvery)
            return;

        // Variant folders may have gained files: each new one gets its option.
        _session.SyncVariantGroups();
        _validatedRevision = _session.Revision;
        _sinceValidated.Restart();
        _session.Issues = PortValidator.Validate(_session, _host.GameData, _host.MaterialTemplates, _host.ModelFiles, _host.ImageFiles, _penumbraAvailable);
    }

    public void Flush()
    {
        _session.Flush();
        _textures.ReleaseUnusedParts();
    }

    public void DrawPopups()
    {
        _textures.ReleaseUnusedParts();
        _editor.DrawPopups();
        _structure.DrawPopups();
        DrawResetPopup();
        _saved.DrawPopups();
        _buildView.DrawPopups();
        IssueList.DrawPopup(_session.Issues, _session.Focus);
        _fitPopup.Draw();   // a fit with materials to make dyeable, found by ApplyFinishedFit in BeginFrame
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Toolbar
    // ─────────────────────────────────────────────────────────────────────────

    public string Title => "Build a new mod";
    public string Subtitle => "set up gear, features, weapons or animations, then build them into Penumbra";
    public string? TitleHelp => null;
    public void OnTitleClicked() { }

    public float ToolbarButtonsWidth
        => Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.FileImport, "File Stash")
         + Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.File, "Start over")
         + Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.FolderOpen, "Modpacks")
         + ImGui.GetFrameHeight() * 3 + ImGui.GetStyle().ItemSpacing.X * 5;

    public void DrawToolbarButtons()
    {
        bool blocked = UndoBlocked;
        if (Lu.IconButton("##undo", FontAwesomeIcon.Undo, "Undo (Ctrl+Z)", _session.CanUndo && !blocked))
            StepUndo(undo: true);
        ImGui.SameLine();
        if (Lu.IconButton("##redo", FontAwesomeIcon.Redo, "Redo (Ctrl+Y)", _session.CanRedo && !blocked))
            StepUndo(undo: false);

        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.FileImport, "File Stash",
                "Extracts models and textures from a Sims 4 .package or Unity .unitypackage."))
            _host.TogglePackageImport();

        ImGui.SameLine();
        using (Lu.Disabled(blocked))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.FolderOpen, "Modpacks", "Save this modpack, or open a saved one."))
                _saved.Open();
        }

        ImGui.SameLine();
        bool empty = _session.IsBlank;
        using (Lu.Disabled(empty || _builds.IsRunning))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.File, "Start over",
                    empty
                        ? "The modpack is already empty."
                        : "Start an empty modpack. Any previously built mod stays in Penumbra."))
                _openReset = true;
            TourTargets.Mark(TourTargetIds.BuildStartOver);
        }
        ImGui.SameLine();
        if (Lu.IconButton("Settings", FontAwesomeIcon.Cog, "Settings"))
            _host.OpenSettings();
    }

    private void DrawResetPopup()
    {
        if (_openReset)
        {
            _openReset = false;
            ImGui.OpenPopup(ConfirmResetId);
        }

        Confirm.Modal(ConfirmResetId, () =>
        {
            ImGui.TextUnformatted(_session.Items.Count > 0 ? $"Remove all {_session.Items.Count} item(s) and start a new mod?" : "Clear the modpack and start a new mod?");
            ImGui.TextColored(Theme.Muted, "Every set-up, the options, added files, the name and the description will be cleared.");
            ImGui.TextColored(Theme.Muted, "Undo brings them back. Any built mod stays in Penumbra.");
        }, "Start over", () => _session.ResetModpack(), danger: true);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Views
    // ─────────────────────────────────────────────────────────────────────────

    public IReadOnlyList<ScreenView> Views => ViewList;
    public int ActiveView => (int)_session.ActiveStage;
    public void SelectView(int id) => _session.GoToStage((StageId)id);
    public void OnSubjectDropped(PortSubject subject) => _session.AddItem(subject);

    public void DrawViewBadge(int id)
    {
        var stage = (StageId)id;
        if (stage is not (StageId.Details or StageId.Build))
            return;
        BuildScreen.DrawCountBadge(
            PortValidator.Count(_session.Issues, stage, Severity.Error),
            PortValidator.Count(_session.Issues, stage, Severity.Warning));
    }

    public void DrawLeft() => _contents.Draw();

    public void DrawCanvas()
    {
        switch (_session.ActiveStage)
        {
            case StageId.ModInfo: _overview.DrawCanvas();  break;
            case StageId.Browse:  _browse.DrawCanvas();    break;
            case StageId.Build:   _buildView.DrawCanvas(); break;
            default:
                if (FilesSwitch.Draw(_files.Shown, "View what is picked on the left.", "View every file Build will write.") is { } files)
                    _files.Shown = files;
                if (_files.Shown)                              _files.Draw();
                else if (_structure.Shows(_session.Selection)) _structure.DrawCanvas();
                else if (AnimationItem is { } animation)  _animation.Draw(animation);
                else                                      _setup.Draw();
                break;
        }
    }

    /// <summary>The Set-up view's nodes ask for the room of three columns; the other views take what the panes leave.</summary>
    public float WantedCanvasWidth
        => _session.ActiveStage is not (StageId.ModInfo or StageId.Browse or StageId.Build)
           && (_files.Shown || (_structure.Shows(_session.Selection) ? _structure.ShowsNodes : AnimationItem == null && _setup.ShowsNodes))
            ? NodeCanvas.WantedWidth
            : 0;

    public void DrawInspector()
    {
        switch (_session.ActiveStage)
        {
            case StageId.ModInfo: _overview.DrawInspector();  break;
            case StageId.Browse:  _browse.DrawInspector();    break;
            case StageId.Build:   _buildView.DrawInspector(); break;
            default:
                if (_files.Shown)                              _files.DrawInspector();
                else if (_structure.PickedIn != null)          _inspector.Draw();   // a part picked in an option's view
                else if (_structure.Shows(_session.Selection)) _structure.DrawInspector();
                else if (AnimationItem is { } animation)  _animation.DrawInspector(animation);
                else                                      _inspector.Draw();
                break;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Status bar
    // ─────────────────────────────────────────────────────────────────────────

    public string PenumbraOffHint => "You can browse items, but building needs Penumbra.";
    public IReadOnlyList<PortIssue> Issues => _session.Issues;

    public string IssueSummary(int errors, int warnings) => BuildAdvice.Summary(_block, errors, warnings);
    public bool NotReady => _block != BuildBlock.None;

    public void DrawStatusIndicators()
    {
        if (_session.LiveStatus == null)
            ModJobItems.CancelButton(_host);
    }

    public (string Text, Vector4 Color)? StatusLine
        => (_session.LiveStatus ?? _host.Jobs.Status) is { } status ? (status.Text, LocalWidgets.SeverityColor(status.Severity)) : null;

    public float StatusRightWidth => Theme.S(150);

    public void DrawStatusRight()
    {
        float buildW = StatusRightWidth;
        Lu.AlignRight(buildW);
        var job = _builds.Running;
        if (job != null)
        {
            ImGui.ProgressBar(job.Progress.Fraction, new Vector2(buildW, 0), "Building");
            TourTargets.Mark(TourTargetIds.BuildButton);
            Lu.Tooltip(job.Progress.Current);
            return;
        }

        bool can = _block == BuildBlock.None;
        using (Lu.Disabled(!can))
        {
            bool buildClicked = Lu.PrimaryButton("Build mod", FontAwesomeIcon.Hammer, width: buildW);
            TourTargets.Mark(TourTargetIds.BuildButton);
            Lu.Tooltip(can ? "Build the mod into Penumbra's mod folder." : _blockReason);
            if (buildClicked)
                _buildView.AskBuild();
        }
    }
}