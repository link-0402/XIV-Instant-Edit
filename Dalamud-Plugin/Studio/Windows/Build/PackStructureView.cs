using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The structure of the mod Build mode makes: an option (or the default files) in the centre as the
/// nodes of what Build puts into it, or a group with its options in a row over the nodes of all of
/// them; and in the inspector, their names, descriptions, how a group's options are picked and their
/// order. Also the popups that make and take out groups and options.
/// </summary>
internal sealed class PackStructureView
{
    private const string NewGroupPopupId     = "New group##StudioPackNewGroup";
    private const string NewOptionPopupId    = "New option##StudioPackNewOption";
    private const string RemoveGroupPopupId  = "Remove group?##StudioPackRemoveGroup";
    private const string RemoveOptionPopupId = "Remove option?##StudioPackRemoveOption";
    private const string RenamePopupId       = "Rename##StudioPackRename";
    private const string OptionMenuId        = "##StudioPackOptionMenu";

    private readonly PortSession _session;
    private readonly SetupNodes _nodes;

    private (PackGroup Group, PackOption Option)? _menuOption;
    private string _newName = string.Empty;
    private bool _newMulti;
    private PackGroup? _newOptionGroup;
    private string? _nameTaken;
    private PackGroup? _removeGroup;
    private (PackGroup Group, PackOption Option)? _removeOption;
    private (PackGroup Group, PackOption? Option)? _rename;
    private string _renameText = string.Empty;
    private string? _openPopup;

    public PackStructureView(PortSession session, SetupNodes nodes)
    {
        _session = session;
        _nodes   = nodes;
    }

    /// <summary>Called once the New group dialog has made a group.</summary>
    public Action? GroupMade;

    /// <summary>
    /// Whether the selection is part of the structure (an option, the default files, or a group), which this view shows, or a
    /// part picked in an option's view (<see cref="PortSession.SelectIn"/>), which the view stays on.
    /// </summary>
    public bool Shows(Target? selection) => selection is { Kind: TargetKind.Option or TargetKind.Group } || PickedIn != null;

    /// <summary>The option a part was picked in, while it still is: its view stays, and the item inspector shows the part.</summary>
    public string? PickedIn => _session.SelectedIn is { } place && _session.Exists(place) ? place : null;

    /// <summary>Whether the centre draws nodes for the selection: the page then asks for the room of three columns.</summary>
    public bool ShowsNodes => PickedIn is { } picked ? DrawsNodes(picked) : _session.Selection switch
    {
        { Kind: TargetKind.Group } g  => Guid.TryParse(g.Root, out var id) && _session.FindGroup(id) != null,
        { Kind: TargetKind.Option } o => _session.Exists(o.Option) && DrawsNodes(o.Option),
        _                             => false,
    };

    /// <summary>Whether a place is drawn as nodes: what goes into it, or for an option also what it could change underneath.</summary>
    private bool DrawsNodes(string place)
        => _session.HasContents(place) || _session.Find(place) != null && _nodes.ForOption(place).Cards.Count > 0;

    // ─────────────────────────────────────────────────────────────────────────
    // Actions other views start
    // ─────────────────────────────────────────────────────────────────────────

    public void BeginNewGroup()
    {
        _newName = string.Empty;
        _newMulti = false;
        _openPopup = NewGroupPopupId;
    }

    public void BeginNewOption(PackGroup group)
    {
        if (group.Multi && group.Options.Count >= PortSession.MaxMultiOptions)
        {
            _session.Notify($"A multi-select group can have at most {PortSession.MaxMultiOptions} options.", Severity.Warning);
            return;
        }
        _newOptionGroup = group;
        _newName = string.Empty;
        _openPopup = NewOptionPopupId;
    }

    /// <summary>Opens the box that renames a group, or one of its options.</summary>
    public void BeginRename(PackGroup group, PackOption? option = null)
    {
        _rename = (group, option);
        _renameText = option?.Name ?? group.Name;
        _openPopup = RenamePopupId;
    }

    public void AskRemove(PackGroup group)
    {
        _removeGroup = group;
        _openPopup = RemoveGroupPopupId;
    }

    public void AskRemove(PackGroup group, PackOption option)
    {
        _removeOption = (group, option);
        _openPopup = RemoveOptionPopupId;
    }

    /// <summary>Puts gear dragged from the browser, or an item dragged from another option, into a place: added to the modpack if it is not in it yet.</summary>
    public void DropItemInto(PortSubject subject, string place)
    {
        var item = _session.AddItem(subject);
        if (_session.PlaceOf(item) == place || !_session.SetPlace(item, place))
            return;
        _session.Notify($"{subject.DisplayName} goes into {_session.Label(place)}.", Severity.Info);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Canvas
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawCanvas()
    {
        switch (_session.Selection)
        {
            case { Kind: TargetKind.Group } g when Guid.TryParse(g.Root, out var id) && _session.FindGroup(id) is { } group:
                DrawGroupCanvas(group);
                break;
            case { Kind: TargetKind.Group } g when Guid.TryParse(g.Root, out var id) && _session.FindPartsGroup(id) is { } parts:
                PartsGroupPanel.DrawCanvas(parts);
                break;
            case { Kind: TargetKind.Option } o when _session.Exists(o.Option):
                DrawOptionCanvas(o.Option);
                break;
            case not null when PickedIn is { } picked:
                DrawOptionCanvas(picked);
                break;
            default:
                Lu.Hint("This entry is no longer in the mod.");
                break;
        }
    }

    /// <summary>An option, or the default files: what Build puts into it, as nodes.</summary>
    private void DrawOptionCanvas(string place)
    {
        var found = _session.Find(place);
        var contents = _session.ContentsOf(place);
        int items = contents.Count(c => c.Kind == PlacedKind.Item);
        // An option shows what it could change, its own and what applies underneath; the default files what goes into them.
        var scene = found != null ? _nodes.ForOption(place) : _nodes.ForPlace(place);

        NodeHeader.Draw(_nodes.Canvas, scene, new NodeHeaderSpec(found?.Option.Name ?? "Default files")
        {
            Detail   = $"{(found is { } g ? $"{g.Group.Name} · {SetupSceneBuilder.KindLabel(g.Group)}" : "always on")} · {items} item(s), {contents.Count - items} separate file(s)",
            Tooltip  = found == null ? "Always active while the mod is enabled" : "Drop gear from the item browser here.",
            Selected = true,
            Actions  = found is { } f ? HeaderActions(SetupActions.ForScene(scene, _session, place: place), f.Group, f.Option) : null,
        });

        // An option with nothing in it still shows what it could change: Whole chain shows what is underneath.
        if (!_session.HasContents(place) && (found == null || scene.Cards.Count == 0))
        {
            ImGui.Spacing();
            Lu.HintWrapped(found == null ? "Nothing in the default files yet." : SetupSceneBuilder.NothingChanged);
            DrawEmptyHint(place);
            return;
        }

        // The canvas takes gear dragged out of the item browser, and an item dragged here from another option.
        _nodes.Draw(scene, null, () =>
        {
            if (SubjectDrop.Target() is { } subject)
                DropItemInto(subject, place);
        });
    }

    /// <summary>An empty option's, or the empty default files', drop zone: gear dropped there goes into <paramref name="place"/>.</summary>
    private void DrawEmptyHint(string place)
    {
        ImGui.Spacing();
        var zone = DropZone.Draw("dropgear", "Drop gear from the item browser here", FontAwesomeIcon.Tshirt,
            new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(56)), null);
        if (zone.Clicked)
            _session.GoToStage(StageId.Browse);
        if (SubjectDrop.Target() is { } subject)
            DropItemInto(subject, place);
    }

    /// <summary>A group: its options in a row, over what Build puts into them as nodes, each naming its option.</summary>
    private void DrawGroupCanvas(PackGroup group)
    {
        var scene = _nodes.ForGroup(group);
        NodeHeader.Draw(_nodes.Canvas, scene, new NodeHeaderSpec(group.Name)
        {
            Detail   = $"{SetupSceneBuilder.KindLabel(group)} · {group.Options.Count} option(s)",
            Tooltip  = group.Multi ? "Players can pick any number of options" : "Players pick one option",
            Selected = true,
            Actions  = HeaderActions(SetupActions.ForScene(scene, _session, group: group), group, null),
        });
        DrawOptionRow(group);
        _nodes.Draw(scene, null);
    }

    /// <summary>
    /// A group's options as a row of buttons, in their order: a click opens one, gear dropped on one goes
    /// into it, and a right click moves it. An option with nothing in it is fainter.
    /// </summary>
    private void DrawOptionRow(PackGroup group)
    {
        var style = ImGui.GetStyle();
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        for (int i = 0; i < group.Options.Count; i++)
        {
            var option = group.Options[i];
            var place = PackPlace.Of(group.Id, option.Id);
            if (i > 0 && ImGui.GetItemRectMax().X + style.ItemSpacing.X + ImGui.CalcTextSize(option.Name).X + style.FramePadding.X * 2 <= right)
                ImGui.SameLine();

            bool empty = !_session.HasContents(place);
            ImGui.PushID(option.Id.ToString());
            if (empty)
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Faint);
            bool clicked = ImGui.Button(option.Name);
            if (empty)
                ImGui.PopStyleColor();
            ImGui.PopID();

            if (clicked)
                _session.Focus(Target.ForPackOption(place));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _menuOption = (group, option);
                _openPopup = OptionMenuId;
            }
            Lu.Tooltip(empty ? "Nothing added yet. Drop gear here to add it." : "Click to view contents. Drop gear here to add it.");
            if (SubjectDrop.Target() is { } subject)
                DropItemInto(subject, place);
        }
    }

    /// <summary>The buttons of an option's or a group's header: what <see cref="SetupActions.ForScene"/> lists, with the calls the header tile made.</summary>
    private List<TileAction> HeaderActions(IEnumerable<SetupMenuItem> menu, PackGroup group, PackOption? option)
    {
        var actions = new List<TileAction>();
        foreach (var entry in menu)
        {
            var label = SetupActions.Label(entry);
            switch (entry.Action)
            {
                case SetupAction.MoveOptionUp when option != null:
                    actions.Add(new TileAction(FontAwesomeIcon.ArrowUp, label, () => _session.MoveOption(group, group.Options.IndexOf(option), -1), Enabled: entry.Enabled));
                    break;
                case SetupAction.MoveOptionDown when option != null:
                    actions.Add(new TileAction(FontAwesomeIcon.ArrowDown, label, () => _session.MoveOption(group, group.Options.IndexOf(option), +1), Enabled: entry.Enabled));
                    break;
                case SetupAction.RemoveOption when option != null:
                    actions.Add(new TileAction(FontAwesomeIcon.Trash, label, () => AskRemove(group, option), Theme.Bad));
                    break;
                case SetupAction.AddOption:
                    actions.Add(new TileAction(FontAwesomeIcon.Plus, label, () => BeginNewOption(group), Enabled: entry.Enabled));
                    break;
                case SetupAction.MoveGroupUp:
                    actions.Add(new TileAction(FontAwesomeIcon.ArrowUp, label, () => _session.MoveGroup(group, -1), Enabled: entry.Enabled));
                    break;
                case SetupAction.MoveGroupDown:
                    actions.Add(new TileAction(FontAwesomeIcon.ArrowDown, label, () => _session.MoveGroup(group, +1), Enabled: entry.Enabled));
                    break;
                case SetupAction.RemoveGroup:
                    actions.Add(new TileAction(FontAwesomeIcon.Trash, label, () => AskRemove(group), Theme.Bad));
                    break;
            }
        }
        return actions;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Inspector
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawInspector()
    {
        switch (_session.Selection)
        {
            case { Kind: TargetKind.Group } g when Guid.TryParse(g.Root, out var id) && _session.FindGroup(id) is { } group:
                DrawGroupInspector(group);
                break;
            case { Kind: TargetKind.Group } g when Guid.TryParse(g.Root, out var id) && _session.FindPartsGroup(id) is { } parts:
                PartsGroupPanel.DrawInspector(parts, g.Index, PartsGroupPanel.DraftEdits(_session, parts));
                break;
            case { Kind: TargetKind.Option } o when _session.Find(o.Option) is { } found:
                DrawOptionInspector(found.Group, found.Option);
                break;
            case { Kind: TargetKind.Option }:
                Lu.SectionHeader("Default files");
                Lu.HintWrapped("Always used while the mod is enabled. Items go here unless put in an option.");
                break;
        }
    }

    private void DrawOptionInspector(PackGroup group, PackOption option)
    {
        Lu.SectionHeader(option.Name);
        Lu.Tooltip("Saved with the next build.");

        string name = option.Name;
        if (Lu.LabeledInput("Name", "##packoptname", ref name, 128) && name.Trim().Length > 0)
        {
            _nameTaken = PortValidator.NameTaken(group.Options.Where(o => o != option).Select(o => o.Name), name)
                ? $"{group.Name} has an option with that name already." : null;
            if (_nameTaken == null)
                _session.Rename(option, name);
        }
        DrawNameTaken();
        Lu.Label("Description", "Shown in Penumbra when hovering over this option.");
        string description = option.Description;
        if (ImGui.InputTextMultiline("##packoptdesc", ref description, 4096, new Vector2(-1, ImGui.GetTextLineHeight() * 4 + ImGui.GetStyle().FramePadding.Y * 2)))
        {
            option.Description = description;
            _session.MarkDirty();
        }
        Lu.Label("Group");
        if (ImGui.Selectable($"{group.Name}##packoptgroup", false))
            _session.Focus(Target.ForPackGroup(group.Id));
        Lu.Tooltip("Click to view this group's options.");
        if (option.Key.Length > 0)
            Lu.LabeledValue("Made for", option.Key, "Variant files with this name go into this option.");

        ImGui.Spacing();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove option"))
            AskRemove(group, option);
        ImGui.PopStyleColor();
    }

    /// <summary>
    /// Under a Name field: why the name typed isn't taken. Penumbra keeps picks by name, so a group or option keeps its
    /// old name while the typed one is taken; the note goes when the field is left.
    /// </summary>
    private void DrawNameTaken()
    {
        if (_nameTaken == null)
            return;
        if (!ImGui.IsItemActive())
            _nameTaken = null;
        else
            ImGui.TextColored(Theme.Warn, _nameTaken);
    }

    private void DrawGroupInspector(PackGroup group)
    {
        Lu.SectionHeader(group.Name);
        Lu.Tooltip("Saved with the next build.");

        string name = group.Name;
        if (Lu.LabeledInput("Name", "##packgroupname", ref name, 128) && name.Trim().Length > 0)
        {
            _nameTaken = PortValidator.NameTaken(_session.Groups.Where(g => g != group).Select(g => g.Name), name)
                ? "There is a group with that name already." : null;
            if (_nameTaken == null)
                _session.Rename(group, name);
        }
        DrawNameTaken();
        Lu.Label("Description");
        string description = group.Description;
        if (ImGui.InputTextMultiline("##packgroupdesc", ref description, 4096, new Vector2(-1, ImGui.GetTextLineHeight() * 3 + ImGui.GetStyle().FramePadding.Y * 2)))
        {
            group.Description = description;
            _session.MarkDirty();
        }

        Lu.Label("Selection type", "Single: one option at a time. Multiple: any number, up to 32 options.");
        if (ImGui.RadioButton("single##packsingle", !group.Multi))
            _session.SetMulti(group, false);
        ImGui.SameLine();
        var whyNot = PortSession.WhyNotMulti(group);
        using (Lu.Disabled(whyNot != null))
        {
            if (ImGui.RadioButton("multiple##packmulti", group.Multi))
                _session.SetMulti(group, true);
        }
        if (whyNot != null)
            Lu.Tooltip(whyNot);

        var slots = _session.VariantSlotsOf(group);
        if (slots.Count > 0)
        {
            ImGui.Spacing();
            Lu.SectionHeader("Filled by variants");
            Lu.Tooltip("Each file goes into the option named after it.");
            foreach (var (target, label) in slots)
            {
                if (ImGui.Selectable($"{label}##{target}", false))
                    _session.Focus(target);
            }
        }
        if (group.LeftOut.Count > 0)
        {
            ImGui.Spacing();
            Lu.SectionHeader("Left out");
            Lu.Tooltip("Variant files whose option was removed. They stay out until restored.");
            foreach (var key in group.LeftOut.ToList())
            {
                ImGui.PushID(key);
                if (ImGui.SmallButton("Restore"))
                    _session.BringBack(group, key);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Muted, key);
                ImGui.PopID();
            }
        }

        ImGui.Spacing();
        Lu.SectionHeader($"Options ({group.Options.Count})");
        for (int i = 0; i < group.Options.Count; i++)
        {
            var option = group.Options[i];
            ImGui.PushID(option.Id.ToString());
            using (Lu.Disabled(i == 0))
                if (Lu.IconButton("up", FontAwesomeIcon.ArrowUp, "Move up"))
                    _session.MoveOption(group, i, -1);
            ImGui.SameLine();
            using (Lu.Disabled(i == group.Options.Count - 1))
                if (Lu.IconButton("down", FontAwesomeIcon.ArrowDown, "Move down"))
                    _session.MoveOption(group, i, +1);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            if (ImGui.Selectable(option.Name, false))
                _session.Focus(Target.ForPackOption(PackPlace.Of(group.Id, option.Id)));
            ImGui.PopID();
        }
        if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Add option"))
            BeginNewOption(group);

        ImGui.Spacing();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove group"))
            AskRemove(group);
        ImGui.PopStyleColor();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Popups
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The menu of an option in a group's row: go to it, and move it.</summary>
    private void DrawOptionMenu()
    {
        if (!ImGui.BeginPopup(OptionMenuId))
            return;
        if (_menuOption is not { } on || !_session.Groups.Contains(on.Group) || on.Group.Options.IndexOf(on.Option) is not (>= 0 and var index))
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextColored(Theme.Muted, on.Option.Name);
        ImGui.Separator();
        foreach (var entry in SetupActions.ForOption(on.Group, index, _session))
        {
            if (entry.Action == SetupAction.Separator)
                ImGui.Separator();
            else if (!ImGui.MenuItem(SetupActions.Label(entry), string.Empty, false, entry.Enabled))
                continue;
            else if (entry.Action == SetupAction.GoTo)
                _session.Focus(Target.ForPackOption(PackPlace.Of(on.Group.Id, on.Option.Id)));
            else
                _session.MoveOption(on.Group, index, entry.Action == SetupAction.MoveOptionUp ? -1 : +1);
        }
        ImGui.EndPopup();
    }

    public void DrawPopups()
    {
        if (_openPopup != null)
        {
            ImGui.OpenPopup(_openPopup);
            _openPopup = null;
        }

        DrawOptionMenu();

        Lu.CenterNextPopup();
        if (ImGui.BeginPopupModal(NewGroupPopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            Lu.HintWrapped("An option group players choose from in Penumbra.");
            Lu.Label("Name");
            ImGui.SetNextItemWidth(Theme.S(320));
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            bool enter = ImGui.InputText("##packnewgroup", ref _newName, 128, ImGuiInputTextFlags.EnterReturnsTrue);
            Lu.Label("Selection type");
            if (ImGui.RadioButton("single##newsingle", !_newMulti)) _newMulti = false;
            ImGui.SameLine();
            if (ImGui.RadioButton("multiple##newmulti", _newMulti)) _newMulti = true;

            var trimmed = _newName.Trim();
            var problem = trimmed.Length == 0 ? "Enter a name."
                        : _session.Groups.Any(g => string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)) ? "A group with that name already exists." : null;
            if (problem != null)
                ImGui.TextColored(Theme.Warn, problem);
            ImGui.Spacing();
            using (Lu.Disabled(problem != null))
            {
                if ((Lu.PrimaryButton("Create group", FontAwesomeIcon.FolderPlus, width: Theme.S(140)) || enter) && problem == null)
                {
                    var group = _session.AddGroup(trimmed, _newMulti);
                    GroupMade?.Invoke();
                    _session.Focus(Target.ForPackGroup(group.Id));
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)))
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        Lu.CenterNextPopup();
        if (ImGui.BeginPopupModal(NewOptionPopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var group = _newOptionGroup;
            if (group == null || !_session.Groups.Contains(group))
            {
                ImGui.CloseCurrentPopup();
            }
            else
            {
                ImGui.TextUnformatted($"New option in {group.Name}");
                Lu.Label("Name");
                ImGui.SetNextItemWidth(Theme.S(320));
                if (ImGui.IsWindowAppearing())
                    ImGui.SetKeyboardFocusHere();
                bool enter = ImGui.InputTextWithHint("##packnewoption", "Red, Short, Matte", ref _newName, 128, ImGuiInputTextFlags.EnterReturnsTrue);
                var trimmed = _newName.Trim();
                var problem = trimmed.Length == 0 ? "Enter a name."
                            : group.Options.Any(o => string.Equals(o.Name, trimmed, StringComparison.OrdinalIgnoreCase)) ? $"{group.Name} already has an option with that name." : null;
                if (problem != null)
                    ImGui.TextColored(Theme.Warn, problem);
                ImGui.Spacing();
                using (Lu.Disabled(problem != null))
                {
                    if ((Lu.PrimaryButton("Add option", FontAwesomeIcon.Plus, width: Theme.S(140)) || enter) && problem == null)
                    {
                        if (_session.AddOption(group, trimmed) is { } option)
                            _session.Focus(Target.ForPackOption(PackPlace.Of(group.Id, option.Id)));
                        ImGui.CloseCurrentPopup();
                    }
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)))
                    ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        Lu.CenterNextPopup();
        if (ImGui.BeginPopupModal(RenamePopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (_rename is not { } renaming || !_session.Groups.Contains(renaming.Group)
                || renaming.Option is { } gone && !renaming.Group.Options.Contains(gone))
            {
                ImGui.CloseCurrentPopup();
            }
            else
            {
                var (group, option) = renaming;
                ImGui.TextUnformatted(option != null ? $"Rename {group.Name} › {option.Name}" : $"Rename the group {group.Name}");
                ImGui.Spacing();
                ImGui.SetNextItemWidth(Theme.S(360));
                if (ImGui.IsWindowAppearing())
                    ImGui.SetKeyboardFocusHere();
                bool enter = ImGui.InputText("##packrename", ref _renameText, 128, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);

                var name = _renameText.Trim();
                var problem = name.Length == 0 ? "Give it a name."
                            : option != null
                                ? PortValidator.NameTaken(group.Options.Where(o => o != option).Select(o => o.Name), name) ? $"{group.Name} has an option with that name already." : null
                                : PortValidator.NameTaken(_session.Groups.Where(g => g != group).Select(g => g.Name), name) ? "There is a group with that name already." : null;
                if (problem != null)
                    ImGui.TextColored(Theme.Warn, problem);
                ImGui.Spacing();
                using (Lu.Disabled(problem != null))
                {
                    if ((Lu.PrimaryButton("Rename", FontAwesomeIcon.Check, width: Theme.S(120)) || enter) && problem == null)
                    {
                        if (option != null)
                            _session.Rename(option, name);
                        else
                            _session.Rename(group, name);
                        ImGui.CloseCurrentPopup();
                    }
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)))
                    ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        Confirm.Modal(RemoveGroupPopupId, () =>
        {
            ImGui.TextUnformatted($"Remove group \"{_removeGroup?.Name}\" and its {_removeGroup?.Options.Count} option(s)?");
            ImGui.TextColored(Theme.Muted, "Its items and files return to Default files.");
            if (_removeGroup != null && _session.VariantSlotsOf(_removeGroup).Count > 0)
                ImGui.TextColored(Theme.Muted, "Variant slots that filled it get their own group again.");
        }, "Remove", () =>
        {
            if (_removeGroup != null)
                _session.RemoveGroup(_removeGroup);
            _removeGroup = null;
        }, danger: true);

        Confirm.Modal(RemoveOptionPopupId, () =>
        {
            ImGui.TextUnformatted($"Remove \"{_removeOption?.Option.Name}\" from \"{_removeOption?.Group.Name}\"?");
            ImGui.TextColored(Theme.Muted, "Its items and files return to Default files.");
            if (_removeOption is { Option.Key.Length: > 0 } r)
                ImGui.TextColored(Theme.Muted, $"Variant files named {r.Option.Key} will be left out. Restore them in the group inspector.");
        }, "Remove", () =>
        {
            if (_removeOption is { } r)
                _session.RemoveOption(r.Group, r.Option);
            _removeOption = null;
        }, danger: true);
    }
}
