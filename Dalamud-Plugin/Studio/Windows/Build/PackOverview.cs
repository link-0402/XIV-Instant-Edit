using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The Overview of a mod window, for the modpack being built and for an open mod: the mod, then every
/// item, every group of options and (in an open mod) the files no item takes, as a grid of larger
/// tiles that open what they hold. Its inspector is the mod's details (<see cref="IModDetails"/>), then
/// what is in the mod. The grid is virtualised, so a mod with thousands of entries draws only what is in view.
/// </summary>
internal sealed class PackOverview
{
    private readonly PortSession _session;
    private readonly IContentsActions _actions;
    private readonly IModDetails _details;
    private readonly ContentsFolding _folding = new();
    private string _newTag = string.Empty;

    private enum CellKind { Item, Group, Root, AddItem, AddGroup }
    private sealed record Cell(CellKind Kind, PortItem? Item = null, ContentsGroup? Group = null, ContentsRow? Root = null);
    private sealed record GridRow(float Height, string? Text = null, FontAwesomeIcon Icon = default, Vector4 Color = default, string? Tooltip = null,
        bool IsHint = false, IReadOnlyList<Cell>? Cells = null);

    // The Other files part of the grid, laid out again only when its entries or the column count change.
    private IReadOnlyList<ResourceRoot>? _othersOf;
    private int _othersColumns;
    private (float Heading, float Tile) _othersHeights;
    private List<GridRow> _others = new();

    /// <param name="session">The items listed (an open mod's as the builder edits them).</param>
    public PackOverview(PortSession session, IContentsActions actions, IModDetails details)
    {
        _session = session;
        _actions = actions;
        _details = details;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Canvas
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawCanvas()
    {
        _actions.DrawOverviewHeader(new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(large: true)));
        ImGui.Spacing();
        if (!_actions.Ready)
        {
            _actions.DrawWaiting();
            return;
        }

        if (ImGui.BeginChild("##overview", new Vector2(-1, -1), false))
        {
            float width   = ImGui.GetContentRegionAvail().X;
            float spacing = ImGui.GetStyle().ItemSpacing.X;
            int columns   = Math.Max(1, (int)((width + spacing) / (Theme.T(290) + spacing)));
            var cardW     = (width - spacing * (columns - 1)) / columns;

            var rows = Layout(columns);
            VirtualRows.Draw(rows.Select(r => r.Height).ToList(), i => DrawRow(rows[i], cardW, spacing));
        }
        ImGui.EndChild();
        _actions.DropOnList();
    }

    private List<GridRow> Layout(int columns)
    {
        float headingH = ImGui.GetFrameHeightWithSpacing() + Theme.S(6);
        float cardH    = Tile.Height(detail: true);
        var rows = new List<GridRow>();

        var items = _session.Items;
        rows.Add(new GridRow(headingH, $"{_actions.OverviewItemsLabel}  ({items.Count})", FontAwesomeIcon.Boxes, Theme.Accent));
        if (_actions.ItemsNote is { } note)
            rows.Add(new GridRow(ImGui.GetTextLineHeightWithSpacing(), note, IsHint: true));
        AddCells(rows, items.Select(i => new Cell(CellKind.Item, Item: i)).Append(new Cell(CellKind.AddItem)).ToList(), columns, cardH);

        var groups = _actions.OverviewGroups;
        rows.Add(new GridRow(headingH, $"Option groups  ({groups.Count})", FontAwesomeIcon.ListUl, Theme.Accent,
            "Choices players pick in Penumbra. Anything outside an option is a default file."));
        AddCells(rows, groups.Select(g => new Cell(CellKind.Group, Group: g)).Append(new Cell(CellKind.AddGroup)).ToList(), columns, cardH);

        var others = _actions.OtherFiles;
        var tileH = Tile.Height(detail: false);
        if (!ReferenceEquals(_othersOf, others) || _othersColumns != columns || _othersHeights != (headingH, tileH))
        {
            _othersOf      = others;
            _othersColumns = columns;
            _othersHeights = (headingH, tileH);
            _others = new List<GridRow>();
            if (others.Count > 0)
            {
                _others.Add(new GridRow(headingH, $"Other files  ({others.Count})", FontAwesomeIcon.FolderOpen, Theme.Accent,
                    "Mod files not belonging to any item."));
                foreach (var section in others.GroupBy(r => r.Section).OrderBy(g => g.Key))
                {
                    var roots = section.ToList();
                    _others.Add(new GridRow(headingH, $"{ResourceKinds.SectionLabel(section.Key)}  ({roots.Count})", ResourceStyle.SectionIcon(section.Key), Theme.Muted));
                    AddCells(_others, roots.Select(r => new Cell(CellKind.Root, Root: new ContentsRow(ContentsRowKind.Root, Section: r.Section, Root: r))).ToList(),
                        columns, tileH);
                }
            }
        }
        rows.AddRange(_others);
        return rows;
    }

    private static void AddCells(List<GridRow> rows, List<Cell> cells, int columns, float height)
    {
        for (int i = 0; i < cells.Count; i += columns)
            rows.Add(new GridRow(height, Cells: cells.GetRange(i, Math.Min(columns, cells.Count - i))));
    }

    private void DrawRow(GridRow row, float cardW, float spacing)
    {
        if (row.Cells == null)
        {
            if (row.IsHint)
            {
                Lu.Hint(row.Text ?? string.Empty);
                return;
            }
            ImGui.Dummy(new Vector2(0, Theme.S(6)));
            Lu.Icon(row.Icon, row.Color);
            ImGui.SameLine();
            ImGui.TextColored(row.Color, row.Text ?? string.Empty);
            if (row.Tooltip != null)
                Lu.Tooltip(row.Tooltip);
            return;
        }

        var size = new Vector2(cardW, row.Height);
        for (int c = 0; c < row.Cells.Count; c++)
        {
            if (c > 0) ImGui.SameLine(0, spacing);
            var cell = row.Cells[c];
            switch (cell.Kind)
            {
                case CellKind.Item:  DrawItemCard(cell.Item!, size); break;
                case CellKind.Group: _actions.DrawGroupCard(cell.Group!, size); break;
                case CellKind.Root:  _actions.DrawTile(cell.Root!, size, 0, _actions.IsPicked(cell.Root!), _folding); break;
                case CellKind.AddItem:
                    if (DropZone.Draw("+item", _session.Items.Count == 0 ? "Add gear or a feature from the game" : "Add more from the game",
                            FontAwesomeIcon.Plus, size, null).Clicked)
                        _actions.AddFromGame();
                    _actions.DropOnList();
                    break;
                case CellKind.AddGroup:
                    if (DropZone.Draw("+group", "New option group", FontAwesomeIcon.FolderPlus, size, null).Clicked)
                        _actions.BeginNewGroup();
                    break;
            }
        }
    }

    private void DrawItemCard(PortItem item, Vector2 size)
    {
        var subject = item.Subject;
        var target  = new Target(TargetKind.Item, item.Key);
        var worst   = PortValidator.WorstUnder(_session.Issues, target);
        uint icon   = GameIcons.Of(subject);

        var badges = new List<Badge>();
        if (!item.HasWork)
            badges.Add(new Badge("not set up", Theme.Faint, "Not set up yet, so building will skip it."));

        var result = Tile.Draw(new TileSpec
        {
            Id        = $"item{item.Key}",
            Title     = subject.DisplayName,
            Subtitle  = $"{subject.KindLabel} · {subject.IdDisplay}",
            Detail    = item.Summary(withTextures: true),
            Icon      = GameIcons.Glyph(subject),
            IconColor = item.HasWork ? Theme.Accent : Theme.Muted,
            DrawThumb = icon != 0 ? side => GameIcons.Draw(icon, side) : null,
            Badges    = badges,
            Issue     = worst,
            IssueText = worst != null ? PortValidator.Describe(_session.Issues.Where(i => i.Target.IsWithin(target))) : null,
            Tooltip   = "Click to set it up.",
        }, size);

        if (result.Clicked)
            _actions.Pick(new ContentsRow(ContentsRowKind.Item, Item: item), fromKeys: false);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Inspector: the mod's details
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawInspector()
    {
        Lu.SectionHeader("Mod");
        Lu.Tooltip(_details.SavedHint);

        string name = _details.Get(ModDetail.Name);
        bool renamed = Lu.LabeledInput("Name", "##ModName", ref name, 128, _details.NameHint, _details.NameHelp);
        // The build tour points here, in the draft's window only.
        if (_details is DraftDetails)
            TourTargets.Mark(TourTargetIds.BuildName);
        if (renamed)
            _details.Set(ModDetail.Name, name);

        Lu.Label("Description");
        string description = _details.Get(ModDetail.Description);
        if (ImGui.InputTextMultiline("##ModDescription", ref description, 8192,
                new Vector2(-1, ImGui.GetTextLineHeight() * 6 + ImGui.GetStyle().FramePadding.Y * 2)))
            _details.Set(ModDetail.Description, description);
        if (string.IsNullOrEmpty(description))
            Lu.Tooltip("This mod has no description.");

        string author = _details.Get(ModDetail.Author), version = _details.Get(ModDetail.Version), website = _details.Get(ModDetail.Website);
        if (Lu.LabeledInput("Author", "##ModAuthor", ref author, 128, "", _details.SharedHelp))
            _details.Set(ModDetail.Author, author);
        if (Lu.LabeledInput("Version", "##ModVersion", ref version, 32, "1.0", _details.SharedHelp, Theme.S(120)))
            _details.Set(ModDetail.Version, version);
        if (Lu.LabeledInput("Website", "##ModWebsite", ref website, 256, "https://", _details.SharedHelp))
            _details.Set(ModDetail.Website, website);

        if (_details.Tags is { } tags)
            DrawTags(tags);

        ImGui.Spacing();
        ImGui.Spacing();
        _actions.DrawSummary();
    }

    private void DrawTags(IReadOnlyList<string> tags)
    {
        Lu.Label("Tags", "Tags used to filter mods in Penumbra.");
        string? remove = null;
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        for (int i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            float w = ImGui.CalcTextSize(tag).X + Theme.S(28);
            if (i > 0)
            {
                ImGui.SameLine();
                if (ImGui.GetCursorPosX() + w > right)
                {
                    ImGui.NewLine();
                    ImGui.SetCursorPosX(Theme.LabelWidth);
                }
            }
            ImGui.PushID(i);
            ImGui.PushStyleColor(ImGuiCol.Button, Theme.Accent with { W = 0.18f });
            if (ImGui.SmallButton($"{tag}  ×"))
                remove = tag;
            ImGui.PopStyleColor();
            Lu.Tooltip("Remove this tag");
            ImGui.PopID();
        }
        if (tags.Count > 0)
        {
            ImGui.NewLine();
            ImGui.SetCursorPosX(Theme.LabelWidth);
        }
        ImGui.SetNextItemWidth(Theme.S(160));
        bool enter = ImGui.InputTextWithHint("##newtag", "New tag", ref _newTag, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if ((enter || ImGui.SmallButton("Add tag")) && _newTag.Trim().Length > 0)
        {
            _details.SetTags(tags.Append(_newTag.Trim()).ToList());
            _newTag = string.Empty;
        }
        if (remove != null)
            _details.SetTags(tags.Where(t => t != remove).ToList());
    }

    /// <summary>One line of a summary: an icon and a text.</summary>
    public static void Row(FontAwesomeIcon icon, string text)
    {
        Lu.Icon(icon, Theme.Muted);
        ImGui.SameLine(Theme.S(28));
        ImGui.TextUnformatted(text);
    }
}
