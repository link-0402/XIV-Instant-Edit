using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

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

    private int _validatedRevision = -1;
    private readonly Stopwatch _sinceValidated = new();
    private bool _penumbraAvailable;
    private bool _openReset;

    public DraftPage(StudioHost host, TextureThumbnailCache thumbnails)
    {
        _host    = host;
        _session = host.Pack;
        _builds  = host.Builds;

        var textures = new TextureSlotEditor(_session, thumbnails);
        _editor    = new PortEditor(host, _session);
        var nodes  = new SetupNodes(host, _session, thumbnails, textures, _editor);
        _structure = new PackStructureView(_session, nodes);
        var contents = new DraftContentsActions(host, _session, _editor, _structure, thumbnails);
        _contents  = new PackContents(contents);
        _overview  = new PackOverview(_session, contents, new DraftDetails(_session, host.Configuration));
        _setup     = new ItemSetupView(host, _session, _editor, nodes);
        _inspector = new ModelInspector(host, _session, textures, _editor);
        _browse    = new BrowsePanel(host, _session);
        _buildView = new BuildView(host, _session, _builds);
        _animation = new AnimationSetupView(_session, _editor);
        _fitPopup  = new DyeableFitPopup(_session, thumbnails);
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
        return true;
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

    public void Flush() => _session.Flush();

    public void DrawPopups()
    {
        _editor.DrawPopups();
        _structure.DrawPopups();
        DrawResetPopup();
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
         + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X * 2;

    public void DrawToolbarButtons()
    {
        if (Lu.IconTextButton(FontAwesomeIcon.FileImport, "File Stash",
                "Extracts models and textures from a Sims 4 .package or Unity .unitypackage."))
            _host.TogglePackageImport();

        ImGui.SameLine();
        bool empty = _session.Items.Count == 0 && string.IsNullOrWhiteSpace(_session.ModName);
        using (Lu.Disabled(empty || _builds.IsRunning))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.File, "Start over",
                    empty
                        ? "The modpack is already empty."
                        : "Start an empty modpack. Any previously built mod stays in Penumbra."))
                _openReset = true;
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
            ImGui.TextUnformatted($"Remove all {_session.Items.Count} item(s) and start a new mod?");
            ImGui.TextColored(Theme.Muted, "The name and description will be cleared. Any built mod stays in Penumbra.");
            ImGui.TextColored(Theme.Bad, "Item set-ups cannot be restored.");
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
                if (_structure.Shows(_session.Selection)) _structure.DrawCanvas();
                else if (AnimationItem is { } animation)  _animation.Draw(animation);
                else                                      _setup.Draw();
                break;
        }
    }

    /// <summary>The Set-up view's nodes ask for the room of three columns; the other views take what the panes leave.</summary>
    public float WantedCanvasWidth
        => _session.ActiveStage is not (StageId.ModInfo or StageId.Browse or StageId.Build)
           && (_structure.Shows(_session.Selection) ? _structure.ShowsNodes : AnimationItem == null && _setup.ShowsNodes)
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
                if (_structure.Shows(_session.Selection)) _structure.DrawInspector();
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

    public string IssueSummary(int errors, int warnings)
        => _session.Items.Count == 0 ? "Nothing in the modpack"
         : !_session.Items.Exists(i => i.HasWork) ? "Nothing set up yet"
         : errors + warnings == 0 ? "Ready to build"
         : $"{errors} error(s), {warnings} warning(s)";

    public void DrawStatusIndicators() { }

    public (string Text, Vector4 Color)? StatusLine
        => _session.LiveStatus is { } status ? (status.Text, LocalWidgets.SeverityColor(status.Severity)) : null;

    public float StatusRightWidth => Theme.S(150);

    public void DrawStatusRight()
    {
        float buildW = StatusRightWidth;
        Lu.AlignRight(buildW);
        var job = _builds.Running;
        if (job != null)
        {
            ImGui.ProgressBar(job.Progress.Fraction, new Vector2(buildW, 0), "Building");
            Lu.Tooltip(job.Progress.Current);
            return;
        }

        bool can = _builds.CanBuild(out var reason);
        using (Lu.Disabled(!can))
        {
            bool buildClicked = Lu.PrimaryButton("Build mod", FontAwesomeIcon.Hammer, width: buildW);
            Lu.Tooltip(can ? "Build the mod into Penumbra's mod folder." : reason);
            if (buildClicked)
                _builds.Start();
        }
    }
}