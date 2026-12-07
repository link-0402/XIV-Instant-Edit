using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The structure of the mod Build mode makes: an option (or the default files) in the centre with
/// everything put into it — items, files on their own, variant files — or a group with its options;
/// and in the inspector, their names, descriptions, how a group's options are picked and their order.
/// Also the popups that make and take out groups and options.
/// </summary>
internal sealed class PackStructureView
{
    private const string NewGroupPopupId     = "New group##StudioPackNewGroup";
    private const string NewOptionPopupId    = "New option##StudioPackNewOption";
    private const string RemoveGroupPopupId  = "Remove group?##StudioPackRemoveGroup";
    private const string RemoveOptionPopupId = "Remove option?##StudioPackRemoveOption";
    private const string RenamePopupId       = "Rename##StudioPackRename";

    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly TextureThumbnailCache _thumbs;

    private string _newName = string.Empty;
    private bool _newMulti;
    private PackGroup? _newOptionGroup;
    private string? _nameTaken;
    private PackGroup? _removeGroup;
    private (PackGroup Group, PackOption Option)? _removeOption;
    private (PackGroup Group, PackOption? Option)? _rename;
    private string _renameText = string.Empty;
    private string? _openPopup;

    public PackStructureView(StudioHost host, PortSession session, TextureThumbnailCache thumbs)
    {
        _host  = host;
        _session = session;
        _thumbs  = thumbs;
    }

    /// <summary>Whether the selection is part of the structure (an option, the default files, or a group), which this view shows.</summary>
    public bool Shows(Target? selection) => selection is { Kind: TargetKind.Option or TargetKind.Group };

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
        if (_session.PlaceOf(item) == place)
            return;
        _session.SetPlace(item, place);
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
            case { Kind: TargetKind.Option } o when _session.Exists(o.Option):
                DrawOptionCanvas(o.Option);
                break;
            default:
                Lu.Hint("This entry is no longer in the mod.");
                break;
        }
    }

    private void DrawOptionCanvas(string place)
    {
        var found = _session.Find(place);
        var contents = _session.ContentsOf(place);
        int items = contents.Count(c => c.Kind == PlacedKind.Item);
        int files = contents.Count - items;

        var actions = new List<TileAction>();
        if (found is { } f)
        {
            actions.Add(new TileAction(FontAwesomeIcon.ArrowUp, "Move up", () => _session.MoveOption(f.Group, f.Group.Options.IndexOf(f.Option), -1)));
            actions.Add(new TileAction(FontAwesomeIcon.ArrowDown, "Move down", () => _session.MoveOption(f.Group, f.Group.Options.IndexOf(f.Option), +1)));
            actions.Add(new TileAction(FontAwesomeIcon.Trash, "Remove option", () => AskRemove(f.Group, f.Option), Theme.Bad));
        }

        Tile.Draw(new TileSpec
        {
            Id        = "optionheader",
            Title     = found?.Option.Name ?? "Default files",
            Subtitle  = found is { } g ? $"{g.Group.Name} · {(g.Group.Multi ? "pick any" : "pick one")}" : "Always active while the mod is enabled",
            Detail    = $"{items} item(s), {files} separate file(s)",
            Icon      = found == null ? FontAwesomeIcon.CheckCircle : found.Value.Group.Multi ? FontAwesomeIcon.CheckSquare : FontAwesomeIcon.DotCircle,
            IconColor = Theme.Accent,
            Actions   = actions,
            Large     = true,
            Selected  = true,
            Tooltip   = "Drop gear from the item browser here.",
        }, new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(large: true)));
        if (SubjectDrop.Target() is { } subject)
            DropItemInto(subject, place);

        ImGui.Spacing();
        if (contents.Count == 0)
        {
            Lu.HintWrapped(found == null
                ? "Nothing in the default files yet."
                : "Nothing here yet. Drop gear here, or use Goes into on an item.");
            if (found != null)
                DrawEmptyHint();
            return;
        }

        if (!ImGui.BeginChild("##placed", new Vector2(-1, -1), false))
        {
            ImGui.EndChild();
            return;
        }
        float width = ImGui.GetContentRegionAvail().X;
        var tileH = Tile.Height(detail: true);
        int index = 0;
        foreach (var kind in new[] { PlacedKind.Item, PlacedKind.Model, PlacedKind.Material, PlacedKind.Texture, PlacedKind.Variant })
        {
            var ofKind = contents.Where(c => c.Kind == kind).ToList();
            if (ofKind.Count == 0)
                continue;
            ImGui.Spacing();
            ImGui.TextColored(Theme.Accent, kind switch
            {
                PlacedKind.Item     => $"Items ({ofKind.Count}), with their files",
                PlacedKind.Model    => $"Separate models ({ofKind.Count})",
                PlacedKind.Material => $"Separate materials ({ofKind.Count}), with their textures",
                PlacedKind.Texture  => $"Separate textures ({ofKind.Count})",
                _                   => $"Variant files ({ofKind.Count})",
            });
            foreach (var placed in ofKind)
                DrawPlaced(placed, index++, new Vector2(width, tileH));
        }
        ImGui.EndChild();
    }

    private void DrawEmptyHint()
    {
        ImGui.Spacing();
        var zone = DropZone.Draw("dropgear", "Drop gear from the item browser here", FontAwesomeIcon.Tshirt,
            new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(56)), null);
        if (zone.Clicked)
            _session.GoToStage(StageId.Browse);
        if (SubjectDrop.Target() is { } subject && _session.Selection is { Kind: TargetKind.Option } o)
            DropItemInto(subject, o.Option);
    }

    private void DrawPlaced(Placed placed, int index, Vector2 size)
    {
        var item = placed.Item;
        uint icon = placed.Kind == PlacedKind.Item ? GameIcons.Of(item.Subject) : 0;
        Action<float>? thumb = null;
        if (icon != 0)
            thumb = side => GameIcons.Draw(icon, side);
        else if (placed.File != null && FileDrop.IsImage(placed.File) && _host.Configuration.ShowThumbnails)
            thumb = side => _thumbs.DrawFile(placed.File, side);

        var result = Tile.Draw(new TileSpec
        {
            Id        = $"placed{index}",
            Title     = placed.Label,
            Subtitle  = placed.Detail,
            Detail    = placed.File,
            Icon      = placed.Kind switch
            {
                PlacedKind.Item     => GameIcons.Glyph(item.Subject),
                PlacedKind.Model    => FontAwesomeIcon.Cube,
                PlacedKind.Material => FontAwesomeIcon.Palette,
                _                   => placed.Target.Kind == TargetKind.Model ? FontAwesomeIcon.Cube : FontAwesomeIcon.Image,
            },
            IconColor = Theme.Accent,
            DrawThumb = thumb,
            Tooltip   = placed.Kind == PlacedKind.Item ? "Click to edit. Drag onto an option on the left to move it." : "Click to edit.",
            AfterButton = placed.Kind == PlacedKind.Item ? () => SubjectDrop.Source(item.Subject, true, hint: "Drop onto an option to move it.") : null,
        }, size);
        if (result.Clicked)
            _session.Focus(placed.Target);
    }

    private void DrawGroupCanvas(PackGroup group)
    {
        var actions = new List<TileAction>
        {
            new(FontAwesomeIcon.Plus, "Add option", () => BeginNewOption(group), Enabled: !group.Multi || group.Options.Count < PortSession.MaxMultiOptions),
            new(FontAwesomeIcon.ArrowUp, "Move group up", () => _session.MoveGroup(group, -1)),
            new(FontAwesomeIcon.ArrowDown, "Move group down", () => _session.MoveGroup(group, +1)),
            new(FontAwesomeIcon.Trash, "Remove group", () => AskRemove(group), Theme.Bad),
        };
        Tile.Draw(new TileSpec
        {
            Id        = "groupheader",
            Title     = group.Name,
            Subtitle  = group.Multi ? "Players can pick any number of options" : "Players pick one option",
            Detail    = $"{group.Options.Count} option(s)",
            Icon      = group.Multi ? FontAwesomeIcon.CheckSquare : FontAwesomeIcon.DotCircle,
            IconColor = Theme.Accent,
            Actions   = actions,
            Large     = true,
            Selected  = true,
        }, new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height(large: true)));

        ImGui.Spacing();
        if (!ImGui.BeginChild("##options", new Vector2(-1, -1), false))
        {
            ImGui.EndChild();
            return;
        }
        float width = ImGui.GetContentRegionAvail().X;
        float tileH = Tile.Height(detail: true);
        for (int i = 0; i < group.Options.Count; i++)
        {
            var option = group.Options[i];
            var place = PackPlace.Of(group.Id, option.Id);
            var contents = _session.ContentsOf(place);
            var image = contents.FirstOrDefault(c => c.File != null && FileDrop.IsImage(c.File))?.File;
            int index = i;
            var result = Tile.Draw(new TileSpec
            {
                Id        = $"opt{option.Id}",
                Title     = option.Name,
                Subtitle  = contents.Count == 0 ? "Nothing added yet" : Describe(contents),
                SubtitleColor = contents.Count == 0 ? Theme.Faint : null,
                Detail    = option.Description.Length > 0 ? option.Description.Replace('\n', ' ') : null,
                Icon      = group.Multi ? FontAwesomeIcon.CheckSquare : FontAwesomeIcon.DotCircle,
                IconColor = Theme.Muted,
                DrawThumb = image != null && _host.Configuration.ShowThumbnails ? side => _thumbs.DrawFile(image, side) : null,
                Actions   = new[]
                {
                    new TileAction(FontAwesomeIcon.ArrowUp, "Move up", () => _session.MoveOption(group, index, -1), Enabled: index > 0),
                    new TileAction(FontAwesomeIcon.ArrowDown, "Move down", () => _session.MoveOption(group, index, +1), Enabled: index < group.Options.Count - 1),
                },
                Tooltip   = "Click to view contents. Drop gear here to add it.",
            }, new Vector2(width, tileH));
            if (result.Clicked)
                _session.Focus(Target.ForPackOption(place));
            if (SubjectDrop.Target() is { } subject)
                DropItemInto(subject, place);
        }

        var takes = !group.Multi || group.Options.Count < PortSession.MaxMultiOptions;
        if (DropZone.Draw("+option", takes ? "Add option" : $"At most {PortSession.MaxMultiOptions} options", FontAwesomeIcon.Plus,
                new Vector2(width, Theme.T(34)), null).Clicked && takes)
            BeginNewOption(group);
        ImGui.EndChild();
    }

    private static string Describe(List<Placed> contents)
    {
        var parts = new List<string>();
        int items = contents.Count(c => c.Kind == PlacedKind.Item);
        int variants = contents.Count(c => c.Kind == PlacedKind.Variant);
        int own = contents.Count - items - variants;
        if (items > 0) parts.Add($"{items} item(s)");
        if (own > 0) parts.Add($"{own} separate file(s)");
        if (variants > 0) parts.Add(string.Join(", ", contents.Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).Take(3)) + (variants > 3 ? " and more" : string.Empty));
        return string.Join(" · ", parts);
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

    public void DrawPopups()
    {
        if (_openPopup != null)
        {
            ImGui.OpenPopup(_openPopup);
            _openPopup = null;
        }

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
