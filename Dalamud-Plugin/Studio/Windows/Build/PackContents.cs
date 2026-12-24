using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Game.ClientState.Keys;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The left pane of a mod window, for the modpack being built and for an open mod: the mod on top, then
/// what is in it, laid out the way the mod is (its default files, then each group with its options,
/// every item under the place it goes into) or item by item. Picking a tile opens what it holds in the
/// centre. The list is virtualised, so a mod with thousands of options draws only what is in view; the
/// mode (<see cref="IContentsActions"/>) says what is listed and what its tiles do.
/// </summary>
internal sealed class PackContents
{
    private readonly IContentsActions _actions;
    private readonly ContentsFolding _folding = new();
    private readonly ContentsRowCache _cache = new();
    private string _filter = string.Empty;

    /// <summary>A row the arrow keys moved to, kept in view on the next frame.</summary>
    private int _keyboardTo = -1;

    public PackContents(IContentsActions actions) => _actions = actions;

    /// <summary>What the filter box holds, for a centre that narrows with the list.</summary>
    public string Filter => _filter.Trim();

    public void Draw()
    {
        _actions.DrawModTile(new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(detail: true)));
        ImGui.Spacing();
        if (!_actions.Ready)
        {
            _actions.DrawWaiting();
            return;
        }

        DrawModeSwitch();
        if (_actions.ShowFilter)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##filter", _actions.FilterHint, ref _filter, 256);
            ImGui.Spacing();
        }

        // The whole list takes drops, so there is somewhere to aim at even when the mod is empty.
        if (ImGui.BeginChild("##contents", new Vector2(-1, -ImGui.GetFrameHeightWithSpacing()), false))
            DrawRows();
        ImGui.EndChild();
        _actions.DropOnList();
        _actions.DrawMenus();

        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float w = (ImGui.GetContentRegionAvail().X - spacing) * 0.5f;
        bool addFromGame = Lu.IconTextButton(FontAwesomeIcon.Tshirt, "Add from game", _actions.AddFromGameHelp, w);
        // The build tour points here; a mod's own window marks nothing.
        if (_actions is DraftContentsActions)
            TourTargets.Mark(TourTargetIds.BuildAddFromGame);
        if (addFromGame)
            _actions.AddFromGame();
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.FolderPlus, "New group", "Create an option group where players pick one or more options.", w))
            _actions.BeginNewGroup();
    }

    /// <summary>Two halves: list the mod the way it is laid out, or item by item.</summary>
    private void DrawModeSwitch()
    {
        bool byOption = _actions.ByOption;
        float spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        float w = (ImGui.GetContentRegionAvail().X - spacing) * 0.5f;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, ImGui.GetStyle().ItemSpacing.Y));
        if (Half(FontAwesomeIcon.ListUl, "By option", byOption, w, _actions.ByOptionHelp))
            _actions.ByOption = true;
        ImGui.SameLine();
        if (Half(FontAwesomeIcon.Tshirt, "By item", !byOption, w, _actions.ByItemHelp))
            _actions.ByOption = false;
        ImGui.PopStyleVar();
        ImGui.Spacing();

        static bool Half(FontAwesomeIcon icon, string label, bool active, float width, string help)
        {
            ImGui.PushStyleColor(ImGuiCol.Button,        active ? Theme.Accent with { W = 0.35f } : Theme.Band);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Theme.Accent with { W = active ? 0.45f : 0.2f });
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  Theme.Accent with { W = 0.55f });
            ImGui.PushStyleColor(ImGuiCol.Text,          active ? new Vector4(1, 1, 1, 1) : Theme.Muted);
            bool clicked = Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(icon, $"{label}##contentsmode", new Vector2(width, 0));
            ImGui.PopStyleColor(4);
            Lu.Tooltip(help);
            return clicked && !active;
        }
    }

    private void DrawRows()
    {
        var filter = _filter.Trim();
        var rows = _actions.Rows(filter, _folding, _cache);
        _actions.Marks.Show(rows);
        if (rows.Count == 0)
        {
            _actions.DrawEmpty(filter.Length > 0);
            return;
        }

        int reveal = _actions.RevealIndex(rows);
        bool keepInView = false;
        if (reveal < 0 && _keyboardTo >= 0 && _keyboardTo < rows.Count)
        {
            reveal = _keyboardTo;
            keepInView = true;
        }
        _keyboardTo = -1;

        float width = ImGui.GetContentRegionAvail().X;
        float step  = Theme.T(16);
        var heights = rows.Select(r => r.Kind switch
        {
            ContentsRowKind.Section or ContentsRowKind.Heading => ImGui.GetFrameHeight() + Theme.S(4),
            ContentsRowKind.Note                               => ImGui.GetTextLineHeightWithSpacing(),
            ContentsRowKind.Item                               => Tile.Height(detail: true),
            _                                                  => Tile.Height(detail: false),
        }).ToList();
        VirtualRows.Draw(heights, i =>
        {
            var row = rows[i];
            switch (row.Kind)
            {
                case ContentsRowKind.Section:
                    DrawHeader(ContentsFolding.SectionKey(row.Section), $"{ResourceKinds.SectionLabel(row.Section)}  ({row.Count})",
                        ResourceStyle.SectionIcon(row.Section), width);
                    break;
                case ContentsRowKind.Heading:
                    bool items = row.Text == ContentsRows.ItemsHeading;
                    DrawHeader(items ? ContentsFolding.ItemsHeading : ContentsFolding.OtherHeading, $"{row.Text}  ({row.Count})",
                        items ? FontAwesomeIcon.Tshirt : FontAwesomeIcon.FolderOpen, width);
                    break;
                case ContentsRowKind.Note:
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + step * row.Depth + Theme.T(8));
                    ImGui.TextColored(Theme.Faint, row.Text ?? string.Empty);
                    break;
                default:
                    _actions.DrawTile(row, new Vector2(width, heights[i]), step * row.Depth, _actions.IsPicked(row) || _actions.Marks.Has(row), _folding);
                    break;
            }
        }, reveal, keepInView);
        _actions.DrawAfterRows();
        RunShortcut(rows);

        // Up and down move between tiles while the list has focus.
        if (ImGui.IsWindowFocused() && !ImGui.IsAnyItemActive()
            && (ImGui.IsKeyPressed(ImGuiKey.DownArrow) || ImGui.IsKeyPressed(ImGuiKey.UpArrow)))
        {
            int dir = ImGui.IsKeyPressed(ImGuiKey.DownArrow) ? 1 : -1;
            int current = rows.FindIndex(_actions.IsPicked);
            for (int i = current < 0 ? (dir > 0 ? 0 : rows.Count - 1) : current + dir; i >= 0 && i < rows.Count; i += dir)
            {
                if (rows[i].Kind is ContentsRowKind.Item or ContentsRowKind.Root or ContentsRowKind.Place or ContentsRowKind.Group or ContentsRowKind.Part)
                {
                    _actions.Marks.Click(rows[i], ctrl: false, shift: false);
                    _actions.Pick(rows[i], fromKeys: true);
                    _keyboardTo = i;
                    break;
                }
            }
        }
    }

    /// <summary>F2, Delete and Ctrl+D, C, X and V act on the picked row while the list has the focus and nothing is held, typed or open.</summary>
    private void RunShortcut(List<ContentsRow> rows)
    {
        if (_actions.Keys is not { } keys || !ImGui.IsWindowFocused() || ReadOnlyUi.Active || ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive()
            || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        ContentsCommand? command = null;
        if (!keys.Ctrl && !keys.Shift && !keys.Alt)
            command = keys.Pressed(ImGuiKey.F2, VirtualKey.F2) ? ContentsCommand.Rename
                    : keys.Pressed(ImGuiKey.Delete, VirtualKey.DELETE) ? ContentsCommand.Remove : null;
        else if (keys.Ctrl && !keys.Shift && !keys.Alt)
            command = keys.Pressed(ImGuiKey.D, VirtualKey.D, ctrl: true) ? ContentsCommand.Duplicate
                    : keys.Pressed(ImGuiKey.C, VirtualKey.C, ctrl: true) ? ContentsCommand.Copy
                    : keys.Pressed(ImGuiKey.X, VirtualKey.X, ctrl: true) ? ContentsCommand.Cut
                    : keys.Pressed(ImGuiKey.V, VirtualKey.V, ctrl: true) ? ContentsCommand.Paste : null;
        if (command is { } run && (_actions.Marks.Marked.FirstOrDefault() ?? rows.Find(_actions.IsPicked)) is { } row)
            _actions.Run(row, run);
    }

    private void DrawHeader(string key, string label, FontAwesomeIcon icon, float width)
    {
        if (HeaderRow(key, label, icon, _folding.IsFolded(key), width))
            _folding.Toggle(key);
    }

    /// <summary>A header line that folds what is under it: arrow, icon, label and a rule. True when clicked.</summary>
    private static bool HeaderRow(string id, string label, FontAwesomeIcon icon, bool folded, float width)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##section", new Vector2(width, ImGui.GetFrameHeight()));
        bool hot = ImGui.IsItemHovered();
        ImGui.PopID();

        var draw = ImGui.GetWindowDrawList();
        var color = hot ? Theme.Accent : Theme.Muted;
        float h = ImGui.GetFrameHeight();
        Tile.DrawIcon(draw, folded ? FontAwesomeIcon.CaretRight : FontAwesomeIcon.CaretDown, pos, new Vector2(Theme.S(14), h), color);
        Tile.DrawIcon(draw, icon, pos + new Vector2(Theme.S(16), 0), new Vector2(Theme.S(18), h), color);
        draw.AddText(pos + new Vector2(Theme.S(40), (h - ImGui.GetTextLineHeight()) * 0.5f), ImGui.GetColorU32(color), label);
        float lineX = pos.X + Theme.S(46) + ImGui.CalcTextSize(label).X;
        if (lineX < pos.X + width)
            draw.AddLine(new Vector2(lineX, pos.Y + h * 0.5f), new Vector2(pos.X + width, pos.Y + h * 0.5f), ImGui.GetColorU32(Theme.TileBorder));
        return clicked;
    }
}
