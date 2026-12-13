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

    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly PortEditor _editor;
    private readonly PackStructureView _structure;
    private readonly TextureThumbnailCache _thumbs;

    private PackGroup? _menuGroup;
    private (PackGroup Group, PackOption Option)? _menuOption;
    private string? _openMenu;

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
        : "Nothing here yet. Add gear or a character feature from the game.";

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
            badges.Add(new Badge($"{_session.Groups.Count} group(s)", Theme.Muted, string.Join("\n", _session.Groups.Select(g => $"{g.Name} ({g.Options.Count} options)"))));

        int errors   = _session.Issues.Count(i => i.Severity == Severity.Error);
        int warnings = _session.Issues.Count(i => i.Severity == Severity.Warning);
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
            case { Kind: ContentsRowKind.Item, Item: { } item }:    DrawItem(item, size, indent, picked); break;
            case { Kind: ContentsRowKind.Group, Group: { Parts: { } view } group }:
                PartsGroupTiles.DrawGroup(group, view, size, picked, folding, () => _session.Focus(Target.ForPackGroup(view.Id)));
                break;
            case { Kind: ContentsRowKind.Part, Group.Parts: { } view, Part: { } part }:
                PartsGroupTiles.DrawPart(view, part, size, indent, picked, () => _session.Focus(PartsGroupViews.PartTarget(view, part)));
                break;
            case { Kind: ContentsRowKind.Group, Group: { } group }: DrawGroup(group, size, picked, folding); break;
            case { Kind: ContentsRowKind.Place, Place: { } place }: DrawPlace(place, size, indent, picked); break;
        }
    }

    /// <summary>An item's tile. Laid out by option it can be dragged to another option, and gear dropped on it goes into its option.</summary>
    private void DrawItem(PortItem item, Vector2 size, float indent, bool picked)
    {
        var place = ByOption ? _session.PlaceOf(item) : null;
        var result = ItemTile.Draw(_session, item, size, indent, picked, placeBadge: !ByOption,
            new[] { new TileAction(FontAwesomeIcon.Trash, "Remove from the modpack (keeps its set-up)", () => _editor.AskRemoveItem(item), Theme.Bad) },
            place != null ? () => SubjectDrop.Source(item.Subject, true, hint: "Drop onto an option to move it.") : null);

        if (result.Clicked)
            _session.Focus(new Target(TargetKind.Item, item.Key));
        if (SubjectDrop.Target() is { } dropped)
        {
            if (place != null)
                _structure.DropItemInto(dropped, place);
            else
                _session.AddItem(dropped);
        }
    }

    private void DrawGroup(ContentsGroup row, Vector2 size, bool picked, ContentsFolding folding)
    {
        var group = row.Pack!;
        bool takes = row.WhyNoOption == null;
        var badges = new List<Badge> { new(group.Multi ? "pick any" : "pick one", Theme.Muted,
            group.Multi ? "Players can pick any number of options." : "Players pick one option.") };
        if (_session.VariantSlotsOf(group) is { Count: > 0 } slots)
            badges.Add(new Badge("variants", Theme.Accent, $"Filled by {string.Join(", ", slots.Select(s => s.Label))}."));
        var moveTo = new PackDrop(null, group.Id);
        var subtitle = $"{group.Options.Count} option(s)";

        var result = Tile.Draw(new TileSpec
        {
            Id        = $"grp{group.Id}",
            Expanded  = !folding.IsFolded(ContentsFolding.GroupKey(row)),
            Title     = group.Name,
            Subtitle  = subtitle,
            Icon      = group.Multi ? FontAwesomeIcon.CheckSquare : FontAwesomeIcon.DotCircle,
            IconColor = Theme.Accent,
            Badges    = badges,
            Actions   = new[] { new TileAction(FontAwesomeIcon.Plus, row.WhyNoOption ?? $"Add an option to {group.Name}",
                () => _structure.BeginNewOption(group), Enabled: takes) },
            Selected  = picked,
            PackMoveReject = e => _session.WhyNotMove(e, moveTo),
            PackMoveHint   = e => _session.MoveHint(e, moveTo),
            AfterButton    = () => PackEntryDrop.Source(new PackEntry(group.Id, null, group.Name), subtitle),
        }, size);

        if (result.Toggled)
            folding.Toggle(ContentsFolding.GroupKey(row));
        else if (result.Clicked)
            _session.Focus(Target.ForPackGroup(group.Id));
        if (result.RightClicked)
        {
            _menuGroup = group;
            _openMenu = GroupMenuId;
        }
        if (result.PackMoved is { } moved)
            _session.Move(moved, moveTo);
    }

    /// <summary>The default files (no group), or one option: what goes into it, as a tile that takes gear dropped from the browser.</summary>
    private void DrawPlace(ContentsPlace row, Vector2 size, float indent, bool picked)
    {
        var place  = row.Place;
        var group  = row.Group?.Pack;
        var option = row.Pack;
        var contents = _session.ContentsOf(place);
        int items = contents.Count(c => c.Kind == PlacedKind.Item);
        int own = contents.Count(c => c.Kind is PlacedKind.Model or PlacedKind.Material or PlacedKind.Texture);
        int variants = contents.Count(c => c.Kind == PlacedKind.Variant);
        var parts = new List<string>();
        if (items > 0) parts.Add($"{items} item(s)");
        if (own > 0) parts.Add($"{own} separate file(s)");
        if (variants > 0) parts.Add($"{variants} variant file(s)");
        bool ownMeta = _session.HasOwnMeta(place);
        if (ownMeta) parts.Add("own metadata");
        if (parts.Count == 0) parts.Add(option == null ? "nothing yet" : "nothing here yet");

        var image = contents.FirstOrDefault(c => c.File != null && FileDrop.IsImage(c.File))?.File;
        var moveTo = new PackDrop(place, null);
        var result = Tile.Draw(new TileSpec
        {
            Id        = $"place{place}",
            Indent    = indent,
            Title     = option?.Name ?? ContentsRows.DefaultName,
            Subtitle  = option == null ? $"Always on · {string.Join(" · ", parts)}" : string.Join(" · ", parts),
            SubtitleColor = contents.Count == 0 && !ownMeta && option != null ? Theme.Faint : null,
            Icon      = group == null ? FontAwesomeIcon.CheckCircle : group.Multi ? FontAwesomeIcon.CheckSquare : FontAwesomeIcon.DotCircle,
            IconColor = Theme.Muted,
            DrawThumb = image != null && _host.Configuration.ShowThumbnails ? side => _thumbs.DrawFile(image, side) : null,
            Selected  = picked,
            Tooltip   = option == null
                ? "Default files: always used while the mod is enabled. Drop gear here to add it."
                : $"{group!.Name} / {option.Name}\nDrop gear here to put it in this option.",
            PackMoveReject = e => _session.WhyNotMove(e, moveTo),
            PackMoveHint   = e => _session.MoveHint(e, moveTo),
            AfterButton    = group != null && option != null
                ? () => PackEntryDrop.Source(new PackEntry(group.Id, option.Id, option.Name), string.Join(" · ", parts))
                : null,
        }, size);

        if (result.Clicked)
            _session.Focus(Target.ForPackOption(place));
        if (result.RightClicked && group != null && option != null)
        {
            _menuOption = (group, option);
            _openMenu = OptionMenuId;
        }
        else if (result.RightClicked && group == null)
            _openMenu = DefaultMenuId;
        if (SubjectDrop.Target() is { } dropped)
            _structure.DropItemInto(dropped, place);
        if (result.PackMoved is { } moved)
            _session.Move(moved, moveTo);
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
                if (ImGui.MenuItem("Rename"))
                    _structure.BeginRename(group);
                int at = _session.Groups.IndexOf(group);
                if (ImGui.MenuItem("Move up", string.Empty, false, at > 0))
                    _session.MoveGroup(group, -1);
                if (ImGui.MenuItem("Move down", string.Empty, false, at < _session.Groups.Count - 1))
                    _session.MoveGroup(group, +1);
                ImGui.Separator();
                if (ImGui.MenuItem("Copy the group"))
                    _session.CopyGroup(group);
                Lu.Tooltip("Its name and its options' names. A paste makes them, empty.");
                // A copied group goes into the modpack beside this one; an option into this group.
                PasteItem(_session.Clip is { Option: null } ? PackPaste.NewGroup : PackPaste.Into(group.Id));
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove group"))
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
                ImGui.Separator();
                if (ImGui.MenuItem("Rename"))
                    _structure.BeginRename(m.Group, m.Option);
                int index = m.Group.Options.IndexOf(m.Option);
                if (ImGui.MenuItem("Move up", string.Empty, false, index > 0))
                    _session.MoveOption(m.Group, index, -1);
                if (ImGui.MenuItem("Move down", string.Empty, false, index < m.Group.Options.Count - 1))
                    _session.MoveOption(m.Group, index, +1);
                ImGui.Separator();
                if (ImGui.MenuItem("Copy"))
                    _session.CopyOption(m.Group, m.Option);
                Lu.Tooltip("Its name. A paste makes an option of that name, empty.");
                if (ImGui.MenuItem("Cut"))
                    _session.CutOption(m.Group, m.Option);
                Lu.Tooltip("A paste moves it, with what is in it.");
                PasteItem(PackPaste.IntoPlace(PackPlace.Of(m.Group.Id, m.Option.Id)));
                ImGui.Separator();
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                if (ImGui.MenuItem("Remove option"))
                    _structure.AskRemove(m.Group, m.Option);
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }
    }

    /// <summary>The Paste entry of a menu, greyed out with the reason when what was copied or cut can't go there.</summary>
    private void PasteItem(PackPaste target)
    {
        var why = _session.WhyNotPaste(target);
        if (ImGui.MenuItem(_session.PasteLabel(target), string.Empty, false, why == null))
            _session.Paste(target);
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
            Subtitle  = group.Multi ? "Players pick any number" : "Players pick one",
            Detail    = group.Options.Count == 0 ? "No options yet" : string.Join(", ", group.Options.Select(o => o.Name)),
            Icon      = group.Multi ? FontAwesomeIcon.CheckSquare : FontAwesomeIcon.DotCircle,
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
        PackOverview.Row(FontAwesomeIcon.ListUl,  _session.Groups.Count == 0 ? "No option groups: all in the default files" : $"{_session.Groups.Count} option group(s), {_session.Groups.Sum(g => g.Options.Count)} option(s)");

        int errors   = _session.Issues.Count(i => i.Severity == Severity.Error);
        int warnings = _session.Issues.Count(i => i.Severity == Severity.Warning);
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
