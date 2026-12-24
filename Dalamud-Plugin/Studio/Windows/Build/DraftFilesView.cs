using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The Files half of the build window's Set-up view: every file Build will write as nodes, whatever is picked on
/// the left, which only marks its files. Nothing here changes the pack; "Go to" opens the part a file is made from.
/// The plan is worked out on a worker (<see cref="BuildFilesState"/>), only while this half is shown.
/// </summary>
internal sealed class DraftFilesView
{
    private const string MenuId = "##buildfilesmenu";

    private readonly PortSession _session;
    private readonly NodeCanvas _canvas;
    private readonly BuildFilesState _state = new();
    private NodeScene? _scene;
    private string? _selected;
    private string? _menuCard;
    private bool _openMenu;
    private System.Exception? _logged;

    /// <summary>The pick whose first file was last brought into view.</summary>
    private string? _shownPick;

    public DraftFilesView(StudioHost host, PortSession session)
    {
        _session = session;
        _canvas  = new NodeCanvas(host.Configuration);
    }

    /// <summary>Whether the Files half is shown; it stays on while the pick on the left changes.</summary>
    public bool Shown { get; set; }

    private NodePlace PlaceOf(string place) => SetupSceneBuilder.PlaceOf(_session, place);

    public void Draw()
    {
        // A "Go to" naming a part (an issue, a report row) opens it in the set-up; a pick on the left only marks.
        if (_session.PendingReveal is { } reveal)
        {
            if (BuildFilePlan.LeavesFiles(reveal))
            {
                Shown = false;
                return;
            }
            _session.TakeScrollRequest(reveal);
        }

        _state.Refresh(_session.Revision, () => new BuildFilesInput(
            _session.Items.Select(_session.ItemRequest).OfType<ItemBuildRequest>().ToList(),
            _session.Groups.Select(group => group.Clone()).ToList(), _session.ExtrasOf(PackPlace.Default).Clone()));
        if (_state.Failure is { } failure && !ReferenceEquals(failure, _logged))
        {
            _logged = failure;
            StudioServices.Log.Warning(failure, "[Studio] Could not list the files of the build");
        }
        _scene = _state.Scene(_session.Selection, PlaceOf);
        if (_scene == null || _state.Failure != null)
        {
            Lu.HintWrapped(_state.Note ?? BuildFilesState.Failed);
            return;
        }

        var scene = _scene;
        if (scene.Find(_selected) == null)
            _selected = null;

        // A new pick on the left: its first file comes into view.
        var pick = _state.PickKey;
        if (_shownPick != pick)
        {
            _shownPick = pick;
            if (BuildFilePlan.FirstMarked(scene) is { } marked)
                _canvas.ScrollTo(marked);
        }

        if (NodeHeader.Draw(_canvas, scene, new NodeHeaderSpec("Every file Build will write") { Detail = BuildFilePlan.CountText(scene.Cards.Count) }))
            _selected = null;

        var result = _canvas.Draw("##buildfiles", scene, _selected, card => SpecFor(card, scene), null, scene.Note);
        if ((result.Clicked ?? result.Navigated) is { } picked)
            _selected = picked;
        if (scene.Find(result.DoubleClicked) is { } twice && scene.Children(twice).Any())
            _canvas.SetFolded(scene, twice, !_canvas.IsFolded(scene, twice));
        if ((result.RightClicked ?? result.Menu) is { } menu)
        {
            _selected = menu;
            _menuCard = menu;
            _openMenu = true;
        }
        if (result.BackgroundClicked)
            _selected = null;

        if (_openMenu)
        {
            ImGui.OpenPopup(MenuId);
            _openMenu = false;
        }
        DrawMenu(scene);
    }

    /// <summary>A node: its kind's icon, red when Build skips it. It takes no drop and starts no drag.</summary>
    private NodeSpec? SpecFor(NodeCard card, NodeScene scene)
    {
        if (card.Tag is not PlannedFile file)
            return null;
        var kind = Models.Resources.ResourceKinds.FromGamePath(file.GamePath);
        return new NodeSpec
        {
            Chips     = NodeChips.For(card, scene, _canvas.State),
            Icon      = ResourceStyle.Icon(kind),
            IconColor = ResourceStyle.OriginColor(file.Skip != null ? Models.Resources.OriginKind.Missing : Models.Resources.OriginKind.ModFile),
            Tooltip   = $"{file.Rel}\n{file.GamePath}",
        };
    }

    private void DrawMenu(NodeScene scene)
    {
        if (!ImGui.BeginPopup(MenuId))
            return;
        if (scene.Find(_menuCard) is not { Tag: PlannedFile file } card)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextColored(Theme.Muted, card.Title);
        ImGui.Separator();
        foreach (var item in NodeActions.For(card, scene, _canvas.State))
        {
            var label = NodeActions.Label(item);
            switch (item.Action)
            {
                case NodeAction.Separator:
                    ImGui.Separator();
                    break;
                case NodeAction.CopyGamePath:
                    if (ImGui.MenuItem(label))
                        ImGui.SetClipboardText(file.GamePath);
                    break;
                case NodeAction.GoTo:
                    if (ImGui.MenuItem(label))
                        GoTo(file);
                    break;
                case NodeAction.Fold or NodeAction.Unfold:
                    if (ImGui.MenuItem(label))
                        _canvas.SetFolded(scene, card, item.Action == NodeAction.Fold);
                    break;
            }
        }
        ImGui.EndPopup();
    }

    /// <summary>Leaves the Files half for the item a file is set up in, with its part picked, as the issue list goes to a part.</summary>
    private void GoTo(PlannedFile file)
    {
        Shown = false;
        _session.Focus(BuildFilePlan.GoTo(file, _session.FindItem(file.Item)?.Materials.Count ?? 0));
    }

    /// <summary>The inspector of the Files half: where the file picked is written, and the way to the part it is made from.</summary>
    public void DrawInspector()
    {
        if (_scene?.Find(_selected) is not { Tag: PlannedFile file } card)
        {
            Lu.HintWrapped("Select a file to see where Build writes it.");
            return;
        }

        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(card.Title);
        ImGui.Separator();
        ImGui.Spacing();
        foreach (var (label, value, problem) in BuildFilePlan.Rows(file, _session.Label))
        {
            if (!problem)
            {
                Lu.LabeledValue(label, value);
                continue;
            }
            Lu.Label(label);
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.Bad, value);
            ImGui.PopTextWrapPos();
        }
        ImGui.Spacing();
        if (Lu.IconTextButton(FontAwesomeIcon.ArrowRight, $"Go to {file.ItemName}", "Open the part this file is made from."))
            GoTo(file);
    }
}
