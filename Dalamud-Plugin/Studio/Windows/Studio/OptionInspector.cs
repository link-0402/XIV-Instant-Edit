using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// The inspector for the mod's structure: one option (or the default files) — its name and
/// description as Penumbra shows them, whether it is in use, what it carries — or one group with
/// its options. Names and descriptions are written into meta.json when the field is left.
/// </summary>
internal sealed class OptionInspector
{
    private readonly StudioHost _host;
    private readonly ModEditor _editor;
    private readonly ModSession _session;
    private readonly ResourceActions _actions;

    // The text being edited, and what it belongs to; taken from meta.json again whenever that changes.
    private string _editingKey = string.Empty;
    private int _editingRevision = -1;
    private string _name = string.Empty;
    private string _description = string.Empty;

    public OptionInspector(ModEditor editor, ModSession session, ResourceActions actions)
    {
        _host  = editor.Host;
        _editor = editor;
        _session = session;
        _actions = actions;
    }

    /// <summary>Takes the fields from meta.json when another thing is picked, or meta.json changed while they are not being typed in.</summary>
    private void Sync(PenumbraModMeta meta, string key, string name, string description)
    {
        if (_editingKey == key && (_editingRevision == meta.Revision || ImGui.IsAnyItemActive()))
            return;
        _editingKey      = key;
        _editingRevision = meta.Revision;
        _name            = name;
        _description     = description;
    }

    public void DrawOption(OptionRef option)
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta;
        if (!meta.OptionExists(option))
        {
            Lu.Hint("This option is no longer in the mod.");
            return;
        }
        var group = option.IsDefault ? null : meta.FindGroupView(option.Group);
        var root = _session.Graph.OptionRoot(option);
        bool named = group is { Type: ModGroupType.Single or ModGroupType.Multi };
        Sync(meta, $"opt:{option.Serialize()}", meta.OptionName(option), meta.OptionDescription(option));

        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(option.IsDefault ? "Default files" : meta.OptionName(option));
        ImGui.TextColored(Theme.Muted, option.IsDefault ? "Always in use while the mod is enabled." : $"Option in {group?.Name}");
        ImGui.Separator();
        ImGui.Spacing();

        if (named)
        {
            Lu.SectionHeader("Option");
            Lu.Tooltip("Saved when you leave the field.");
            Lu.Label("Name");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputText("##optname", ref _name, 128);
            if (ImGui.IsItemDeactivatedAfterEdit() && _name.Trim().Length > 0 && _name.Trim() != meta.OptionName(option))
            {
                if (group!.Options.Any(o => o.Ref != option && string.Equals(o.Name, _name.Trim(), System.StringComparison.OrdinalIgnoreCase)))
                    _session.Notify($"{group.Name} already has an option called {_name.Trim()}.", Severity.Warning);
                else
                    _session.RenameOption(option, _name);
            }

            Lu.Label("Description", "Shown in Penumbra when hovering over this option.");
            ImGui.InputTextMultiline("##optdescription", ref _description, 4096,
                new Vector2(-1, ImGui.GetTextLineHeight() * 4 + ImGui.GetStyle().FramePadding.Y * 2));
            if (ImGui.IsItemDeactivatedAfterEdit())
                _session.SetOptionDescription(option, _description);

            Lu.Label("Group");
            if (ImGui.Selectable($"{group!.Name}##opengroup", false, ImGuiSelectableFlags.None, new Vector2(0, 0)))
                _session.FocusGroup(group.Id);
            Lu.Tooltip($"{ResourceStyle.GroupTypeHelp(group.Type)}\nClick to view all options in this group.");
            ImGui.Spacing();
        }
        else if (group != null)
        {
            Lu.LabeledValue("Group", group.Name, ResourceStyle.GroupTypeHelp(group.Type));
            ImGui.TextColored(Theme.Faint, "Options in this type of group are named and arranged in Penumbra.");
            ImGui.Spacing();
        }

        var settings = _editor.Settings;
        if (settings.IsOn(option) is { } on)
        {
            Lu.Label("Status");
            ImGui.TextColored(on ? Theme.Good : Theme.Muted, on
                ? $"In use in {settings.Collection}"
                : settings.Enabled == false ? $"Not in use: mod is disabled in {settings.Collection}" : $"Not selected in {settings.Collection}");
        }

        ImGui.Spacing();
        Lu.SectionHeader("Contents");
        Row(FontAwesomeIcon.File, $"{root?.FileCount ?? 0} file(s)");
        if (root is { SwapCount: > 0 })
            Row(FontAwesomeIcon.ExchangeAlt, $"{root.SwapCount} file swap(s)");
        if (root is { ManipulationCount: > 0 })
            Row(FontAwesomeIcon.SlidersH, $"{root.ManipulationCount} manipulation(s)");
        int yours = project.Sidecar.Replacements.Count(r => OptionRef.Parse(r.Option) == option);
        if (yours > 0)
            Row(FontAwesomeIcon.CheckCircle, $"{yours} file(s) added or replaced by you");
        foreach (var item in project.Sidecar.AddedItems.Where(i => OptionRef.Parse(i.Option) == option))
            Row(FontAwesomeIcon.Tshirt, $"{item.Name}, added from the game");
        if (root is { MissingCount: > 0 })
        {
            Lu.Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Bad);
            ImGui.SameLine(Theme.S(28));
            ImGui.TextColored(Theme.Bad, $"{root.MissingCount} referenced file(s) not found in the mod or game");
        }

        ImGui.Spacing();
        ImGui.Spacing();
        var zone = DropZone.Draw("optionadd", "Drop files here to add them, or click to browse", FontAwesomeIcon.Plus,
            new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(56)), new FileDropRule(UI.FileDrop.RejectForAdding, _ => { }));
        if (zone.Dropped is { } dropped)
            _actions.BeginAdd(dropped.Files, root, option);
        else if (zone.Clicked)
            _actions.BrowseAdd(root, option);

        if (ImGui.Button("Add items from the game here", new Vector2(-1, 0)))
        {
            _session.AddInto = option;
            _session.GoToView(StudioView.Browse);
        }
        Lu.Tooltip("Browse game items to add here, ready for your files.");

        if (named)
        {
            ImGui.Spacing();
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            if (ImGui.Button("Remove option from mod"))
                _actions.AskRemoveOption(option);
            ImGui.PopStyleColor();
        }
    }

    /// <summary>
    /// A Parts group made from a model's part tags (see <see cref="PartsGroupView"/>) and the window's edits of it, by its id; null for
    /// any other group. Set by the window.
    /// </summary>
    public Func<string, (PartsGroupView View, PartsGroupEdits Edits)?>? PartsOf { get; set; }

    /// <summary>
    /// A Parts group made from a model's part tags, in the mod or not yet: its panel, with the part at <paramref name="selectedPart"/>
    /// highlighted (-1 for none). False, with nothing drawn, for any other group.
    /// </summary>
    public bool DrawParts(string groupId, int selectedPart)
    {
        if (PartsOf?.Invoke(groupId) is not { } parts)
            return false;
        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(parts.View.Name);
        ImGui.TextColored(Theme.Muted, ResourceStyle.GroupTypeHelp(ModGroupType.Imc));
        ImGui.Separator();
        ImGui.Spacing();
        PartsGroupPanel.DrawInspector(parts.View, selectedPart, parts.Edits);
        return true;
    }

    /// <param name="selectedPart">For a Parts group, the part picked on the left; -1 for none.</param>
    public void DrawGroup(ModGroupView group, int selectedPart = -1)
    {
        if (_session.Project is not { } project)
            return;
        // A Parts group is named and set up through its items, in its panel: a rename here would read as changed elsewhere.
        if (DrawParts(group.Id, selectedPart))
            return;
        var meta = project.Meta;
        Sync(meta, $"grp:{group.Id}", group.Name, string.Empty);

        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(group.Name);
        ImGui.TextColored(Theme.Muted, ResourceStyle.GroupTypeHelp(group.Type));
        ImGui.Separator();
        ImGui.Spacing();

        Lu.SectionHeader("Group");
        Lu.Tooltip("Saved when you leave the field.");
        Lu.Label("Name");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##groupname", ref _name, 128);
        if (ImGui.IsItemDeactivatedAfterEdit() && _name.Trim().Length > 0 && _name.Trim() != group.Name)
        {
            if (meta.Groups.Any(g => g.Id != group.Id && string.Equals(g.Name, _name.Trim(), System.StringComparison.OrdinalIgnoreCase)))
                _session.Notify("The mod already has a group with that name.", Severity.Warning);
            else
                _session.RenameGroup(group.Id, _name);
        }
        Lu.Tooltip("Collections store selections by group name, so renaming may reset them.");
        if (group.Type is ModGroupType.Single or ModGroupType.Multi)
        {
            bool multi = group.Type == ModGroupType.Multi;
            Lu.Label("Selection type", "Single: one option at a time. Multiple: any number, up to 32 options.");
            if (ImGui.RadioButton("single##groupsingle", !multi) && multi)
                _editor.SetGroupType(group.Id, ModGroupType.Single);
            ImGui.SameLine();
            var whyNot = meta.WhyNotMulti(group);
            using (Lu.Disabled(whyNot != null))
            {
                if (ImGui.RadioButton("multiple##groupmulti", multi) && !multi)
                    _editor.SetGroupType(group.Id, ModGroupType.Multi);
            }
            if (whyNot != null)
                Lu.Tooltip(whyNot);
        }
        else
            Lu.LabeledValue("Selection type", ResourceStyle.GroupTypeLabel(group.Type), ResourceStyle.GroupTypeHelp(group.Type));

        ImGui.Spacing();
        Lu.SectionHeader(group.Type == ModGroupType.Combining ? $"Combinations ({group.FileSets.Count})" : $"Options ({group.Options.Count})");
        var settings = _editor.Settings;
        var sets = group.Type == ModGroupType.Imc ? group.Options : group.FileSets;
        foreach (var set in sets.Take(300))
        {
            ImGui.PushID(set.Ref.Serialize());
            bool? on = settings.IsOn(set.Ref);
            Lu.Icon(ResourceStyle.OptionIcon(group.Type), on == true ? Theme.Good : Theme.Faint);
            ImGui.SameLine(Theme.S(28));
            if (ImGui.Selectable(set.Name, false) && group.Type != ModGroupType.Imc)
                _session.FocusOption(set.Ref);
            if (group.Type != ModGroupType.Imc && _session.Graph.OptionRoot(set.Ref) is { } root)
            {
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, $"{root.FileCount} file(s)");
            }
            ImGui.PopID();
        }
        if (sets.Count > 300)
            ImGui.TextColored(Theme.Faint, $"and {sets.Count - 300} more");

        ImGui.Spacing();
        var why = PenumbraModMeta.WhyNoNewOption(group);
        using (Lu.Disabled(why != null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Add option", why))
                _actions.BeginNewOption(group.Id);
        }
        if (why != null)
            ImGui.TextColored(Theme.Faint, why);
        else
        {
            ImGui.Spacing();
            var zone = DropZone.Draw("groupadd", "Drop files to create a new option for each, or click to browse", FontAwesomeIcon.Plus,
                new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(56)), new FileDropRule(UI.FileDrop.RejectForAdding, _ => { }));
            if (zone.Dropped is { } dropped)
                _actions.BeginAddToGroup(dropped.Files, group.Id);
            else if (zone.Clicked)
                _actions.BrowseAddToGroup(group.Id);
        }

        ImGui.Spacing();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (ImGui.Button("Remove group from mod"))
            _actions.AskRemoveGroup(group.Id);
        ImGui.PopStyleColor();
    }

    private static void Row(FontAwesomeIcon icon, string text)
    {
        Lu.Icon(icon, Theme.Muted);
        ImGui.SameLine(Theme.S(28));
        ImGui.TextUnformatted(text);
    }
}
