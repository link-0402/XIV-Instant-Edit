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
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// What the left pane does in one mode: the modpack being built (<see cref="DraftContentsActions"/>) or
/// an open mod (<c>LiveContentsActions</c>). <see cref="PackContents"/> lays out the rows, headings and
/// buttons; the mode lists the rows, draws their tiles and answers clicks, drops and menus.
/// </summary>
internal interface IContentsActions
{
    /// <summary>Whether there is something to list yet.</summary>
    bool Ready { get; }
    void DrawWaiting();

    bool ByOption { get; set; }
    string ByOptionHelp { get; }
    string ByItemHelp { get; }

    bool ShowFilter { get; }
    string FilterHint { get; }
    string AddFromGameHelp { get; }

    List<ContentsRow> Rows(string filter, ContentsFolding folding, ContentsRowCache cache);

    /// <summary>Nothing is listed: an empty mod, or nothing matches <paramref name="filtered"/>'s filter.</summary>
    void DrawEmpty(bool filtered);
    /// <summary>Under the rows: a hint about what to do next.</summary>
    void DrawAfterRows();

    /// <summary>The row something asked to bring into view ("go to" from an issue), or -1.</summary>
    int RevealIndex(IReadOnlyList<ContentsRow> rows);
    bool IsPicked(ContentsRow row);
    /// <param name="fromKeys">Picked with the arrow keys: the list only scrolls as far as it must.</param>
    void Pick(ContentsRow row, bool fromKeys);

    void DrawModTile(Vector2 size);
    /// <summary>The tile of a place, group, item or entry row.</summary>
    void DrawTile(ContentsRow row, Vector2 size, float indent, bool picked, ContentsFolding folding);

    /// <summary>Drops on the whole list, right after it is drawn.</summary>
    void DropOnList();
    /// <summary>Menus and dialogs the tiles opened, outside the virtualised list.</summary>
    void DrawMenus();

    void AddFromGame();
    void BeginNewGroup();

    /// <summary>The rows marked with Ctrl or Shift and a click.</summary>
    ContentsMarks Marks { get; }
    /// <summary>The window's shortcut keys, or null where there are none.</summary>
    global::InstantEdit.Ui.Timeline.ShortcutKeys? Keys { get; }
    /// <summary>What a shortcut does on a row, and on every other marked one when it is marked.</summary>
    void Run(ContentsRow row, ContentsCommand command);

    // ── The Overview (see PackOverview) ──────────────────────────────────────

    void DrawOverviewHeader(Vector2 size);
    string OverviewItemsLabel { get; }
    /// <summary>Said under the items heading while they are not known yet, or null.</summary>
    string? ItemsNote { get; }
    IReadOnlyList<ContentsGroup> OverviewGroups { get; }
    void DrawGroupCard(ContentsGroup group, Vector2 size);
    /// <summary>The entries no item takes (an open mod's Other files); none for the modpack.</summary>
    IReadOnlyList<ResourceRoot> OtherFiles { get; }
    /// <summary>The Overview inspector's part under the mod's details.</summary>
    void DrawSummary();
}

/// <summary>The left pane of the modpack being built: nothing is written until Build.</summary>
internal sealed class DraftContentsActions : IContentsActions
{
    private const string ModMenuId     = "##packmodmenu";
    private const string DefaultMenuId = "##packdefaultmenu";
    private const string GroupMenuId   = "##packgroupmenu";
    private const string OptionMenuId  = "##packoptionmenu";
    private const string ItemMenuId    = "##packitemmenu";

    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly PortEditor _editor;
    private readonly PackStructureView _structure;
    private readonly TextureThumbnailCache _thumbs;

    private PackGroup? _menuGroup;
    private (PackGroup Group, PackOption Option)? _menuOption;
    private IReadOnlyList<PortItem> _menuItems = [];
    private string? _openMenu;

    public ContentsMarks Marks { get; } = new();
    public global::InstantEdit.Ui.Timeline.ShortcutKeys? Keys => _host.Keys;

    public DraftContentsActions(StudioHost host, PortSession session, PortEditor editor, PackStructureView structure, TextureThumbnailCache thumbs)
    {
        _host      = host;
        _session   = session;
        _editor    = editor;
        _structure = structure;
        _thumbs    = thumbs;

        // Listed by item the list shows no groups: a group made there turns it to options, where the new one is.
        _structure.GroupMade = () =>
        {
            if (!ByOption)
                ByOption = true;
        };
    }

    public bool Ready => _session.Loaded;

    public void DrawWaiting()
    {
        Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Muted);
        ImGui.SameLine();
        Lu.Hint("Loading game items");
    }

    public bool ByOption
    {
        get => _host.Configuration.PackByOption;
        set
        {
            _host.Configuration.PackByOption = value;
            _host.Configuration.Save();
        }
    }

    public string ByOptionHelp => "How the mod will be laid out in Penumbra.";
    public string ByItemHelp => "List every item in the modpack.";

    public bool ShowFilter => _session.Items.Count > 6 || ByOption && _session.Groups.Sum(g => g.Options.Count) > 8;
    public string FilterHint => ByOption ? "Filter by option, name or ID" : "Filter by name or ID";
    public string AddFromGameHelp => "Find what your files replace, and add it to the modpack.";

    // A modpack is small, and its places change without a revision to key on: listed every frame, as before.
    public List<ContentsRow> Rows(string filter, ContentsFolding folding, ContentsRowCache cache)
        => ContentsRows.Draft(_session.Items, _session.Groups, _session.PlaceOf, ByOption, filter, folding, ByOption ? _session.PartsGroups() : null);

    public void DrawEmpty(bool filtered)
    {
        if (filtered)
            Lu.Hint("Nothing matches the filter.");
        else
            Lu.HintWrapped(EmptyHint);
    }

    private static string EmptyHint => SubjectDrop.IsDragging
        ? "Drop here to add to the modpack."
        : "Nothing here yet. Add gear, a character feature or an animation from the game.";

    public void DrawAfterRows()
    {
        if (!ByOption)
            return;
        ImGui.Spacing();
        if (_session.Items.Count == 0)
            Lu.HintWrapped(EmptyHint);
        else if (_session.Groups.Count == 0)
            Lu.HintWrapped("Everything goes into the default files. Create an option group below to give players choices.");
    }

    public int RevealIndex(IReadOnlyList<ContentsRow> rows)
    {
        for (int i = 0; i < rows.Count; i++)
            if (TargetOf(rows[i]) is { } target && _session.TakeScrollRequest(target))
                return i;
        return -1;
    }

    private static Target? TargetOf(ContentsRow row) => row switch
    {
        { Kind: ContentsRowKind.Item, Item: { } item }   => new Target(TargetKind.Item, item.Key),
        { Kind: ContentsRowKind.Part, Group.Parts: { } view, Part: { } part } => PartsGroupViews.PartTarget(view, part),
        { Kind: ContentsRowKind.Group, Group.Parts: { } view } => Target.ForPackGroup(view.Id),
        { Kind: ContentsRowKind.Group, Group: { } group } => Target.ForPackGroup(group.Pack!.Id),
        { Kind: ContentsRowKind.Place, Place: { } place } => Target.ForPackOption(place.Place),
        _                                                => null,
    };

    public bool IsPicked(ContentsRow row) => row switch
    {
        { Kind: ContentsRowKind.Item, Item: { } item } => _session.ActiveStage != StageId.ModInfo && !_structure.Shows(_session.Selection)
                                                          && _session.Selection is { } s && s.Item == item.Key,
        { Kind: ContentsRowKind.Part, Group.Parts: { } view, Part: { } part } => _session.Selection == PartsGroupViews.PartTarget(view, part),
        { Kind: ContentsRowKind.Group, Group: { } group } => _session.Selection is { Kind: TargetKind.Group, Index: < 0 } s && s.Root == group.Key,
        { Kind: ContentsRowKind.Place, Place: { } place } => _session.Selection == Target.ForPackOption(place.Place),
        _ => false,
    };

    public void Pick(ContentsRow row, bool fromKeys)
    {
        if (TargetOf(row) is not { } target)
            return;
        _session.Focus(target);
        if (fromKeys)
            _session.TakeScrollRequest(target);   // the list keeps it in view itself
    }

    public void DrawModTile(Vector2 size)
    {
        var cfg  = _host.Configuration;
        var name = string.IsNullOrWhiteSpace(_session.ModName) ? _session.DefaultModName() : _session.ModName.Trim();
        var subtitle = string.Join(" · ", new[] { cfg.ModAuthor, string.IsNullOrWhiteSpace(cfg.ModVersion) ? null : $"v{cfg.ModVersion}" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

        var badges = new List<Badge>();
        if (_host.Builds.LastReport is { } report)
        {
            bool ok = report.FatalError == null && !report.Cancelled && report.Failed == 0;
            badges.Add(new Badge(ok ? "built" : "last build failed", ok ? Theme.Good : Theme.Bad, report.Summary()));
        }
        if (_session.Groups.Count > 0)
            badges.Add(new Badge($"{_session.Groups.Count} group(s)", Theme.Muted, string.Join("\n", _session.Groups.Select(g => $"{g.Name} ({PortSession.PickNames(g).Count()} options)"))));

        int errors   = PortValidator.Count(_session.Issues, Severity.Error);
        int warnings = PortValidator.Count(_session.Issues, Severity.Warning);
        var result = Tile.Draw(new TileSpec
        {
            Id         = "mod",
            Title      = name,
            TitleColor = string.IsNullOrWhiteSpace(_session.ModName) ? Theme.Muted : null,
            Subtitle   = subtitle.Length > 0 ? subtitle : "New mod",
            Detail     = $"{_session.Items.Count} item(s) · builds {PortSession.SanitizeFolderName(name)}",
            Icon       = FontAwesomeIcon.BoxOpen,
            IconColor  = Theme.Accent,
            Badges     = badges,
            Selected   = _session.ActiveStage == StageId.ModInfo,
            Issue      = errors > 0 ? Severity.Error : warnings > 0 ? Severity.Warning : null,
            IssueText  = errors + warnings > 0 ? $"{errors} error(s), {warnings} warning(s) in the modpack" : null,
            Tooltip    = "The mod this modpack builds: its name, description and everything in it.",
        }, size);

        if (result.Clicked)
            _session.GoToStage(StageId.ModInfo);
        if (result.RightClicked)
            _openMenu = ModMenuId;
        if (SubjectDrop.Target() is { } dropped)
            _session.AddItem(dropped);
    }

    public void DrawTile(ContentsRow row, Vector2 size, float indent, bool picked, ContentsFolding folding)
    {
        switch (row)
        {
            case { Kind: ContentsRowKind.Item, Item: { } item }:    DrawItem(row, item, size, indent, picked); break;
            case { Kind: ContentsRowKind.Group, Group: { Parts: { } view } group }:
                PartsGroupTiles.DrawGroup(group, view, size, picked, folding, () => _session.Focus(Target.ForPackGroup(view.Id)));
                break;
            case { Kind: ContentsRowKind.Part, Group.Parts: { } view, Part: { } part }:
                PartsGroupTiles.DrawPart(view, part, size, indent, picked, () => _session.Focus(PartsGroupViews.PartTarget(view, part)));
                break;
            case { Kind: ContentsRowKind.Group, Group: { } group }: DrawGroup(group, size, picked, folding); break;
            case { Kind: ContentsRowKind.Place, Place: { } place }: DrawPlace(row, place, size, indent, picked); break;
        }
    }

    /// <summary>A click on a row: true when Ctrl or Shift was held and it only marked it.</summary>
    private bool Marking(ContentsRow row) => Marks.Click(row, ImGui.GetIO().KeyCtrl, ImGui.GetIO().KeyShift);

    /// <summary>The items an action on one covers: every marked one when it is marked.</summary>
    private IReadOnlyList<PortItem> Together(ContentsRow row) => Marks.With(row).Select(r => r.Item).OfType<PortItem>().ToList();

    /// <summary>The options a drag of one carries: every marked one when it is marked.</summary>
    private IReadOnlyList<PackEntry> Together(PackEntry entry)
    {
        var marked = Marks.Marked.Select(r => r.Place).Where(p => p is { Pack: not null, Group.Pack: not null })
            .Select(p => new PackEntry(p!.Group!.Pack!.Id, p.Pack!.Id, p.Pack.Name)).ToList();
        return entry.Option != null && marked.Any(e => e.Option == entry.Option) ? marked : [entry];
    }

    /// <summary>Puts gear, or the dragged item and the ones marked with it, into a place.</summary>
    private void DropInto(PortSubject subject, string place)
    {
        var marked = Marks.Marked.Select(r => r.Item).OfType<PortItem>().ToList();
        if (marked.All(i => i.Key != subject.Key))
            _structure.DropItemInto(subject, place);
        else
            PutInto(marked, place);
    }

    private void PutInto(IReadOnlyList<PortItem> items, string place)
    {
        var refused = items.Select(i => _session.WhyNotPlace(i, place)).OfType<string>().FirstOrDefault();
        var moved = items.Where(i => _session.PlaceOf(i) != place && _session.SetPlace(i, place)).ToList();
        if (refused != null)
            _session.Notify(refused, Severity.Warning);
        else if (moved.Count > 0)
            _session.Notify($"{(moved.Count == 1 ? $"{moved[0].Subject.DisplayName} goes" : $"{moved.Count} items go")} into {_session.Label(place)}.", Severity.Info);
    }

    private void AskRemove(IReadOnlyList<PortItem> items)
    {
        if (items is [var one])
            _editor.AskRemoveItem(one);
        else if (items.Count > 0)
            _structure.AskRemove(items);
    }

    public void Run(ContentsRow row, ContentsCommand command)
    {
        switch (row)
        {
            case { Kind: ContentsRowKind.Item } when command == ContentsCommand.Remove:
                AskRemove(Together(row));
                break;
            case { Kind: ContentsRowKind.Group, Group.Pack: { } group }:
                switch (command)
                {
                    case ContentsCommand.Rename:    _structure.BeginRename(group); break;
                    case ContentsCommand.Remove:    _structure.AskRemove(group); break;
                    case ContentsCommand.Duplicate: _session.Duplicate(group); break;
                    case ContentsCommand.Copy:      _session.CopyGroup(group); break;
                    case ContentsCommand.Paste:     _structure.Paste(PasteOn(group)); break;
                }
                break;
            case { Kind: ContentsRowKind.Place, Place: { Pack: { } option, Group.Pack: { } group } }:
                switch (command)
                {
                    case ContentsCommand.Rename:    _structure.BeginRename(group, option); break;
                    case ContentsCommand.Remove:
                        _structure.AskRemove(Marks.With(row).Select(r => r.Place).Where(p => p is { Pack: not null, Group.Pack: not null })
                            .Select(p => (p!.Group!.Pack!, p.Pack!)).ToList());
                        break;
                    case ContentsCommand.Duplicate: _session.Duplicate(group, option); break;
                    case ContentsCommand.Copy:      _session.CopyOption(group, option); break;
                    case ContentsCommand.Cut:       _session.CutOption(group, option); break;
                    // As a list pastes: after the row. A group goes beside the groups.
                    case ContentsCommand.Paste when !_session.PasteAfter(group, option): _structure.Paste(PackPaste.NewGroup); break;
                }
                break;
            case { Kind: ContentsRowKind.Place, Place.IsDefault: true } when command == ContentsCommand.Paste:
                _structure.Paste(PackPaste.IntoPlace(PackPlace.Default));
                break;
        }
    }

    /// <summary>A paste on a group: a copied group goes into the modpack beside it, an option into it.</summary>
    private PackPaste PasteOn(PackGroup group) => _session.CopyIsGroup ? PackPaste.NewGroup : PackPaste.Into(group.Id);

    /// <summary>An item's tile. Laid out by option it can be dragged to another option, and gear dropped on it goes into its option.</summary>
    private void DrawItem(ContentsRow row, PortItem item, Vector2 size, float indent, bool picked)
    {
        var place = ByOption ? _session.PlaceOf(item) : null;
        var result = ItemTile.Draw(_session, item, size, indent, picked, placeBadge: !ByOption,
            new[] { new TileAction(FontAwesomeIcon.Trash, "Remove from the modpack (keeps its set-up)", () => _editor.AskRemoveItem(item), Theme.Bad) },
            place != null ? () => SubjectDrop.Source(item.Subject, true, hint: "Drop onto an option to move it.") : null);

        if (result.Clicked && !Marking(row))
            _session.Focus(new Target(TargetKind.Item, item.Key));
        if (result.RightClicked)
        {
            _menuItems = Together(row);
            _openMenu = ItemMenuId;
        }
        if (SubjectDrop.Target() is { } dropped)
        {
            if (place != null)
                DropInto(dropped, place);
            else
                _session.AddItem(dropped);
        }
    }

    private void DrawGroup(ContentsGroup row, Vector2 size, bool picked, ContentsFolding folding)
    {
        var group = row.Pack!;
        bool takes = row.WhyNoOption == null;
        var badges = new List<Badge> { new(ResourceStyle.GroupTypeLabel(row.Type), Theme.Muted, ResourceStyle.GroupTypeHelp(row.Type)) };
        if (_session.VariantSlotsOf(group) is { Count: > 0 } slots)
            badges.Add(new Badge("variants", Theme.Accent, $"Filled by {string.Join(", ", slots.Select(s => s.Label))}."));
        var subtitle = group.Combining ? $"{group.Choices.Count} option(s), {group.Options.Count} combination(s)" : $"{PortSession.PickNames(group).Count()} option(s)";

        var result = Tile.Draw(new TileSpec
        {
            Id        = $"grp{group.Id}",
            Expanded  = !folding.IsFolded(ContentsFolding.GroupKey(row)),
            Title     = group.Name,
            Subtitle  = subtitle,
            Icon      = ResourceStyle.GroupIcon(row.Type),
            IconColor = Theme.Accent,
            Badges    = badges,
            Actions   = new[] { new TileAction(FontAwesomeIcon.Plus, row.WhyNoOption ?? $"Add an option to {group.Name}",
                () => _structure.BeginNewOption(group), Enabled: takes) },
            Selected  = picked,
            PackMoveReject = (e, at) => _session.WhyNotMove(e, new PackDrop(null, group.Id, at)),
            PackMoveHint   = (e, at) => _session.MoveHint(e, new PackDrop(null, group.Id, at)),
            PackMoveEdges  = e => e.Option == null,
            AfterButton    = () => PackEntryDrop.Source(new PackEntry(group.Id, null, group.Name), subtitle),
        }, size);

        if (result.Toggled)
            folding.Toggle(ContentsFolding.GroupKey(row));
        else if (result.Clicked)
        {
            Marks.Clear();
            _session.Focus(Target.ForPackGroup(group.Id));
        }
        if (result.RightClicked)
        {
            _menuGroup = group;
            _openMenu = GroupMenuId;
        }
        if (result.PackMoved is { } moved)
            _structure.Move(Together(moved.Entry), new PackDrop(null, group.Id, moved.At));
    }

    /// <summary>The default files (no group), or one option: what goes into it, as a tile that takes gear dropped from the browser.</summary>
    private void DrawPlace(ContentsRow listed, ContentsPlace row, Vector2 size, float indent, bool picked)
    {
        var place  = row.Place;
        var group  = row.Group?.Pack;
        var option = row.Pack;
        var contents = _session.ContentsOf(place);
        int items = contents.Count(c => c.Kind == PlacedKind.Item);
        int own = contents.Count(c => c.Kind is PlacedKind.Model or PlacedKind.Material or PlacedKind.Texture or PlacedKind.Animation);
        int variants = contents.Count(c => c.Kind == PlacedKind.Variant);
        var parts = new List<string>();
        if (items > 0) parts.Add($"{items} item(s)");
        if (own > 0) parts.Add($"{own} separate file(s)");
        if (variants > 0) parts.Add($"{variants} variant file(s)");
        bool ownMeta = _session.HasOwnMeta(place);
        if (ownMeta) parts.Add("own metadata");
        int extras = _session.ExtrasOf(place).Count;
        if (extras > 0) parts.Add($"{extras} added entries");
        if (parts.Count == 0) parts.Add(option == null ? "nothing yet" : "nothing here yet");

        var image = contents.FirstOrDefault(c => c.File != null && FileDrop.IsImage(c.File))?.File;
        var result = Tile.Draw(new TileSpec
        {
            Id        = $"place{place}",
            Indent    = indent,
            Title     = option?.Name ?? ContentsRows.DefaultName,
            Subtitle  = option == null ? $"Always on · {string.Join(" · ", parts)}" : string.Join(" · ", parts),
            SubtitleColor = contents.Count + extras == 0 && !ownMeta && option != null ? Theme.Faint : null,
            Icon      = ResourceStyle.OptionIcon(row.Group?.Type),
            IconColor = Theme.Muted,
            DrawThumb = image != null && _host.Configuration.ShowThumbnails ? side => _thumbs.DrawFile(image, side) : null,
            Selected  = picked,
            Tooltip   = option == null
                ? "Default files: always used while the mod is enabled. Drop gear here to add it."
                : $"{group!.Name} / {option.Name}\nDrop gear here to put it in this option.",
            PackMoveReject = (e, at) => _session.WhyNotMove(e, new PackDrop(place, null, at)),
            PackMoveHint   = (e, at) => _session.MoveHint(e, new PackDrop(place, null, at)),
            PackMoveEdges  = e => e.Option != null && option != null,
            AfterButton    = group is { Combining: false } && option != null
                ? () => PackEntryDrop.Source(new PackEntry(group.Id, option.Id, option.Name), string.Join(" · ", parts))
                : null,
        }, size);

        if (result.Clicked && !Marking(listed))
            _session.Focus(Target.ForPackOption(place));
        if (result.RightClicked && group != null && option != null)
        {
            _menuOption = (group, option);
            _openMenu = OptionMenuId;
        }
        else if (result.RightClicked && group == null)
            _openMenu = DefaultMenuId;
        if (SubjectDrop.Target() is { } dropped)
            DropInto(dropped, place);
        if (result.PackMoved is { } moved)
            _structure.Move(Together(moved.Entry), new PackDrop(place, null, moved.At));
    }

    public void DropOnList()
    {
        if (SubjectDrop.Target() is { } dropped)
            _session.AddItem(dropped);
    }

    public void DrawMenus()
    {
        if (_openMenu != null)
        {
            ImGui.OpenPopup(_openMenu);
            _openMenu = null;
        }

        if (ImGui.BeginPopup(ModMenuId))
        {
            ImGui.TextColored(Theme.Muted, string.IsNullOrWhiteSpace(_session.ModName) ? _session.DefaultModName() : _session.ModName.Trim());
            ImGui.Separator();
            PasteItem(PackPaste.NewGroup);
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(ItemMenuId))
        {
            var items = _menuItems.Where(_session.Items.Contains).ToList();
            if (items.Count > 0)
            {
                ImGui.TextColored(Theme.Muted, items is [var one] ? one.Subject.DisplayName : $"{items.Count} items");
                ImGui.Separator();
                var place = _session.PlaceOf(items[0]);
                if (PackPlaceUi.Menu(_session, items.All(i => _session.PlaceOf(i) == place) ? place : null,
                        to => items.Select(i => _session.WhyNotPlace(i, to)).OfType<string>().FirstOrDefault(), _structure.BeginNewGroup) is { } picked)
                    PutInto(items, picked);
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove from the modpack", "Del"))
                    AskRemove(items);
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(DefaultMenuId))
        {
            ImGui.TextColored(Theme.Muted, ContentsRows.DefaultName);
            ImGui.Separator();
            PasteItem(PackPaste.IntoPlace(PackPlace.Default));
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(GroupMenuId))
        {
            if (_menuGroup is { } group && _session.Groups.Contains(group))
            {
                ImGui.TextColored(Theme.Muted, group.Name);
                ImGui.Separator();
                if (ImGui.MenuItem("Add option"))
                    _structure.BeginNewOption(group);
                if (ImGui.MenuItem("Rename", "F2"))
                    _structure.BeginRename(group);
                if (ImGui.MenuItem("Duplicate", "Ctrl+D"))
                    _session.Duplicate(group);
                Lu.Tooltip(CopyHelp);
                ImGui.Separator();
                MoveItems(_session.Groups.IndexOf(group), _session.Groups.Count, delta => _session.MoveGroup(group, delta));
                ImGui.Separator();
                if (ImGui.MenuItem("Copy the group", "Ctrl+C"))
                    _session.CopyGroup(group);
                Lu.Tooltip(CopyHelp);
                PasteItem(PasteOn(group));
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove group", "Del"))
                    _structure.AskRemove(group);
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(OptionMenuId))
        {
            if (_menuOption is { } m && _session.Groups.Contains(m.Group) && m.Group.Options.Contains(m.Option))
            {
                ImGui.TextColored(Theme.Muted, $"{m.Group.Name} › {m.Option.Name}");
                ImGui.Separator();
                var place = PackPlace.Of(m.Group.Id, m.Option.Id);
                var why = _session.WhyNoPasteInto(place);
                if (ImGui.MenuItem(_session.CopiedMaterial is { } copied ? $"Paste \"{copied.Name}\" here" : "Paste material", "", false, why == null))
                    _session.PasteMaterialInto(place);
                Lu.Tooltip(why ?? "Pastes a separate copy used only when this option is enabled.");
                if (m.Group.Combining)
                {
                    PasteItem(PackPaste.IntoPlace(place));
                    ImGui.EndPopup();
                    return;
                }
                ImGui.Separator();
                if (ImGui.MenuItem("Rename", "F2"))
                    _structure.BeginRename(m.Group, m.Option);
                var full = PortSession.WhyNoDuplicate(m.Group);
                if (ImGui.MenuItem("Duplicate", "Ctrl+D", false, full == null))
                    _session.Duplicate(m.Group, m.Option);
                Lu.Tooltip(full ?? CopyHelp);
                ImGui.Separator();
                int index = m.Group.Options.IndexOf(m.Option);
                MoveItems(index, m.Group.Options.Count, delta => _session.MoveOption(m.Group, index, delta));
                ImGui.Separator();
                if (ImGui.MenuItem("Copy", "Ctrl+C"))
                    _session.CopyOption(m.Group, m.Option);
                Lu.Tooltip(CopyHelp);
                if (ImGui.MenuItem("Cut", "Ctrl+X"))
                    _session.CutOption(m.Group, m.Option);
                Lu.Tooltip("A paste moves it, with what is in it.");
                PasteItem(PackPaste.IntoPlace(PackPlace.Of(m.Group.Id, m.Option.Id)));
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove option", "Del"))
                    _structure.AskRemove(m.Group, m.Option);
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }
    }

    private const string CopyHelp = "Copies names, settings and changes. Items stay in the original.";

    /// <summary>The entries that move a group or an option at <paramref name="index"/> of <paramref name="count"/>.</summary>
    private static void MoveItems(int index, int count, Action<int> move)
    {
        if (ImGui.MenuItem("Move up", string.Empty, false, index > 0))
            move(-1);
        if (ImGui.MenuItem("Move down", string.Empty, false, index >= 0 && index < count - 1))
            move(+1);
        if (ImGui.MenuItem("Move to the top", string.Empty, false, index > 0))
            move(-index);
        if (ImGui.MenuItem("Move to the bottom", string.Empty, false, index >= 0 && index < count - 1))
            move(count - 1 - index);
    }

    /// <summary>The Paste entry of a menu, greyed out with the reason when what was copied or cut can't go there.</summary>
    private void PasteItem(PackPaste target)
    {
        var why = _session.WhyNotPaste(target);
        if (ImGui.MenuItem(_session.PasteLabel(target), string.Empty, false, why == null))
            _structure.Paste(target);
        if (why != null)
            Lu.Tooltip(why);
    }

    public void AddFromGame() => _session.GoToStage(StageId.Browse);
    public void BeginNewGroup() => _structure.BeginNewGroup();

    // ── The Overview ─────────────────────────────────────────────────────────

    public void DrawOverviewHeader(Vector2 size)
    {
        var cfg  = _host.Configuration;
        var name = string.IsNullOrWhiteSpace(_session.ModName) ? _session.DefaultModName() : _session.ModName.Trim();
        var description = _session.ModDescription.Replace("\r", string.Empty).Split('\n').FirstOrDefault(l => l.Trim().Length > 0);

        Tile.Draw(new TileSpec
        {
            Id          = "overview",
            Title       = name,
            TitleColor  = string.IsNullOrWhiteSpace(_session.ModName) ? Theme.Muted : null,
            Subtitle    = string.Join(" · ", new[] { cfg.ModAuthor, string.IsNullOrWhiteSpace(cfg.ModVersion) ? null : $"v{cfg.ModVersion}",
                              PortSession.SanitizeFolderName(name) }.Where(s => !string.IsNullOrWhiteSpace(s))),
            Detail      = description ?? "No description yet — set one on the right.",
            DetailColor = description != null ? Theme.Muted : Theme.Faint,
            Icon        = FontAwesomeIcon.BoxOpen,
            IconColor   = Theme.Accent,
            Large       = true,
            Selected    = true,
            Tooltip     = "Building combines every item below into a single Penumbra mod.",
        }, size);
        if (SubjectDrop.Target() is { } dropped)
            _session.AddItem(dropped);
    }

    public string OverviewItemsLabel => "In this modpack";
    public string? ItemsNote => null;
    public IReadOnlyList<ContentsGroup> OverviewGroups => _session.Groups.Select(ContentsRows.DraftGroup).ToList();

    public void DrawGroupCard(ContentsGroup row, Vector2 size)
    {
        var group = row.Pack!;
        var result = Tile.Draw(new TileSpec
        {
            Id        = $"group{group.Id}",
            Title     = group.Name,
            Subtitle  = group.Imc != null ? "Switches an item's parts" : group.Combining ? "Each combination has its own files" : group.Multi ? "Players pick any number" : "Players pick one",
            Detail    = !PortSession.PickNames(group).Any() ? "No options yet" : string.Join(", ", PortSession.PickNames(group)),
            Icon      = ResourceStyle.GroupIcon(row.Type),
            IconColor = Theme.Accent,
            Tooltip   = "Click to view its options and contents.",
        }, size);
        if (result.Clicked)
            _session.Focus(Target.ForPackGroup(group.Id));
    }

    public IReadOnlyList<ResourceRoot> OtherFiles => Array.Empty<ResourceRoot>();

    public void DrawSummary()
    {
        Lu.SectionHeader("What gets built");
        var items = _session.Items;
        int models    = items.Sum(i => i.Models.Count);
        int modelsSet = items.Sum(i => i.Models.Count(m => !string.IsNullOrWhiteSpace(m.SourcePath) || m.UseVariants || m.UseDummy));
        int materials = items.Sum(i => i.Materials.Count);
        int textures  = items.Sum(i => i.Materials.Sum(m => m.Textures.Count));
        PackOverview.Row(FontAwesomeIcon.Boxes,   $"{items.Count} item(s), {items.Count(i => i.HasWork)} set up");
        PackOverview.Row(FontAwesomeIcon.Cube,    $"{modelsSet} of {models} race model(s) set");
        PackOverview.Row(FontAwesomeIcon.Palette, $"{materials} material(s), {textures} texture(s)");
        PackOverview.Row(FontAwesomeIcon.ListUl,  _session.Groups.Count == 0 ? "No option groups: all in the default files" : $"{_session.Groups.Count} option group(s), {_session.Groups.Sum(g => PortSession.PickNames(g).Count())} option(s)");

        int errors   = PortValidator.Count(_session.Issues, Severity.Error);
        int warnings = PortValidator.Count(_session.Issues, Severity.Warning);
        if (errors + warnings > 0)
        {
            ImGui.Spacing();
            LocalWidgets.IssueBadge(errors, warnings);
            ImGui.SameLine();
            if (ImGui.Button("Pre-flight checklist"))
                _session.GoToStage(StageId.Build);
        }
    }
}
