using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.UI;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// The options of a combining or IMC group in the group's inspector: name, order, default pick and, for an IMC group, the
/// item it is about and the parts each option switches.
/// </summary>
/// <param name="flush">Writes the items' pending edits: they name a combination by where it is, so they go first when that changes.</param>
internal sealed class GroupChoicesPanel(ModEditor editor, ModSession session, Action<string> addOption, Action flush)
{
    private readonly ImcItemPanel _item = new(editor.Host.GameData);
    private readonly DescriptionButton _descriptions = new();

    // The option being renamed in its row.
    private (string Group, int Index)? _renaming;
    private string _name = string.Empty;
    private bool _focus;

    private (PenumbraModMeta, int, string)? _lookFor;
    private JObject? _look;

    public void Draw(PenumbraModMeta meta, ModGroupView group, Action<int> defaultPick)
    {
        ImGui.PushID("choices");
        if (group.Type == ModGroupType.Imc)
            _item.Draw(meta.ImcOf(group.Id), meta.ImcFlag(group.Id, "AllVariants"), meta.ImcFlag(group.Id, "OnlyAttributes"),
                imc => session.SetImcOf(group.Id, imc), on => session.SetImcFlag(group.Id, "AllVariants", on), on => session.SetImcFlag(group.Id, "OnlyAttributes", on));
        if (group.Type == ModGroupType.Imc && ItemLook(meta, group.Id) is { } look)
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Palette, "Use the item's look"))
                session.UseItemLook(group.Id, look);
            Lu.Tooltip("This group hides the material and effects the mod gives the item.");
            ImGui.Spacing();
        }

        Lu.SectionHeader($"Options ({group.Options.Count})");
        foreach (var option in group.Options)
        {
            ImGui.PushID(option.Index);
            defaultPick(option.Index);
            ImGui.SameLine();
            DrawRow(meta, group, option);
            if (group.Type == ModGroupType.Imc)
                DrawParts(meta, group, option.Index);
            ImGui.PopID();
        }
        ImGui.Spacing();
        var why = PenumbraModMeta.WhyNoNewChoice(group);
        if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Add option", why, enabled: why == null))
            addOption(group.Id);
        ImGui.PopID();
    }

    /// <summary>The group's item with the look the mod gives it, null when there is none to take; worked out once per change, as it reads the game's IMC file.</summary>
    private JObject? ItemLook(PenumbraModMeta meta, string groupId)
    {
        if (_lookFor == (meta, meta.Revision, groupId))
            return _look;
        _lookFor = (meta, meta.Revision, groupId);
        return _look = ImcGroupLook.InMod(meta, groupId, imc => ImcGroupLook.GameRows(editor.Host.GameData, imc));
    }

    private void DrawRow(PenumbraModMeta meta, ModGroupView group, ModOptionView option)
    {
        var place = (group.Id, option.Index);
        float button = ImGui.GetFrameHeight(), gap = ImGui.GetStyle().ItemSpacing.X;
        float width = Math.Max(Theme.S(60), ImGui.GetContentRegionAvail().X - (button + gap) * 5);
        if (_renaming == place)
        {
            ImGui.SetNextItemWidth(width);
            if (_focus)
                ImGui.SetKeyboardFocusHere();
            ImGui.InputText("##name", ref _name, 128);
            if (!_focus && ImGui.IsItemDeactivated())
            {
                _renaming = null;
                if (ImGui.IsItemDeactivatedAfterEdit())
                    Rename(group, option);
            }
            _focus = false;
        }
        else if (ImGui.Selectable($"{ResourceStyle.Fit(option.Name, width)}##option", false, ImGuiSelectableFlags.None, new Vector2(width, button)))
        {
            _renaming = place;
            _name = option.Name;
            _focus = true;
        }
        else
            Lu.Tooltip($"{option.Name}\nClick to rename.");

        ImGui.SameLine();
        if (_descriptions.Draw(place, meta.ChoiceDescription(group.Id, option.Index), out var description))
            session.SetChoiceDescription(group.Id, option.Index, description);
        bool can = editor.CanMove(out var busy);
        ImGui.SameLine();
        if (Lu.GhostIconButton("up", FontAwesomeIcon.ArrowUp, can ? "Move up" : busy, can && option.Index > 0))
            Move(-1);
        ImGui.SameLine();
        if (Lu.GhostIconButton("down", FontAwesomeIcon.ArrowDown, can ? "Move down" : busy, can && option.Index < group.Options.Count - 1))
            Move(1);
        ImGui.SameLine();
        if (Lu.GhostIconButton("remove", FontAwesomeIcon.Trash, group.Type == ModGroupType.Combining ? "Remove, with every combination it is in" : "Remove"))
        {
            flush();
            session.RemoveChoice(group.Id, option.Index);
        }

        void Move(int delta)
        {
            flush();
            editor.MoveChoice(group.Id, option.Index, delta);
        }
    }

    private void Rename(ModGroupView group, ModOptionView option)
    {
        var name = _name.Trim();
        if (group.Options.Any(o => o.Index != option.Index && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
            session.Notify($"{group.Name} already has an option called {name}.", Severity.Warning);
        else if (name != option.Name)
            session.RenameChoice(group.Id, option.Index, name);
    }

    /// <summary>The parts an option switches.</summary>
    private void DrawParts(PenumbraModMeta meta, ModGroupView group, int index)
    {
        ImGui.Indent(Theme.S(28));
        if (meta.PartsOf(group.Id, index) is { } parts)
            ImcItemPanel.Parts(parts, meta.OtherParts(group.Id, index), set => session.SetPartsOf(group.Id, index, set));
        else
            ImGui.TextColored(Theme.Muted, "Turns the whole group off.");
        ImGui.Unindent(Theme.S(28));
    }
}
