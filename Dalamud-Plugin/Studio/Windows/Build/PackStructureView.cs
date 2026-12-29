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
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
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
    private const string AskPopupId          = "###StudioPackAsk";
    private const string OptionMenuId        = "##StudioPackOptionMenu";

    private readonly PortSession _session;
    private readonly SetupNodes _nodes;
    private readonly PlaceEntriesPanel _entries;
    private readonly ImcItemPanel _imcItem;
    private readonly MetaEntryEditor _newItem;
    private readonly DescriptionButton _descriptions = new();

    private (PackGroup Group, PackOption Option)? _menuOption;
    private string _newName = string.Empty;
    private ModGroupType _newType = ModGroupType.Single;
    private PackGroup? _newOptionGroup;
    private string? _nameTaken;
    private PackGroup? _removeGroup;
    private (PackGroup Group, PackOption Option)? _removeOption;
    private (PackGroup Group, PackOption? Option)? _rename;
    private string _renameText = string.Empty;
    private (string Title, string Question, string? Detail, string Confirm, bool Danger, Action Do)? _ask;
    private string? _openPopup;

    // The option the New option box added last with "Add another", and whether its field takes the keyboard again.
    private string? _justAdded;
    private bool _focusName;

    public PackStructureView(PortSession session, SetupNodes nodes, GameDataService gameData)
    {
        _session = session;
        _nodes   = nodes;
        _entries = new PlaceEntriesPanel(gameData);
        _imcItem = new ImcItemPanel(gameData);
        _newItem = new MetaEntryEditor(gameData);
    }

    private static readonly (ModGroupType Type, string Label)[] NewTypes =
        [(ModGroupType.Single, "single"), (ModGroupType.Multi, "multiple"), (ModGroupType.Combining, "combining"), (ModGroupType.Imc, "IMC attributes")];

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
        => _session.HasItems(place) || _session.Find(place) != null && _nodes.ForOption(place).Cards.Count > 0;

    // ─────────────────────────────────────────────────────────────────────────
    // Actions other views start
    // ─────────────────────────────────────────────────────────────────────────

    public void BeginNewGroup()
    {
        _newName = string.Empty;
        _newType = ModGroupType.Single;
        _newItem.Start(MetaEntryForm.New(MetaType.Imc), isNew: true);
        _openPopup = NewGroupPopupId;
    }

    public void BeginNewOption(PackGroup group)
    {
        if (PortSession.WhyNoNewOption(group) is { } full)
        {
            _session.Notify(full, Severity.Warning);
            return;
        }
        _newOptionGroup = group;
        _newName = string.Empty;
        _justAdded = null;
        _openPopup = NewOptionPopupId;
    }

    /// <summary>Opens the box that renames a group, or one of its options.</summary>
    public void BeginRename(PackGroup group, PackOption? option = null)
    {
        if (group.Combining && option != null)
        {
            _session.Notify(PortSession.FixedCombination, Severity.Warning);
            return;
        }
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
        if (group.Combining)
        {
            _session.Notify(PortSession.FixedCombination, Severity.Warning);
            return;
        }
        _removeOption = (group, option);
        _openPopup = RemoveOptionPopupId;
    }

    /// <summary>What goes with options taken out: their files, swaps and metadata belong to nothing else. Null for none.</summary>
    private static string? Lost(IEnumerable<PackOption>? options)
        => options?.Sum(o => o.Extras.Count) is > 0 and var count ? $"{count} added file(s), swap(s) or metadata entries are removed too." : null;

    private static void NoteLost(IEnumerable<PackOption>? options)
    {
        if (Lost(options) is { } lost)
            ImGui.TextColored(Theme.Muted, lost);
    }

    /// <summary>Removes several options at once, asking first.</summary>
    public void AskRemove(IReadOnlyList<(PackGroup Group, PackOption Option)> options)
    {
        if (options.Count > 1)
            options = options.Where(o => !o.Group.Combining).ToList();
        if (options is [var one])
            AskRemove(one.Group, one.Option);
        else if (options.Count > 0)
            Ask("Remove options?", $"Remove {options.Count} options?", "Their items return to Default files."
                + (Lost(options.Select(o => o.Option)) is { } lost ? $"\n{lost}" : string.Empty), "Remove", () =>
            {
                foreach (var (group, option) in options)
                    _session.RemoveOption(group, option);
            }, danger: true);
    }

    /// <summary>Removes several items at once, asking first.</summary>
    public void AskRemove(IReadOnlyList<PortItem> items)
        => Ask("Remove items?", $"Remove {items.Count} items from the modpack?", "Their set-up is kept if you add them again.", "Remove", () =>
        {
            foreach (var item in items)
                _session.RemoveItem(item.Key);
        }, danger: true);

    /// <summary>Moves options or a group where they were dropped, asking first when that empties one into another.</summary>
    public void Move(IReadOnlyList<PackEntry> entries, PackDrop drop)
    {
        var questions = entries.Select(e => _session.AskBeforeMove(e, drop)).OfType<string>().ToList();
        if (questions.Count == 0)
            _session.Move(entries, drop);
        else
            AskMerge(questions, () => _session.Move(entries, drop));
    }

    /// <summary>Pastes what was copied or cut, asking first as <see cref="Move"/> does.</summary>
    public void Paste(PackPaste target)
    {
        if (_session.AskBeforePaste(target) is { } question)
            AskMerge([question], () => _session.Paste(target));
        else
            _session.Paste(target);
    }

    private void AskMerge(IReadOnlyList<string> questions, Action merge)
        => Ask("Merge?", string.Join("\n", questions.Take(8)) + (questions.Count > 8 ? $"\nand {questions.Count - 8} more" : string.Empty), null, "Merge", merge);

    private void Ask(string title, string question, string? detail, string confirm, Action run, bool danger = false)
    {
        _ask = (title + AskPopupId, question, detail, confirm, danger, run);
        _openPopup = title + AskPopupId;
    }

    /// <summary>Puts gear dragged from the browser, or an item dragged from another option, into a place: added to the modpack if it is not in it yet.</summary>
    public void DropItemInto(PortSubject subject, string place)
    {
        _session.PutInto(subject, place);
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
        if (!_session.HasItems(place) && (found == null || scene.Cards.Count == 0))
        {
            ImGui.Spacing();
            Lu.HintWrapped(_session.HasContents(place) ? "Its files, swaps and metadata are listed on the right."
                         : found == null ? "Nothing in the default files yet." : SetupSceneBuilder.NothingChanged);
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
        var zone = DropZone.Draw("dropgear", "Drop gear from the item browser or files here", FontAwesomeIcon.Tshirt,
            new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(56)), new FileDropRule(FileDrop.RejectForAdding, _ => { }));
        if (zone.Dropped is { } files)
            _entries.AddFiles(_session.Entries(place), files.All);
        else if (zone.Clicked)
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
            Detail   = $"{SetupSceneBuilder.KindLabel(group)} · {PortSession.PickNames(group).Count()} option(s)",
            Tooltip  = ResourceStyle.GroupTypeHelp(ContentsRows.DraftGroup(group).Type),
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
            var label = entry.Why ?? SetupActions.Label(entry);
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
                ImGui.Spacing();
                _entries.Draw(_session.Entries(PackPlace.Default));
                break;
        }
    }

    private void DrawOptionInspector(PackGroup group, PackOption option)
    {
        Lu.SectionHeader(option.Name);
        Lu.Tooltip("Saved with the next build.");
        if (group.Combining)
        {
            DrawCombinationInspector(group, option);
            return;
        }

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
        Lu.Label("On by default", GroupSettings.DefaultHelp);
        if (GroupSettings.DefaultPick("##packoptdefault", group.Multi, group.StartsOn(option)))
            _session.SetOnByDefault(group, option, !group.StartsOn(option));
        if (group.Multi)
        {
            Lu.Label("Priority", GroupSettings.OptionPriorityHelp);
            if (GroupSettings.Number($"##packoptpriority{option.Id}", option.Priority, out int priority))
            {
                option.Priority = priority;
                _session.MarkDirty();
            }
        }
        Lu.Label("Group");
        if (ImGui.Selectable($"{group.Name}##packoptgroup", false))
            _session.Focus(Target.ForPackGroup(group.Id));
        Lu.Tooltip("Click to view this group's options.");
        if (option.Key.Length > 0)
            Lu.LabeledValue("Made for", option.Key, "Variant files with this name go into this option.");
        DrawVariantFiles(group, option);

        ImGui.Spacing();
        ImGui.Spacing();
        _entries.Draw(_session.Entries(PackPlace.Of(group.Id, option.Id)));

        ImGui.Spacing();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove option"))
            AskRemove(group, option);
        ImGui.PopStyleColor();
    }

    /// <summary>The file each slot of variants filling the group has for an option, to pick or replace.</summary>
    private void DrawVariantFiles(PackGroup group, PackOption option)
    {
        var place = PackPlace.Of(group.Id, option.Id);
        foreach (var (target, label) in _session.VariantSlotsOf(group))
        {
            if (_session.SlotOf(target) is not { } slot)
                continue;
            var file = _session.VariantFileIn(slot, place);
            ImGui.PushID(target.ToString());
            Lu.Label("Variant file", label);
            if (Lu.IconButton("choose", FontAwesomeIcon.FolderOpen, file == null ? "Choose a file" : "Replace this file"))
                _nodes.ChooseFileIn(target, place);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(file == null ? Theme.Faint : Theme.Muted, file == null ? "None" : Path.GetFileName(file));
            Lu.Tooltip(file == null ? label : $"{label}\n\n{file}");
            ImGui.PopID();
        }
    }

    /// <summary>One combination of a combining group: which it is follows the group's options, so only what goes into it is edited here.</summary>
    private void DrawCombinationInspector(PackGroup group, PackOption option)
    {
        Lu.HintWrapped(group.Options.IndexOf(option) == 0 ? "Used when no option of the group is on." : "Used when exactly these options are on.");
        Lu.Label("Group");
        if (ImGui.Selectable($"{group.Name}##packoptgroup", false))
            _session.Focus(Target.ForPackGroup(group.Id));
        Lu.Tooltip("Click to edit this group's options.");
        ImGui.Spacing();
        ImGui.Spacing();
        _entries.Draw(_session.Entries(PackPlace.Of(group.Id, option.Id)));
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

        if (group.HasChoices)
        {
            var type = group.Imc != null ? ModGroupType.Imc : ModGroupType.Combining;
            Lu.LabeledValue("Selection type", ResourceStyle.GroupTypeLabel(type), ResourceStyle.GroupTypeHelp(type));
        }
        else
        {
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
        }
        Lu.Label("Priority", GroupSettings.GroupPriorityHelp);
        if (GroupSettings.Number($"##packgrouppriority{group.Id}", group.Priority, out int priority))
        {
            group.Priority = priority;
            _session.MarkDirty();
        }
        Lu.Label("Page", GroupSettings.PageHelp);
        if (GroupSettings.Number($"##packgrouppage{group.Id}", group.Page + 1, out int page, min: 1))
        {
            group.Page = page - 1;
            _session.MarkDirty();
        }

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
        if (group.Imc is { } imc)
            _imcItem.Draw(PortSession.ImcOf(group), imc.AllVariants, imc.OnlyAttributes, item => _session.SetImc(group, item, imc.AllVariants, imc.OnlyAttributes),
                on => SetFlags(on, imc.OnlyAttributes), on => SetFlags(imc.AllVariants, on));
        Lu.SectionHeader($"Options ({PortSession.PickNames(group).Count()})");
        if (group.HasChoices)
            DrawChoices(group);
        for (int i = 0; !group.HasChoices && i < group.Options.Count; i++)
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
            if (GroupSettings.DefaultPick("##default", group.Multi, group.StartsOn(option)))
                _session.SetOnByDefault(group, option, !group.StartsOn(option));
            Lu.Tooltip(GroupSettings.DefaultHelp);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            if (ImGui.Selectable(option.Name, false))
                _session.Focus(Target.ForPackOption(PackPlace.Of(group.Id, option.Id)));
            ImGui.PopID();
        }
        var whyNoOption = PortSession.WhyNoNewOption(group);
        if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Add option", whyNoOption, enabled: whyNoOption == null))
            BeginNewOption(group);
        if (group.Combining)
        {
            ImGui.Spacing();
            Lu.SectionHeader($"Combinations ({group.Options.Count})");
            Lu.Tooltip("What goes into the mod while exactly these options are on.");
            foreach (var combination in group.Options)
            {
                bool empty = !_session.HasContents(PackPlace.Of(group.Id, combination.Id));
                if (empty)
                    ImGui.PushStyleColor(ImGuiCol.Text, Theme.Faint);
                if (ImGui.Selectable($"{combination.Name}##{combination.Id}", false))
                    _session.Focus(Target.ForPackOption(PackPlace.Of(group.Id, combination.Id)));
                if (empty)
                    ImGui.PopStyleColor();
            }
        }

        ImGui.Spacing();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove group"))
            AskRemove(group);
        ImGui.PopStyleColor();

        void SetFlags(bool allVariants, bool onlyAttributes)
        {
            if (PortSession.ImcOf(group) is { } item)
                _session.SetImc(group, item, allVariants, onlyAttributes);
        }
    }

    /// <summary>What players tick in a combining or IMC group: order, default, name, description and removal, and the parts an IMC group's switch.</summary>
    private void DrawChoices(PackGroup group)
    {
        for (int i = 0; i < group.Choices.Count; i++)
        {
            var choice = group.Choices[i];
            ImGui.PushID(choice.Id.ToString());
            using (Lu.Disabled(i == 0))
                if (Lu.IconButton("up", FontAwesomeIcon.ArrowUp, "Move up"))
                    _session.MoveChoice(group, i, -1);
            ImGui.SameLine();
            using (Lu.Disabled(i == group.Choices.Count - 1))
                if (Lu.IconButton("down", FontAwesomeIcon.ArrowDown, "Move down"))
                    _session.MoveChoice(group, i, +1);
            ImGui.SameLine();
            if (GroupSettings.DefaultPick("##default", true, choice.OnByDefault))
                _session.SetChoiceOn(choice, !choice.OnByDefault);
            Lu.Tooltip(GroupSettings.DefaultHelp);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(Theme.S(60), ImGui.GetContentRegionAvail().X - (ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X) * 2));
            string name = choice.Name;
            if (ImGui.InputText("##name", ref name, 128) && name.Trim().Length > 0)
            {
                _choiceTaken = PortValidator.NameTaken(group.Choices.Where(c => c != choice).Select(c => c.Name), name) ? choice.Id : null;
                if (_choiceTaken == null)
                    _session.RenameChoice(group, choice, name);
            }
            bool typing = ImGui.IsItemActive();
            ImGui.SameLine();
            if (_descriptions.Draw(choice.Id, choice.Description, out var description))
                _session.SetChoiceDescription(choice, description);
            ImGui.SameLine();
            if (Lu.IconButton("remove", FontAwesomeIcon.Trash, group.Combining ? "Remove, with every combination it is in" : "Remove"))
                AskRemove(group, choice);
            if (_choiceTaken == choice.Id && typing)
                ImGui.TextColored(Theme.Warn, $"{group.Name} has an option with that name already.");
            if (group.Imc != null)
            {
                ImGui.Indent(Theme.S(28));
                ImcItemPanel.Parts(choice.Parts, PortSession.OtherParts(group, choice), parts => _session.SetParts(group, choice, parts));
                ImGui.Unindent(Theme.S(28));
            }
            ImGui.PopID();
        }
    }

    // The choice whose typed name another one has.
    private Guid? _choiceTaken;

    private void AskRemove(PackGroup group, PackChoice choice)
    {
        if (group.Imc != null)
        {
            Ask("Remove option?", $"Remove \"{choice.Name}\" from \"{group.Name}\"?", null, "Remove", () => _session.RemoveChoice(group, choice), danger: true);
            return;
        }
        int bit = group.Choices.IndexOf(choice);
        var gone = group.Options.Where((_, i) => (i >> bit & 1) != 0).ToList();
        Ask("Remove option?", $"Remove \"{choice.Name}\" from \"{group.Name}\"?", $"{gone.Count} combination(s) go with it. Their items return to Default files."
            + (Lost(gone) is { } lost ? $"\n{lost}" : string.Empty), "Remove", () => _session.RemoveChoice(group, choice), danger: true);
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
            {
                ImGui.Separator();
                continue;
            }
            bool pressed = ImGui.MenuItem(SetupActions.Label(entry), string.Empty, false, entry.Enabled);
            if (entry.Why != null)
                Lu.Tooltip(entry.Why);
            if (!pressed)
                continue;
            if (entry.Action == SetupAction.GoTo)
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
            var key = Confirm.Keys(fieldFirst: true);
            Lu.HintWrapped("An option group players choose from in Penumbra.");
            Lu.Label("Name");
            ImGui.SetNextItemWidth(Theme.S(320));
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            bool enter = ImGui.InputText("##packnewgroup", ref _newName, 128, ImGuiInputTextFlags.EnterReturnsTrue) || key == DialogKey.Confirm;
            Lu.Label("Selection type");
            foreach (var (type, label) in NewTypes)
            {
                if (type != ModGroupType.Single)
                    ImGui.SameLine();
                if (ImGui.RadioButton($"{label}##new{type}", _newType == type))
                    _newType = type;
                Lu.Tooltip(ResourceStyle.GroupTypeHelp(type));
            }
            bool imc = _newType == ModGroupType.Imc;
            if (imc)
            {
                _newItem.Draw();
                ImGui.TextColored(Theme.Muted, "A model with part tags gets such a group by itself.");
            }

            var trimmed = _newName.Trim();
            var problem = trimmed.Length == 0 ? "Enter a name."
                        : _session.Groups.Any(g => string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)) ? "A group with that name already exists."
                        : imc ? MetaEntryForm.Problem(_newItem.Json) : null;
            if (problem != null)
                ImGui.TextColored(Theme.Warn, problem);
            ImGui.Spacing();
            using (Lu.Disabled(problem != null))
            {
                if ((Lu.PrimaryButton("Create group", FontAwesomeIcon.FolderPlus, width: Theme.S(140)) || enter) && problem == null)
                {
                    var group = imc ? _session.AddImcGroup(trimmed, _newItem.Json)
                        : _newType == ModGroupType.Combining ? _session.AddCombiningGroup(trimmed) : _session.AddGroup(trimmed, _newType == ModGroupType.Multi);
                    GroupMade?.Invoke();
                    _session.Focus(Target.ForPackGroup(group.Id));
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        Lu.CenterNextPopup();
        if (ImGui.BeginPopupModal(NewOptionPopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var key = Confirm.Keys();
            var group = _newOptionGroup;
            if (group == null || !_session.Groups.Contains(group))
            {
                ImGui.CloseCurrentPopup();
            }
            else
            {
                ImGui.TextUnformatted($"New option in {group.Name}");
                if (_justAdded != null)
                    ImGui.TextColored(Theme.Good, $"Added {_justAdded}.");
                Lu.Label("Name");
                ImGui.SetNextItemWidth(Theme.S(320));
                if (ImGui.IsWindowAppearing() || _focusName)
                    ImGui.SetKeyboardFocusHere();
                _focusName = false;
                bool enter = ImGui.InputTextWithHint("##packnewoption", "Red, Short, Matte", ref _newName, 128, ImGuiInputTextFlags.EnterReturnsTrue) || key == DialogKey.Confirm;
                var trimmed = _newName.Trim();
                var problem = trimmed.Length == 0 ? "Enter a name."
                            : PortValidator.NameTaken(PortSession.PickNames(group), trimmed) ? $"{group.Name} already has an option with that name." : null;
                var full = PortSession.WhyNoNewOption(group);
                problem ??= full;
                if (problem != null)
                    ImGui.TextColored(Theme.Warn, problem);
                ImGui.Spacing();
                using (Lu.Disabled(problem != null))
                {
                    if ((Lu.PrimaryButton("Add option", FontAwesomeIcon.Plus, width: Theme.S(140)) || enter) && problem == null)
                    {
                        if (group.HasChoices)
                        {
                            _session.AddChoice(group, trimmed);
                            _session.Focus(Target.ForPackGroup(group.Id));
                        }
                        else if (_session.AddOption(group, trimmed) is { } option)
                            _session.Focus(Target.ForPackOption(PackPlace.Of(group.Id, option.Id)));
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Add another", new Vector2(Theme.S(120), 0)) && problem == null
                        && (group.HasChoices ? _session.AddChoice(group, trimmed) != null : _session.AddOption(group, trimmed) != null))
                    {
                        _justAdded = trimmed;
                        _newName = string.Empty;
                        _focusName = true;
                    }
                }
                Lu.Tooltip("Adds this option and stays open for the next.");
                ImGui.SameLine();
                if (ImGui.Button(_justAdded != null ? "Done" : "Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
                    ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        Lu.CenterNextPopup();
        if (ImGui.BeginPopupModal(RenamePopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var key = Confirm.Keys();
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
                bool enter = ImGui.InputText("##packrename", ref _renameText, 128, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll)
                             || key == DialogKey.Confirm;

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
                if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
                    ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        Confirm.Modal(_ask?.Title ?? AskPopupId, () =>
        {
            ImGui.TextUnformatted(_ask?.Question ?? string.Empty);
            if (_ask?.Detail is { } detail)
                ImGui.TextColored(Theme.Muted, detail);
        }, _ask?.Confirm ?? "OK", () =>
        {
            var run = _ask?.Do;
            _ask = null;
            run?.Invoke();
        }, danger: _ask?.Danger == true);

        Confirm.Modal(RemoveGroupPopupId, () =>
        {
            ImGui.TextUnformatted($"Remove group \"{_removeGroup?.Name}\" and its {(_removeGroup != null ? PortSession.PickNames(_removeGroup).Count() : 0)} option(s)?");
            if (_removeGroup?.Imc == null)
                ImGui.TextColored(Theme.Muted, "Its items return to Default files.");
            NoteLost(_removeGroup?.Options);
            if (_removeGroup != null && _session.VariantSlotsOf(_removeGroup).Count > 0)
                ImGui.TextColored(Theme.Muted, "Its variant textures and models are taken out of the setup.");
        }, "Remove", () =>
        {
            if (_removeGroup != null)
                _session.RemoveGroup(_removeGroup);
            _removeGroup = null;
        }, danger: true);

        Confirm.Modal(RemoveOptionPopupId, () =>
        {
            ImGui.TextUnformatted($"Remove \"{_removeOption?.Option.Name}\" from \"{_removeOption?.Group.Name}\"?");
            ImGui.TextColored(Theme.Muted, "Its items return to Default files.");
            NoteLost(_removeOption is { } going ? [going.Option] : null);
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
