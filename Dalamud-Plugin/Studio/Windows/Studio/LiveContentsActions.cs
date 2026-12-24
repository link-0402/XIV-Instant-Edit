using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Library;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Build;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// The left pane of an open mod: its items (read from its files) and every entry no item takes, by
/// option or item by item. Every change is written into the mod as it is made. Files dragged from
/// Explorer can be dropped anywhere on the pane, or on an option or group to go there.
/// </summary>
internal sealed class LiveContentsActions : IContentsActions
{
    private const string ModMenuId    = "##contentsmodmenu";
    private const string GroupMenuId  = "##contentsgroupmenu";
    private const string OptionMenuId = "##contentsoptionmenu";
    private const string ItemMenuId   = "##contentsitemmenu";

    private readonly StudioHost _host;
    private readonly ModEditor _editor;
    private readonly ModSession _session;
    private readonly PortSession _pack;
    private readonly ModStore _store;
    private readonly ResourceActions _actions;
    private readonly PasteActions _paste;
    private readonly MoveActions _move;
    private readonly TextureThumbnailCache _thumbs;
    private readonly Action<PortItem> _pickItem;

    // Popups are opened outside the virtualised list.
    private string? _openMenu;
    private ModGroupView? _menuGroup;
    private OptionRef _menuOption;
    private IReadOnlyList<PortItem> _menuItems = [];

    // The items asked about in the Remove dialog.
    private const string RemoveItemPopupId = "###StudioRemoveItem";
    private IReadOnlyList<PortItem> _removeItems = [];
    private bool _removeOpen;

    public ContentsMarks Marks { get; } = new();
    public global::InstantEdit.Ui.Timeline.ShortcutKeys? Keys => _host.Keys;

    /// <param name="pack">The mod's items, as the builder edits them.</param>
    /// <param name="pickItem">Shows an item's set-up in the centre: a tile of one was clicked.</param>
    public LiveContentsActions(ModEditor editor, ModSession session, PortSession pack, ModStore store, ResourceActions actions, PasteActions paste,
        MoveActions move, TextureThumbnailCache thumbs, Action<PortItem> pickItem)
    {
        _host     = editor.Host;
        _editor   = editor;
        _session  = session;
        _pack     = pack;
        _store    = store;
        _actions  = actions;
        _paste    = paste;
        _move     = move;
        _thumbs   = thumbs;
        _pickItem = pickItem;
        move.BeforeReorder = () => pack.Flush();
    }

    public bool Ready => _session.Project != null;
    public void DrawWaiting() { }

    public bool ByOption
    {
        get => _session.ByOption;
        set
        {
            var cfg = _host.Configuration;
            cfg.ContentsByOption = value;
            cfg.Save();

            // What is open follows into the other listing.
            if (_session.Selection is { Kind: TargetKind.Resource } s && !string.IsNullOrEmpty(s.Path) && _session.Graph.Find(s) is { } node)
                _session.Focus(_session.TargetFor(node));
            else if (!value && _session.Selection is { Kind: TargetKind.Resource } open
                     && (ResourceGraph.OptionOf(open.Root) != null || ResourceGraph.GroupOf(open.Root) != null))
                _session.Selection = null;
        }
    }

    public string ByOptionHelp => "The mod as Penumbra lays it out. Drop files on an option to add them there.";
    public string ByItemHelp => "Every item in the mod, followed by its other files.";

    public bool ShowFilter => true;
    public string FilterHint => ByOption ? "Filter by option, name or game path" : "Filter by name or game path";
    public string AddFromGameHelp => "Add a game item to replace its files with your own.";

    public List<ContentsRow> Rows(string filter, ContentsFolding folding, ContentsRowCache cache)
    {
        var graph = _session.Graph;
        var meta  = _session.Project!.Meta;
        var read  = _store.Read;
        bool reading = _store.Reading, byOption = ByOption;
        var parts = byOption && !reading ? _pack.PartsGroups() : null;
        return cache.Get((graph, meta, meta.Revision, read, reading, (_pack.Revision, _pack.Items.Count, byOption, filter, folding.Version, parts)),
            () => ContentsRows.Live(_pack.Items, read, reading, graph, meta, byOption, filter, folding, parts));
    }

    public void DrawEmpty(bool filtered)
    {
        if (filtered)
        {
            Lu.Hint("Nothing matches the filter.");
            return;
        }
        Lu.HintWrapped(_editor.Graphs.IsBuilding ? "Reading mod files" : "Nothing in this mod yet. Drop files here to add them.");
        if (_editor.Graphs.LastError is { } error)
            ImGui.TextColored(Theme.Warn, $"Could not read the mod's files: {error}");
    }

    public void DrawAfterRows() { }

    // ── Picking ──────────────────────────────────────────────────────────────

    // The reveal request the list last scrolled for. A reveal stays pending until a centre view takes it, and some (an
    // option's set-up) never do: the list scrolls once per request, or it would pull itself back on every frame.
    private int _scrolledFor = -1;

    public int RevealIndex(IReadOnlyList<ContentsRow> rows)
    {
        if (_session.PendingReveal is not { } wanted || _scrolledFor == _session.RevealRequest)
            return -1;
        var wantedOption = ByOption ? OptionOf(wanted) : null;
        var wantedGroup  = ByOption ? ResourceGraph.GroupOf(wanted.Root) : null;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Kind == ContentsRowKind.Root && Contains(row.Root!, wanted)
                || row.Kind == ContentsRowKind.Place && wantedGroup == null && wantedOption == row.Place!.Option
                || row.Kind == ContentsRowKind.Group && wantedGroup != null && string.Equals(row.Group!.Key, wantedGroup, StringComparison.OrdinalIgnoreCase))
            {
                _scrolledFor = _session.RevealRequest;
                return i;
            }
        }
        return -1;
    }

    public bool IsPicked(ContentsRow row) => row switch
    {
        { Kind: ContentsRowKind.Item, Item: { } item }   => _pack.Selection is { } s && s.Item == item.Key && _pack.SelectedIn == null,
        { Kind: ContentsRowKind.Root, Root: { } root }   => _session.Selection is { } s && Contains(root, s),
        { Kind: ContentsRowKind.Place, Place: { } place } => SelectedGroup() == null && SelectedOption() == place.Option,
        { Kind: ContentsRowKind.Part, Group: { } group, Part: { } part } => _session.Selection == PartTarget(group, part),
        // A part picked whose row is gone (its group left out or held back) leaves its group picked.
        { Kind: ContentsRowKind.Group, Group: { } group } => string.Equals(SelectedGroup(), group.Key, StringComparison.OrdinalIgnoreCase)
            && !(_session.Selection is { Index: >= 0 } s && group.Parts is { } view && PartsGroupViews.Made(view) && s.Index < view.Parts.Count),
        _ => false,
    };

    /// <summary>One part of a Parts group picked: its group, with the part's position as the index (the group alone has none).</summary>
    private static Target PartTarget(ContentsGroup group, PartView part)
        => Target.ForRoot(ResourceGraph.GroupRootId(group.Key)) with { Index = Math.Max(0, PartsGroupViews.IndexOf(group.Parts!, part.Letter)) };

    public void Pick(ContentsRow row, bool fromKeys)
    {
        if (row.Item is { } item)
        {
            _pickItem(item);
            return;
        }
        if (!fromKeys)
        {
            switch (row)
            {
                case { Kind: ContentsRowKind.Root, Root: { } root }:    _session.Focus(root.Target); break;
                case { Kind: ContentsRowKind.Place, Place: { } place }: _session.FocusOption(place.Option!.Value); break;
                case { Kind: ContentsRowKind.Group, Group: { } group }: _session.FocusGroup(group.Key); break;
                case { Kind: ContentsRowKind.Part, Group: { } group, Part: { } part }: _session.Focus(PartTarget(group, part)); break;
            }
            return;
        }

        // Selected without a "go to", so the list only scrolls as far as it must.
        Target? next = row switch
        {
            { Kind: ContentsRowKind.Root, Root: { } root }    => root.Target,
            { Kind: ContentsRowKind.Part, Group: { } group, Part: { } part } => PartTarget(group, part),
            { Kind: ContentsRowKind.Place, Place: { } place } => Target.ForRoot(ResourceGraph.OptionRootId(place.Option!.Value)),
            { Kind: ContentsRowKind.Group, Group: { } group } => Target.ForRoot(ResourceGraph.GroupRootId(group.Key)),
            _                                                 => null,
        };
        if (next is { } target)
        {
            _session.Selection = target;
            _session.GoToView(StudioView.Resources);
        }
    }

    /// <summary>Whether a target lies in an entry: the entry itself, or a resource listed under it.</summary>
    private bool Contains(ResourceRoot root, Target target)
    {
        if (target.Kind != TargetKind.Resource)
            return false;
        if (string.Equals(target.Root, root.Id, StringComparison.OrdinalIgnoreCase))
            return true;
        bool elsewhere = string.IsNullOrEmpty(target.Root) || ResourceGraph.OptionOf(target.Root) != null || ResourceGraph.GroupOf(target.Root) != null;
        return elsewhere && !string.IsNullOrEmpty(target.Path) && _session.Graph.Find(target)?.RootId == root.Id;
    }

    /// <summary>The option the selection lies in: an option's entry, a file listed in one, or a file of the mod picked elsewhere.</summary>
    private OptionRef? SelectedOption() => _session.Selection is { } s ? OptionOf(s) : null;

    private OptionRef? OptionOf(Target target)
    {
        if (target.Kind != TargetKind.Resource)
            return null;
        if (ResourceGraph.OptionOf(target.Root) is { } option)
            return option;
        if (string.IsNullOrEmpty(target.Path))
            return ResourceGraph.GroupOf(target.Root) != null && !string.IsNullOrEmpty(target.Option) ? OptionRef.Parse(target.Option) : null;
        if (_session.Graph.Find(target) is { IsModContent: true } node)
            return node.Option;
        return OptionRef.Parse(target.Option) is { IsDefault: false } named ? named : null;
    }

    /// <summary>The group picked itself (not one of its options or files listed in the centre).</summary>
    private string? SelectedGroup()
        => _session.Selection is { Kind: TargetKind.Resource } s && string.IsNullOrEmpty(s.Path) && string.IsNullOrEmpty(s.Option)
            ? ResourceGraph.GroupOf(s.Root)
            : null;

    // ── Tiles ────────────────────────────────────────────────────────────────

    public void DrawModTile(Vector2 size)
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta;
        var imagePath = !string.IsNullOrWhiteSpace(meta.Image) ? PathNormalizer.ToDiskPath(project.FolderPath, meta.Image) : null;
        var subtitle = string.Join(" · ", new[] { meta.Author, string.IsNullOrWhiteSpace(meta.Version) ? null : $"v{meta.Version}" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        int groups = meta.Groups.Count;

        var badges = new List<Badge>();
        if (groups > 0)
            badges.Add(new Badge($"{groups} group(s)", Theme.Muted, string.Join("\n", meta.Groups.Select(g => $"{g.Name} ({g.Type}, {g.Options.Count} options)"))));
        int replaced = project.Sidecar.Replacements.Count;
        if (replaced > 0)
            badges.Add(new Badge($"{replaced} of yours", Theme.Good, "Files replaced or added with your own. The mod updates when they change."));
        int conflicts = _editor.Sync.Conflicts.Count;
        if (conflicts > 0)
            badges.Add(new Badge($"{conflicts} changed elsewhere", Theme.Warn, "Files also changed outside XIV Instant Edit. Use the status bar to choose which version to keep."));
        var settings = _editor.Settings;
        if (settings.Enabled is { } enabled)
            badges.Add(new Badge(enabled ? "on" : "off", enabled ? Theme.Good : Theme.Warn,
                $"{(enabled ? "Enabled" : "Disabled")} in your current collection ({settings.Collection})."));

        var result = Tile.Draw(new TileSpec
        {
            Id        = "mod",
            Title     = string.IsNullOrWhiteSpace(meta.Name) ? project.FolderName : meta.Name,
            Subtitle  = subtitle.Length > 0 ? subtitle : project.FolderName,
            Detail    = $"{_pack.Items.Count} item(s) · {project.FolderName}",
            Icon      = FontAwesomeIcon.BoxOpen,
            IconColor = Theme.Accent,
            DrawThumb = imagePath != null && File.Exists(imagePath) && _host.Configuration.ShowThumbnails ? side => _thumbs.DrawFile(imagePath, side) : null,
            Badges    = badges,
            Selected  = _session.Selection is { Kind: TargetKind.Project },
            Tooltip   = project.FolderPath,
        }, size);

        if (result.Clicked)
            _session.Focus(new Target(TargetKind.Project));
        if (result.RightClicked)
            _openMenu = ModMenuId;
        if (SubjectDrop.Target() is { } dropped)
            DropSubject(dropped, null);
    }

    public void DrawTile(ContentsRow row, Vector2 size, float indent, bool picked, ContentsFolding folding)
    {
        if (_session.Project is not { } project)
            return;
        switch (row)
        {
            case { Kind: ContentsRowKind.Item, Item: { } item }:    DrawItem(row, item, size, indent, picked); break;
            case { Kind: ContentsRowKind.Root, Root: { } root }:    DrawRoot(root, size, picked); break;
            case { Kind: ContentsRowKind.Group, Group: { Parts: { } view } group }: DrawPartsGroup(group, view, size, picked, folding); break;
            case { Kind: ContentsRowKind.Part, Group: { Parts: { } view } group, Part: { } part }:
                PartsGroupTiles.DrawPart(view, part, size, indent, picked, () => _session.Focus(PartTarget(group, part)));
                break;
            case { Kind: ContentsRowKind.Group, Group: { } group }: DrawGroup(group, size, picked, folding); break;
            case { Kind: ContentsRowKind.Place, Place: { } place }: DrawOption(row, place, project.Meta, size, indent, picked); break;
        }
    }

    /// <summary>A click on a row: true when Ctrl or Shift was held and it only marked it.</summary>
    private bool Marking(ContentsRow row) => Marks.Click(row, ImGui.GetIO().KeyCtrl, ImGui.GetIO().KeyShift);

    /// <summary>The items an action on one covers: every marked one when it is marked.</summary>
    private IReadOnlyList<PortItem> Together(ContentsRow row) => Marks.With(row).Select(r => r.Item).OfType<PortItem>().ToList();

    /// <summary>The options a drag of one carries: every marked one when it is marked.</summary>
    private IReadOnlyList<ModEntry> Together(ModEntry entry)
    {
        if (entry.Group != null || entry.GamePath != null || _session.Project?.Meta is not { } meta)
            return [entry];
        var marked = Marks.Marked.Select(r => r.Place?.Option).OfType<OptionRef>().ToList();
        return marked.Contains(entry.Option) ? marked.Select(o => new ModEntry(o, null, meta.OptionName(o), entry.Mod)).ToList() : [entry];
    }

    public void Run(ContentsRow row, ContentsCommand command)
    {
        if (_session.Project?.Meta is not { } meta)
            return;
        switch (row)
        {
            case { Kind: ContentsRowKind.Item } when command == ContentsCommand.Remove:
                _removeItems = Together(row);
                break;
            case { Kind: ContentsRowKind.Group, Group.Mod: { } group }:
                switch (command)
                {
                    case ContentsCommand.Rename:    RenameGroup(group.Id); break;
                    case ContentsCommand.Remove:    _actions.AskRemoveGroup(group.Id); break;
                    case ContentsCommand.Duplicate: _paste.Duplicate(group, null); break;
                    case ContentsCommand.Copy:      _paste.Copy(group); break;
                    case ContentsCommand.Paste:     Paste(PasteOn(group)); break;
                }
                break;
            case { Kind: ContentsRowKind.Place, Place.Option: { } option }:
                switch (command)
                {
                    case ContentsCommand.Rename when CanName(meta, option): _actions.BeginRenameOption(option); break;
                    case ContentsCommand.Remove:
                        _actions.AskRemoveOptions(Marks.With(row).Select(r => r.Place?.Option).OfType<OptionRef>().Where(o => CanName(meta, o)).ToList());
                        break;
                    case ContentsCommand.Duplicate when !option.IsDefault && meta.FindGroupView(option.Group) is { } own: _paste.Duplicate(own, option); break;
                    case ContentsCommand.Copy: _paste.Copy(option); break;
                    case ContentsCommand.Cut:  _move.CutOption(option); break;
                    // As a list pastes: a cut option goes after the row, a copied one into its group. A group goes beside the groups.
                    case ContentsCommand.Paste when !option.IsDefault && _move.Cut != null: _move.PasteCut(new MoveDrop(option, null, DropAt.After)); break;
                    case ContentsCommand.Paste:
                        Paste(_move.Cut != null || _paste.Clip is not { } clip ? PasteTarget.Into(option)
                            : clip.Kind == ModClipKind.Group ? PasteTarget.NewGroup
                            : clip.Kind == ModClipKind.Option && !option.IsDefault ? PasteTarget.NewOptionIn(option.Group)
                            : PasteTarget.Into(option));
                        break;
                }
                break;
        }
    }

    /// <summary>Whether an option has a name of its own here: one of a Single or Multi group.</summary>
    private static bool CanName(PenumbraModMeta meta, OptionRef option)
        => !option.IsDefault && meta.FindGroupView(option.Group) is { Type: ModGroupType.Single or ModGroupType.Multi };

    /// <summary>A Parts group made here is named in its panel, through its items: a rename here would read as changed elsewhere.</summary>
    private void RenameGroup(string groupId)
    {
        if (_store.IsMadeHereParts(groupId))
        {
            _session.FocusGroup(groupId);
            PartsGroupPanel.FocusName(groupId);
        }
        else
            _actions.BeginRenameGroup(groupId);
    }

    /// <summary>A paste on a group: a copied group goes into the mod beside it, anything else into it.</summary>
    private PasteTarget PasteOn(ModGroupView group)
        => _move.Cut == null && _paste.Clip?.Kind == ModClipKind.Group ? PasteTarget.NewGroup : PasteTarget.NewOptionIn(group.Id);

    private static MoveDrop? DropFor(PasteTarget target) => target.Kind switch
    {
        PasteKind.NewOption  => new MoveDrop(null, target.GroupId),
        PasteKind.IntoOption => new MoveDrop(target.Option, null),
        _                    => null,
    };

    /// <summary>Pastes what was cut or copied: a cut option moves, a copy asks in the paste dialog.</summary>
    private void Paste(PasteTarget target)
    {
        if (_move.Cut == null && _paste.Clip == null)
            _session.Notify("Copy files, an option or a group first.", Severity.Warning);
        else if (_move.Cut == null)
            _paste.BeginPaste(target);
        else if (DropFor(target) is { } drop)
            _move.PasteCut(drop);
        else
            _session.Notify("An option goes into a group.", Severity.Warning);
    }

    /// <summary>The Paste entry of a menu, for what was cut or else copied.</summary>
    private void PasteItem(PasteTarget target)
    {
        if (_move.Cut is not { } cut)
        {
            _paste.PasteItem(target);
            return;
        }
        var why = DropFor(target) is { } drop ? _move.Reject(cut, drop) : "An option goes into a group.";
        if (ImGui.MenuItem($"Paste {cut.Label} here", string.Empty, false, why == null))
            Paste(target);
        if (why != null)
            Lu.Tooltip(why);
    }

    /// <summary>An item of the mod: clicking it shows its set-up in the centre.</summary>
    private void DrawItem(ContentsRow row, PortItem item, Vector2 size, float indent, bool picked)
    {
        var badges = _store.NotSaved.TryGetValue(item.Key, out var why) ? new List<Badge> { new("Not saved", Theme.Warn, why) } : null;
        var actions = new List<TileAction> { new(FontAwesomeIcon.Trash, "Remove from mod", () => _removeItems = [item], Theme.Bad) };
        // Listed by option, it can be dragged onto another option, and takes what is dropped on it into its own.
        var place = ByOption ? _pack.PlaceOf(item) : null;
        var result = ItemTile.Draw(_pack, item, size, indent, picked, placeBadge: !ByOption, actions,
            place != null ? () => SubjectDrop.Source(item.Subject, true, hint: "Drop onto an option to move it there.") : null, badges);
        if (result.Clicked && !Marking(row))
            _pickItem(item);
        if (result.RightClicked)
        {
            _menuItems = Together(row);
            _openMenu = ItemMenuId;
        }
        if (SubjectDrop.Target() is { } dropped)
            DropSubject(dropped, place);
    }

    /// <summary>
    /// Gear from the item browser, or an item of the mod dragged from another option, dropped on a place
    /// (null: on the mod or its list). An item of the mod goes into the place, as its "Goes into" row
    /// puts it; one the mod lacks is added from the game, into the place or where the item browser adds.
    /// </summary>
    private void DropSubject(PortSubject subject, string? place)
    {
        var option = _store.Read.Ids.OptionOf(place);
        if (_pack.FindItem(subject.Key) is not { } item)
        {
            _session.AddItem(subject, option ?? _session.AddInto);
            return;
        }
        if (place == null)
        {
            _pickItem(item);
            return;
        }
        // Dragged with the ones marked beside it.
        var marked = Marks.Marked.Select(r => r.Item).OfType<PortItem>().ToList();
        PutInto(marked.Contains(item) ? marked : [item], place);
    }

    /// <summary>Puts items of the mod into a place.</summary>
    private void PutInto(IReadOnlyList<PortItem> items, string place)
    {
        var moved = new List<PortItem>();
        string? refused = null;
        foreach (var item in items.Where(i => _pack.PlaceOf(i) != place))
        {
            if (_pack.WhyNotPlace(item, place) is { } why)
            {
                refused = why;
                continue;
            }
            _pack.SetPlace(item, place);
            if (_store.Read.Ids.OptionOf(place) is { } into)
                _session.PlaceAddedItem(item.Key, into);
            moved.Add(item);
        }
        if (refused != null)
            _session.Notify(refused, Severity.Warning);
        else if (moved.Count > 0)
            _session.Notify($"{(moved.Count == 1 ? $"{moved[0].Subject.DisplayName} goes" : $"{moved.Count} items go")} into {_pack.Label(place)}.", Severity.Info);
    }

    private void DrawRoot(ResourceRoot root, Vector2 size, bool picked)
    {
        var badges = new List<Badge>();
        var nonDefault = root.Options.Where(o => !o.IsDefault).ToList();
        if (nonDefault.Count > 0 && _session.Project is { } project)
            badges.Add(new Badge(nonDefault.Count == 1 ? project.Meta.OptionName(nonDefault[0]) : $"{nonDefault.Count} options", Theme.Muted,
                string.Join("\n", root.Options.Select(o => project.Meta.OptionLabel(o)))));
        if (root.ReplacedCount > 0)
            badges.Add(new Badge($"{root.ReplacedCount} replaced", Theme.Good));
        if (root.MissingCount > 0)
            badges.Add(new Badge($"{root.MissingCount} missing", Theme.Bad));
        if (_session.AddedItemsIn(root) is { Count: > 0 } added)
            badges.Add(new Badge("from the game", Theme.Accent, $"Added to the mod from the game: {string.Join(", ", added.Select(i => i.Name))}."));

        var worst = PortValidator.WorstUnder(_session.Issues, root.Target);
        var result = Tile.Draw(new TileSpec
        {
            Id        = root.Id,
            Title     = root.Title,
            Subtitle  = root.Subtitle.Length > 0 ? root.Subtitle : $"{root.FileCount} file(s)",
            Icon      = ResourceStyle.Icon(root.Kind),
            IconColor = Theme.Muted,
            DrawThumb = Thumb(root),
            Badges    = badges,
            Selected  = picked,
            Issue     = worst,
            IssueText = worst != null ? PortValidator.Describe(_session.Issues.Where(i => i.Target.IsWithin(root.Target))) : null,
            Drop      = new FileDropRule(FileDrop.RejectForAdding, _ => { }),
            Tooltip   = $"{root.Title}\n{root.Subtitle}\n{root.FileCount} file(s)",
        }, size);

        if (result.Clicked)
            _session.Focus(root.Target);
        if (result.Dropped is { } dropped)
            _actions.BeginAdd(dropped.All, root);
    }

    private Action<float>? Thumb(ResourceRoot? root)
    {
        if (root == null || !_host.Configuration.ShowThumbnails)
            return null;
        if (root.ThumbDiskPath is { } disk)
            return side => { if (Directory.Exists(disk)) _thumbs.DrawFolder(disk, side); else _thumbs.DrawFile(disk, side); };
        if (root.ThumbGamePath is { } game)
            return side => _thumbs.DrawGame(game, side);
        return null;
    }

    private void DrawGroup(ContentsGroup row, Vector2 size, bool picked, ContentsFolding folding)
    {
        var group = row.Mod!;
        bool takes = row.WhyNoOption == null;
        var badges = new List<Badge> { new(ResourceStyle.GroupTypeLabel(group.Type), Theme.Muted, ResourceStyle.GroupTypeHelp(group.Type)) };
        var worst = WorstIn(group.FileSets.Select(o => o.Ref));

        var result = Tile.Draw(new TileSpec
        {
            Id        = $"grp{group.Id}",
            Expanded  = !folding.IsFolded(ContentsFolding.GroupKey(row)),
            Title     = group.Name,
            Subtitle  = group.Type == ModGroupType.Combining
                ? $"{group.Options.Count} option(s) · {group.FileSets.Count} combination(s)"
                : $"{group.Options.Count} option(s)",
            Icon      = ResourceStyle.GroupIcon(group.Type),
            IconColor = Theme.Accent,
            Badges    = badges,
            Actions   = new[] { new TileAction(FontAwesomeIcon.Plus, PenumbraModMeta.WhyNoNewChoice(group) ?? $"Add an option to {group.Name}",
                () => _actions.BeginNewOption(group.Id), Enabled: PenumbraModMeta.WhyNoNewChoice(group) == null) },
            Selected  = picked,
            Issue     = worst,
            Drop      = new FileDropRule(p => takes ? FileDrop.RejectForAdding(p) : row.WhyNoOption, _ => { }),
            MoveReject = (e, at) => _move.Reject(Together(e), new MoveDrop(null, group.Id, at)),
            MoveHint   = (e, at) => _move.Hint(e, new MoveDrop(null, group.Id, at)),
            MoveEdges  = e => e.Group != null,
            AfterButton = () => _move.Source(ModEntry.OfGroup(group.Id, group.Name), group.Options.Count),
            Tooltip   = $"{group.Name}\n{ResourceStyle.GroupTypeHelp(group.Type)}\nDrop files here to create a new option for each.",
        }, size);

        if (result.Toggled)
            folding.Toggle(ContentsFolding.GroupKey(row));
        else if (result.Clicked)
        {
            Marks.Clear();
            _session.FocusGroup(group.Id);
        }
        if (result.RightClicked)
        {
            _menuGroup = group;
            _openMenu = GroupMenuId;
        }
        if (result.Dropped is { } dropped)
            _actions.BeginAddToGroup(dropped.All, group.Id);
        if (result.Moved is { } moved)
            _move.Drop(Together(moved.Entry), new MoveDrop(null, group.Id, moved.At));
    }

    /// <summary>A Parts group made from a model's part tags, in the mod or not yet: one the mod has keeps its group menu.</summary>
    private void DrawPartsGroup(ContentsGroup row, PartsGroupView view, Vector2 size, bool picked, ContentsFolding folding)
    {
        var result = PartsGroupTiles.DrawGroup(row, view, size, picked, folding, () => _session.FocusGroup(row.Key), inMod: row.Mod != null);
        if (result.RightClicked && row.Mod is { } group)
        {
            _menuGroup = group;
            _openMenu = GroupMenuId;
        }
    }

    private void DrawOption(ContentsRow row, ContentsPlace place, PenumbraModMeta meta, Vector2 size, float indent, bool picked)
    {
        var option = place.Option!.Value;
        var group  = place.Group?.Mod;
        var graph  = _session.Graph;
        var root = graph.OptionRoot(option);
        var settings = _editor.Settings;
        bool? on = settings.IsOn(option);

        var badges = new List<Badge>();
        if (on is { } active)
            badges.Add(new Badge(active ? "in use" : "off", active ? Theme.Good : Theme.Faint,
                active ? $"Currently active in {settings.Collection}."
                       : settings.Enabled == false ? $"The mod is disabled in {settings.Collection}." : $"Not selected in {settings.Collection}."));
        if (root is { ReplacedCount: > 0 })
            badges.Add(new Badge($"{root.ReplacedCount} replaced", Theme.Good, "Files in this option set up in this window."));
        if (root is { MissingCount: > 0 })
            badges.Add(new Badge($"{root.MissingCount} missing", Theme.Bad, "Referenced files not found in the mod or game."));
        if (_session.Project?.Sidecar.AddedItems.Where(i => OptionRef.Parse(i.Option) == option).Select(i => i.Name).ToList() is { Count: > 0 } items)
            badges.Add(new Badge("from the game", Theme.Accent, $"Added here from the game: {string.Join(", ", items)}."));

        var parts = new List<string>();
        int files = root?.FileCount ?? graph.FilesIn(option);
        parts.Add(files == 0 && root == null && _editor.Graphs.IsBuilding ? "reading" : $"{files} file(s)");
        if (root is { SwapCount: > 0 }) parts.Add($"{root.SwapCount} swap(s)");
        if (root is { ManipulationCount: > 0 }) parts.Add($"{root.ManipulationCount} manipulation(s)");

        var worst = WorstIn(new[] { option });
        var title = option.IsDefault ? ContentsRows.DefaultName : meta.OptionName(option);
        var result = Tile.Draw(new TileSpec
        {
            Id        = $"opt{option.Serialize()}",
            Indent    = indent,
            Title     = title,
            Subtitle  = option.IsDefault ? $"Always on · {string.Join(" · ", parts)}" : string.Join(" · ", parts),
            Icon      = ResourceStyle.OptionIcon(group?.Type),
            IconColor = on == true ? Theme.Good : Theme.Muted,
            DrawThumb = Thumb(root),
            Badges    = badges,
            Selected  = picked,
            Issue     = worst,
            IssueText = worst != null ? PortValidator.Describe(IssuesIn(new[] { option })) : null,
            Drop      = new FileDropRule(FileDrop.RejectForAdding, _ => { }),
            MoveReject = (e, at) => _move.Reject(Together(e), new MoveDrop(option, null, at)),
            MoveHint   = (e, at) => _move.Hint(e, new MoveDrop(option, null, at)),
            MoveEdges  = e => e is { Group: null, GamePath: null } && !option.IsDefault,
            AfterButton = () => _move.Source(new ModEntry(option, null, title), files),
            Tooltip   = option.IsDefault
                ? "The mod's default files: always in use while the mod is enabled."
                : $"{meta.OptionLabel(option)}{(meta.OptionDescription(option) is { Length: > 0 } d ? $"\n\n{d}" : string.Empty)}",
        }, size);

        if (result.Clicked && !Marking(row))
            _session.FocusOption(option);
        if (result.RightClicked)
        {
            _menuOption = option;
            _menuGroup = group;
            _openMenu = OptionMenuId;
        }
        if (result.Dropped is { } dropped)
            _actions.BeginAdd(dropped.All, root, option);
        if (result.Moved is { } moved)
            _move.Drop(Together(moved.Entry), new MoveDrop(option, null, moved.At));
        // Gear and items go into the default files and the options of single- and multi-select groups.
        if (_pack.Exists(place.Place) && SubjectDrop.Target() is { } subject)
            DropSubject(subject, place.Place);
    }

    private IEnumerable<PortIssue> IssuesIn(IEnumerable<OptionRef> options)
    {
        var keys = options.Select(o => o.Serialize()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _session.Issues.Where(i => i.Target.Kind == TargetKind.Resource
            && (keys.Contains(i.Target.Option ?? string.Empty) && !string.IsNullOrEmpty(i.Target.Path)
                || ResourceGraph.OptionOf(i.Target.Root) is { } o && keys.Contains(o.Serialize())));
    }

    private Severity? WorstIn(IEnumerable<OptionRef> options)
    {
        Severity? worst = null;
        foreach (var issue in IssuesIn(options))
            if (worst == null || issue.Severity > worst.Value)
                worst = issue.Severity;
        return worst;
    }

    // ── Drops, menus and buttons ─────────────────────────────────────────────

    public void DropOnList()
    {
        // Files from Explorer, and gear from the item browser.
        if (FileDrop.Target(FileDrop.RejectForAdding, out var dropped))
            _actions.BeginAdd(dropped.All, null);
        if (SubjectDrop.Target() is { } subject)
            DropSubject(subject, null);
    }

    public void DrawMenus()
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta;
        if (_openMenu != null)
        {
            ImGui.OpenPopup(_openMenu);
            _openMenu = null;
        }
        DrawRemoveItemPopup();

        if (ImGui.BeginPopup(ModMenuId))
        {
            ImGui.TextColored(Theme.Muted, _editor.Name);
            ImGui.Separator();
            PasteItem(PasteTarget.NewGroup);
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(ItemMenuId))
        {
            var items = _menuItems.Where(_pack.Items.Contains).ToList();
            if (items.Count > 0)
            {
                ImGui.TextColored(Theme.Muted, items is [var one] ? one.Subject.DisplayName : $"{items.Count} items");
                ImGui.Separator();
                var place = _pack.PlaceOf(items[0]);
                if (PackPlaceUi.Menu(_pack, items.All(i => _pack.PlaceOf(i) == place) ? place : null,
                        to => items.Select(i => _pack.WhyNotPlace(i, to)).OfType<string>().FirstOrDefault(), _actions.BeginNewGroup) is { } picked)
                    PutInto(items, picked);
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove from mod", "Del"))
                    _removeItems = items;
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(GroupMenuId))
        {
            if (_menuGroup is { } group)
            {
                ImGui.TextColored(Theme.Muted, group.Name);
                ImGui.Separator();
                var whyNoChoice = PenumbraModMeta.WhyNoNewChoice(group);
                if (ImGui.MenuItem("Add option", string.Empty, false, whyNoChoice == null))
                    _actions.BeginNewOption(group.Id);
                if (whyNoChoice != null)
                    Lu.Tooltip(whyNoChoice);
                var whyNoFiles = PenumbraModMeta.WhyNoNewOption(group);
                if (ImGui.MenuItem("Add files as separate options", string.Empty, false, whyNoFiles == null))
                    _actions.BrowseAddToGroup(group.Id);
                if (whyNoFiles != null)
                    Lu.Tooltip(whyNoFiles);
                if (ImGui.MenuItem("Rename", "F2"))
                    RenameGroup(group.Id);
                _paste.DuplicateItem(group, null);
                ImGui.Separator();
                int groupAt = meta.FindGroupView(group.Id)?.Index ?? -1;
                MoveItems(groupAt, meta.Groups.Count, delta => _editor.MoveGroup(group.Id, delta));
                ImGui.Separator();
                _paste.CopyGroupItem(group);
                PasteItem(PasteOn(group));
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove group", "Del"))
                    _actions.AskRemoveGroup(group.Id);
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup(OptionMenuId))
        {
            var option = _menuOption;
            bool canName = CanName(meta, option);
            ImGui.TextColored(Theme.Muted, meta.OptionLabel(option));
            ImGui.Separator();
            if (ImGui.MenuItem("Add files"))
                _actions.BrowseAdd(_session.Graph.OptionRoot(option), option);
            if (canName && ImGui.MenuItem("Rename", "F2"))
                _actions.BeginRenameOption(option);
            if (canName && meta.FindGroupView(option.Group) is { } siblings)
            {
                _paste.DuplicateItem(siblings, option);
                ImGui.Separator();
                MoveItems(siblings.Options.FirstOrDefault(o => o.Ref == option)?.Index ?? -1, siblings.Options.Count, delta => _editor.MoveOption(option, delta));
            }
            ImGui.Separator();
            _paste.CopyOptionItem(option);
            if (canName && ImGui.MenuItem("Cut", "Ctrl+X"))
                _move.CutOption(option);
            PasteItem(PasteTarget.Into(option));
            if (canName)
            {
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove option", "Del"))
                    _actions.AskRemoveOption(option);
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }
    }

    /// <summary>
    /// The entries that move a group or option at <paramref name="index"/> of <paramref name="count"/>, as the
    /// build window's menus have them. The items' latest edits are written first: they name options by where they are.
    /// </summary>
    private void MoveItems(int index, int count, Action<int> move)
    {
        bool can = _editor.CanMove(out var busy);
        bool up = index > 0, down = index >= 0 && index < count - 1;
        Entry("Move up", up, -1);
        Entry("Move down", down, 1);
        Entry("Move to the top", up, -index);
        Entry("Move to the bottom", down, count - 1 - index);

        void Entry(string label, bool there, int delta)
        {
            if (ImGui.MenuItem(label, string.Empty, false, can && there))
            {
                _pack.Flush();
                move(delta);
            }
            if (!can)
                Lu.Tooltip(busy);
        }
    }

    /// <summary>Asks before taking an item out of the mod.</summary>
    private void DrawRemoveItemPopup()
    {
        if (_removeItems.Count == 0)
            return;
        var what = _removeItems.Count == 1 ? _removeItems[0].Subject.DisplayName : $"{_removeItems.Count} items";
        if (!_removeOpen)
        {
            ImGui.OpenPopup($"Remove {what}?{RemoveItemPopupId}");
            _removeOpen = true;
        }
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal($"Remove {what}?{RemoveItemPopupId}", ImGuiWindowFlags.AlwaysAutoResize))
        {
            _removeItems = [];   // closed with its X
            _removeOpen = false;
            return;
        }

        ImGui.TextUnformatted($"Removes {(_removeItems.Count == 1 ? "this item's" : "their")} files from the mod and backs them up.");
        ImGui.Spacing();
        bool close = Confirm.Keys() == DialogKey.Cancel;
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        // waits for the sync, a file being copied in, a paste and a move, as the mod's other structural changes do
        var busy = _editor.Sync.Busy ? Services.Check.RepairApplier.BusyReason : _editor.EntriesBlock;
        using (Lu.Disabled(busy != null))
        {
            if (ImGui.Button("Remove", new Vector2(Theme.S(110), 0)))
            {
                _pack.Flush();   // its latest edits first, so they go too
                if (_store.RemoveItems(_removeItems))
                    foreach (var item in _removeItems)
                        _pack.RemoveItem(item.Key, tell: false);
                close = true;
            }
        }
        ImGui.PopStyleColor();
        if (busy != null)
            Lu.Tooltip(busy);
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)))
            close = true;
        if (close)
        {
            _removeItems = [];
            _removeOpen = false;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    public void AddFromGame() => _session.GoToView(StudioView.Browse);
    public void BeginNewGroup() => _actions.BeginNewGroup();

    // ── The Overview ─────────────────────────────────────────────────────────

    public void DrawOverviewHeader(Vector2 size)
    {
        if (_session.Project is not { } project)
            return;
        if (_session.PendingReveal is { Kind: TargetKind.Project } reveal)
            _session.TakeScrollRequest(reveal);

        var meta = project.Meta;
        var imagePath = !string.IsNullOrWhiteSpace(meta.Image) ? PathNormalizer.ToDiskPath(project.FolderPath, meta.Image) : null;
        var description = meta.Description.Replace("\r", string.Empty).Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
        var header = Tile.Draw(new TileSpec
        {
            Id          = "overview",
            Title       = string.IsNullOrWhiteSpace(meta.Name) ? project.FolderName : meta.Name,
            Subtitle    = string.Join(" · ", new[] { meta.Author, string.IsNullOrWhiteSpace(meta.Version) ? null : $"v{meta.Version}", project.FolderName }
                .Where(s => !string.IsNullOrWhiteSpace(s))),
            Detail      = description,
            DetailColor = Theme.Muted,
            Icon        = FontAwesomeIcon.BoxOpen,
            IconColor   = Theme.Accent,
            DrawThumb   = imagePath != null && File.Exists(imagePath) ? side => _thumbs.DrawFile(imagePath, side) : null,
            Large       = true,
            Selected    = _session.Selection is { Kind: TargetKind.Project },
            Drop        = new FileDropRule(FileDrop.RejectForAdding, _ => { }),
            Tooltip     = "Everything below is saved to the mod as you change it.",
        }, size);
        if (header.Clicked)
            _session.Selection = new Target(TargetKind.Project);
        if (header.Dropped is { } dropped)
            _actions.BeginAdd(dropped.All, null);
    }

    public string OverviewItemsLabel => "In this mod";
    public string? ItemsNote => _store.Reading ? ContentsRows.ReadingItems : null;

    public IReadOnlyList<ContentsGroup> OverviewGroups
        => _session.Project?.Meta.Groups.Select(ContentsRows.LiveGroup).ToList() ?? (IReadOnlyList<ContentsGroup>)Array.Empty<ContentsGroup>();

    public void DrawGroupCard(ContentsGroup row, Vector2 size)
    {
        var group = row.Mod!;
        bool takes = row.WhyNoOption == null;
        var names = group.Options.Take(12).Select(o => o.Name).ToList();
        var moveTo = new MoveDrop(null, group.Id);
        var result = Tile.Draw(new TileSpec
        {
            Id        = $"group{group.Id}",
            Title     = group.Name,
            Subtitle  = group.Type == ModGroupType.Combining
                ? $"{ResourceStyle.GroupTypeLabel(group.Type)} · {group.FileSets.Count} combination(s)"
                : ResourceStyle.GroupTypeLabel(group.Type),
            Detail    = names.Count == 0 ? "No options yet" : string.Join(", ", names) + (group.Options.Count > names.Count ? $" and {group.Options.Count - names.Count} more" : string.Empty),
            Icon      = ResourceStyle.GroupIcon(group.Type),
            IconColor = Theme.Accent,
            Issue     = WorstIn(group.FileSets.Select(o => o.Ref)),
            Drop      = new FileDropRule(p => takes ? FileDrop.RejectForAdding(p) : row.WhyNoOption, _ => { }),
            MoveReject = (e, _) => _move.Reject(e, moveTo),
            MoveHint   = (e, _) => _move.Hint(e, moveTo),
            Tooltip   = $"{ResourceStyle.GroupTypeHelp(group.Type)}\nClick to see its options. Drop files here to create an option for each.",
        }, size);
        if (result.Clicked)
            _session.FocusGroup(group.Id);
        if (result.Dropped is { } dropped)
            _actions.BeginAddToGroup(dropped.All, group.Id);
        if (result.Moved is { } moved)
            _move.Drop(moved.Entry, moveTo);
    }

    // The entries no item takes, worked out again only when the graph or the items read change.
    private ResourceGraph? _othersGraph;
    private ModItems? _othersRead;
    private bool _othersReading;
    private IReadOnlyList<ResourceRoot> _others = Array.Empty<ResourceRoot>();

    public IReadOnlyList<ResourceRoot> OtherFiles
    {
        get
        {
            var graph = _session.Graph;
            var read  = _store.Read;
            bool reading = _store.Reading;
            if (!ReferenceEquals(_othersGraph, graph) || !ReferenceEquals(_othersRead, read) || _othersReading != reading)
            {
                _othersGraph   = graph;
                _othersRead    = read;
                _othersReading = reading;
                var others = read.OtherRoots.ToHashSet(StringComparer.OrdinalIgnoreCase);
                _others = reading ? graph.Roots : graph.Roots.Where(r => others.Contains(r.Id)).ToList();
            }
            return _others;
        }
    }

    // What the summary says about meta.json, worked out again only when it changes (a mod can have thousands of options).
    private PenumbraModMeta? _summaryOf;
    private int _summaryRevision = -1;
    private int _carriers;
    private List<string> _manipulations = new();

    // The mod folder's size, measured on a worker when the summary first shows and again after the mod's files changed.
    private System.Threading.Tasks.Task<long>? _measuring;
    private ResourceGraph? _measuredFor;
    private string _folderSize = "Measuring";

    // The mod's dates in the library's listing, looked up again when the library is listed again.
    private IReadOnlyList<InstalledMod>? _datesFrom;
    private string? _added, _configured;

    private void DrawFolder(string folder)
    {
        if (_measuring is { IsCompleted: true } done)
        {
            if (done.IsCompletedSuccessfully)
                _folderSize = ResourceTreeView.FormatSize(done.Result);
            _measuring = null;
        }
        if (_measuring == null && _measuredFor != _session.Graph)
        {
            _measuredFor = _session.Graph;
            _measuring = System.Threading.Tasks.Task.Run(() => LibraryScans.Stamp(folder).Size);
        }
        Lu.LabeledValue("Folder size", _folderSize);

        _host.Library.RefreshConfigured();
        if (_datesFrom != _host.Library.Installed)
        {
            _datesFrom = _host.Library.Installed;
            var listed = _datesFrom?.FirstOrDefault(m => string.Equals(m.FullPath, folder, StringComparison.OrdinalIgnoreCase));
            _added      = listed is { Added: var added } && added != default ? LibraryListing.DateAndTime(added) : null;
            _configured = listed is not { Configured: var configured } || configured == default ? null
                : LibraryListing.ConfiguredSinceImport(listed) ? LibraryListing.DateAndTime(configured) : "Not since import";
        }
        if (_added != null)
            Lu.LabeledValue("Added", _added);
        if (_configured != null)
            Lu.LabeledValue("Configured", _configured, "When its settings last changed in any collection.");
    }

    public void DrawSummary()
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta;
        ModJobItems.EnabledBox(_host, project.FolderPath, _editor.Settings.Enabled == true);
        if (!string.IsNullOrWhiteSpace(meta.Image))
            Lu.LabeledValue("Image", meta.Image, "The image Penumbra shows for the mod.");
        DrawFolder(project.FolderPath);

        ImGui.Spacing();
        Lu.SectionHeader("In this mod");
        var graph = _session.Graph;
        if (_summaryOf != meta || _summaryRevision != meta.Revision)
        {
            _summaryOf       = meta;
            _summaryRevision = meta.Revision;
            _carriers        = meta.FileCarriers().Count();
            _manipulations   = meta.ManipulationCounts().GroupBy(m => m.Type).Select(g => $"{g.Sum(x => x.Count)} {g.Key}").ToList();
        }
        PackOverview.Row(FontAwesomeIcon.File, $"{graph.ModFileCount} file(s) across {_carriers} place(s) (default files and options)");
        foreach (var section in graph.Roots.GroupBy(r => r.Section).OrderBy(g => g.Key))
            PackOverview.Row(ResourceStyle.SectionIcon(section.Key), $"{section.Count()} × {ResourceKinds.SectionLabel(section.Key)}");
        if (project.Sidecar.Replacements.Count > 0)
            PackOverview.Row(FontAwesomeIcon.ExchangeAlt, $"{project.Sidecar.Replacements.Count} file(s) changed here");
        if (_manipulations.Count > 0)
            PackOverview.Row(FontAwesomeIcon.SlidersH, $"Manipulations: {string.Join(", ", _manipulations)}");

        ImGui.Spacing();
        Lu.HintWrapped("Changes are saved to the mod as you make them. Edits made elsewhere, such as in Penumbra, are kept.");
        if (!project.CreatedHere)
        {
            ImGui.Spacing();
            Lu.HintWrapped($"This mod was created elsewhere. The original meta.json is backed up as meta.json{PenumbraModMeta.BackupSuffix} before the first change.");
        }
    }
}
