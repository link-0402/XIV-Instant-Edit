using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The centre of the Set-up view: the item picked on the left, under a header of its own, as nodes
/// (<see cref="SetupNodes"/>): its race models, the materials their meshes use, the textures those read,
/// its metadata and its effect. Dropping files on a node sets what it is made from; the add nodes and
/// the "+ Texture slot" rows add races, materials and texture slots; the inspector on the right shows
/// the selected node in full.
/// </summary>
internal sealed class ItemSetupView
{
    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly PortEditor _editor;
    private readonly SetupNodes _nodes;

    public ItemSetupView(StudioHost host, PortSession session, PortEditor editor, SetupNodes nodes)
    {
        _host    = host;
        _session = session;
        _editor  = editor;
        _nodes   = nodes;
    }

    /// <summary>Whether nodes are drawn now: the page then asks for the room of three columns.</summary>
    public bool ShowsNodes => _session.Loaded && _session.CurrentItem != null;

    public void Draw()
    {
        if (!_session.Loaded)
        {
            Lu.Hint("Loading game items");
            return;
        }

        var item = _session.CurrentItem;
        if (item == null)
        {
            Lu.Icon(FontAwesomeIcon.ArrowLeft, Theme.Muted);
            ImGui.SameLine();
            Lu.HintWrapped(_session.Items.Count == 0
                ? "Nothing in the modpack yet. Add gear or a character feature from the game."
                : "Select an item on the left to set it up.");
            return;
        }

        var scene = _nodes.ForItem(item);
        DrawHeader(item, scene);
        ImGui.Spacing();
        if (item.Subject.MultiRace && item.Models.Count == 0)
            Lu.HintWrapped("No model files yet. Only materials and textures will be replaced.");

        // The canvas takes gear dragged out of the item browser (a mod's window adds items from its own list).
        _nodes.Draw(scene, item, () =>
        {
            if (!_session.ForMod && SubjectDrop.Target() is { } subject)
                _session.AddItem(subject);
        });
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Header
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawHeader(PortItem item, NodeScene scene)
    {
        var subject = item.Subject;
        var target  = new Target(TargetKind.Item, item.Key);

        var badges = new List<Badge>();
        if (!item.HasWork)
            badges.Add(new Badge("not set up", Theme.Faint, "Not set up yet, so building will skip it."));
        badges.With(PackPlaceUi.PlaceBadge(_session, _session.PlaceOf(item), PackPlace.Default));
        badges.With(Panels.ItemBrowserPanel.SharedModelBadge(_host.GameData, subject));

        var actions = new List<TileAction>();
        if (_nodes.Canvas.AnyUnfolded(scene) is { } unfolded)
            actions.Add(new TileAction(unfolded ? FontAwesomeIcon.CompressArrowsAlt : FontAwesomeIcon.ExpandArrowsAlt, unfolded ? "Fold all" : "Unfold all",
                () => _nodes.Canvas.FoldAll(scene, unfolded)));
        if (!_session.ForMod)
            actions.Add(new TileAction(FontAwesomeIcon.Trash, "Remove from the modpack (keeps its set-up)", () => _editor.AskRemoveItem(item), Theme.Bad));

        var worst = PortValidator.WorstUnder(_session.Issues, target);
        uint icon = GameIcons.Of(subject);
        var result = Tile.Draw(new TileSpec
        {
            Id        = "header",
            Title     = subject.DisplayName,
            Subtitle  = $"{subject.KindLabel} · {subject.IdDisplay}",
            Detail    = item.Summary(withTextures: true),
            Icon      = GameIcons.Glyph(subject),
            IconColor = Theme.Accent,
            DrawThumb = icon != 0 ? side => GameIcons.Draw(icon, side) : null,
            Badges    = badges,
            Actions   = actions,
            Large     = true,
            Selected  = _session.Selection == target,
            Issue     = worst,
            IssueText = worst != null ? IssuesText(target) : null,
            Tooltip   = $"Materials: {subject.MaterialFolder(subject.BaseRace)}\nTextures: {subject.TextureFolder}",
        }, new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(large: true)));

        if (result.Clicked)
        {
            _session.Selection = target;
            _nodes.ClearPick();
        }
        if (!_session.ForMod && SubjectDrop.Target() is { } dropped)
            _session.AddItem(dropped);
    }

    private string IssuesText(Target target)
        => string.Join("\n", _session.Issues.Where(i => i.Target.IsWithin(target)).Select(i => i.Message));
}
