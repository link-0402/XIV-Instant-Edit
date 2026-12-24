using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Ui.Tours;
using FileDrop = InstantEdit.Studio.Windows.UI.FileDrop;

namespace InstantEdit.Ui.Main;

/// <summary> The On Screen tab: Penumbra's resource tree of every on-screen character, with search and kind filters. </summary>
internal sealed class OnScreenTab
{
    // The chips' legend dots; the texture dot is split between the texture roles' colours.
    private static readonly Vector4[] ModelSwatch = [Theme.ModelKind];
    private static readonly Vector4[] MaterialSwatch = [Theme.MaterialKind];
    private static readonly Vector4[] AnimationSwatch = [Theme.AnimationKind];
    private static readonly Vector4[] TextureSwatch = [Theme.BaseTexture, Theme.NormalTexture, Theme.MaskTexture, Theme.IndexTexture];

    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly OnScreenService _onScreen;
    private readonly ResourceRows _rows;
    private readonly ResourceHoverCards _hoverCards;
    private readonly TextureSessionsTab _textureTab;
    private readonly SlotIcons _slotIcons;
    private MaterialHighlight? _highlight;

    // View-model state: drawing must not rebuild, re-classify, or re-search the resource
    // tree every frame. The views are replaced when the snapshot or the vanilla toggle changes.
    private readonly ResourceKindSelection _kinds = new(ResourceKindChipSet.OnScreen.Listed);
    private readonly ResourceSearch _search = new();
    private readonly ResourceTypeCounter _counter = new();
    private readonly ExpansionState _expansion;
    private string _filter = string.Empty;
    private IReadOnlyList<OnScreenObject>? _actorSnapshot;
    private bool _actorSnapshotIncludesVanilla;
    private List<ActorView> _actors = [];

    // The player's modded VRAM and triangles, measured on a worker once per snapshot. The last
    // result stays up while the next is measured. Each half's tooltip lists what every item costs.
    private const string CostExplanation = "Video memory and full-detail triangle count for your character's modded textures and models, including hidden gear.";
    private const string CostSeparator = " · ";
    private readonly ResourceCostCache _costCache = new();
    private IReadOnlyList<OnScreenObject>? _costSnapshot;
    private Task<(ResourceCostTotals Totals, IReadOnlyList<ResourceCostShare> Shares)>? _costTask;
    private string _costVram = string.Empty;
    private string _costTris = string.Empty;
    private (string Label, string Value)[] _costVramRows = [];
    private (string Label, string Value)[] _costTrisRows = [];
    private int _costUnreadable;

    public OnScreenTab(Configuration config, Action saveConfig, OnScreenService onScreen, ResourceRows rows, ResourceHoverCards hoverCards,
        TextureSessionsTab textureTab, SlotIcons slotIcons, ExpansionState expansion)
    {
        _config = config;
        _saveConfig = saveConfig;
        _onScreen = onScreen;
        _rows = rows;
        _hoverCards = hoverCards;
        _textureTab = textureTab;
        _slotIcons = slotIcons;
        _expansion = expansion;
    }

    /// <summary> Hovering a material row lights up where the material is drawn on the character. </summary>
    internal void AttachMaterialHighlight(MaterialHighlight highlight) => _highlight = highlight;

    private void HighlightMaterial(ActorView actor, ResourceView row)
    {
        if (_highlight is not null && actor.Entity is { } entity && (row.Kinds & ResourceKinds.Material) != 0
            && row.GamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            _highlight.Show(entity.ObjectIndex, row);
    }

    public void Draw()
    {
        // Images dragged in from Explorer can be dropped on texture rows.
        FileDrop.BeginExternalSource();
        ImGui.Spacing();
        var actors = ReadActors();
        DrawFilterBar(actors, ResourceKindChipSet.OnScreen, showVanillaToggle: true);
        ImGui.Spacing();
        DrawResources(actors);
    }

    /// <summary> Search, kind chips and (on screen) the vanilla toggle. </summary>
    private void DrawFilterBar(IReadOnlyList<ActorView> actors, ResourceKindChipSet chips, bool showVanillaToggle)
    {
        Lu.SearchBox("##resource-filter", ref _filter, "Search names, mods and paths");
        _search.Text = _filter;
        var counts = _counter.Count(actors, chips.Counts);
        if (Lu.Chip("All", counts[0], _kinds.IsAll))
            _kinds.Clear();
        var chipsMin = ImGui.GetItemRectMin();
        for (var i = 0; i < chips.Chips.Count; i++)
        {
            ImGui.SameLine(0, Theme.Gap);
            var (kind, label) = chips.Chips[i];
            if (Lu.Chip(label, counts[i + 1], _kinds.Contains(kind), KindSwatch(kind)))
                _kinds.Toggle(kind);
        }
        TourTargets.MarkRect(TourTargetIds.OnScreenChips, chipsMin, ImGui.GetItemRectMax());
        ImGui.SameLine(0, Theme.Gap);
        Lu.HelpTip("All shows the resource tree. Pick one or more types to list only those rows.");

        if (!showVanillaToggle)
            return;
        ImGui.SameLine(0, Theme.Scaled(16));
        var includeVanilla = _config.IncludeVanillaResources;
        if (Lu.Checkbox("Include vanilla", ref includeVanilla))
        {
            _config.IncludeVanillaResources = includeVanilla;
            _saveConfig();
        }
        TourTargets.Mark(TourTargetIds.OnScreenVanilla);
        ImGui.SameLine(0, Theme.Gap);
        Lu.HelpTip("Also lists files from game data so you can edit vanilla models and textures.");
        DrawPlayerCost();
    }

    /// <summary> The player's modded VRAM and triangles, at the right end of the chips row. </summary>
    private void DrawPlayerCost()
    {
        var items = _onScreen.Items;
        if (!ReferenceEquals(items, _costSnapshot))
        {
            _costSnapshot = items;
            var player = items.FirstOrDefault(item => item.ObjectIndex == 0);
            _costTask = player is null ? null : Task.Run(() => ResourceCost.MeasureByItem(player.ResourceRoots, _costCache.Read));
            if (player is null)
                SetCost(default, []);
        }
        if (_costTask is { IsCompleted: true } done)
        {
            if (done.IsCompletedSuccessfully)
                SetCost(done.Result.Totals, done.Result.Shares);
            _costTask = null;
        }
        if (_costVram.Length == 0)
            return;

        var width = ImGui.CalcTextSize(_costVram).X + ImGui.CalcTextSize(CostSeparator).X + ImGui.CalcTextSize(_costTris).X;
        ImGui.SameLine(0, Theme.Scaled(16));
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - width));
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, _costVram);
        DrawCostTip("##cost-vram", _costVramRows);
        ImGui.SameLine(0, 0);
        ImGui.TextColored(Theme.Muted, CostSeparator);
        ImGui.SameLine(0, 0);
        ImGui.TextColored(Theme.Muted, _costTris);
        DrawCostTip("##cost-tris", _costTrisRows);
    }

    /// <summary> Formats a finished measurement once, so drawing doesn't sort or format every frame. </summary>
    private void SetCost(ResourceCostTotals totals, IReadOnlyList<ResourceCostShare> shares)
    {
        var any = totals.Textures + totals.Models > 0;
        _costVram = any ? $"{TextureCompressionViews.Bytes(totals.Vram)} VRAM" : string.Empty;
        _costTris = any ? $"{totals.Triangles:N0} tris" : string.Empty;
        _costVramRows = ResourceCost.Largest(shares, share => share.Vram).Select(share => (share.Label, TextureCompressionViews.Bytes(share.Vram))).ToArray();
        _costTrisRows = ResourceCost.Largest(shares, share => share.Triangles).Select(share => (share.Label, share.Triangles.ToString("N0"))).ToArray();
        _costUnreadable = totals.Unreadable;
    }

    /// <summary> The hovered half's tooltip: what the number means, then each item's part of it, largest first. </summary>
    private void DrawCostTip(string id, (string Label, string Value)[] rows)
    {
        if (!ImGui.IsItemHovered())
            return;
        ImGui.BeginTooltip();
        // The explanation wraps at the table's width, so the rows set how wide the tooltip is.
        var padding = ImGui.GetStyle().CellPadding.X * 4;
        var tableWidth = rows.Length == 0 ? 0 : rows.Max(row => ImGui.CalcTextSize(row.Label).X) + rows.Max(row => ImGui.CalcTextSize(row.Value).X) + padding;
        var wrap = ImGui.GetCursorPosX() + Math.Max(tableWidth, Theme.Scaled(260));
        ImGui.PushTextWrapPos(wrap);
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
            ImGui.TextUnformatted(CostExplanation);
        ImGui.PopTextWrapPos();
        if (rows.Length > 0)
            ImGui.Separator();
        if (rows.Length > 0 && ImGui.BeginTable(id, 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerV))
        {
            foreach (var (label, value) in rows)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(label);
                ImGui.TableNextColumn();
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(value).X));
                ImGui.TextUnformatted(value);
            }
            ImGui.EndTable();
        }
        if (_costUnreadable > 0)
        {
            ImGui.Separator();
            ImGui.PushTextWrapPos(wrap);
            ImGui.TextUnformatted(_costUnreadable == 1 ? "1 file couldn't be read and isn't counted." : $"{_costUnreadable} files couldn't be read and aren't counted.");
            ImGui.PopTextWrapPos();
        }
        ImGui.EndTooltip();
    }

    private void DrawResources(IReadOnlyList<ActorView> actors, string? emptyMessage = null)
    {
        actors = actors.Where(ActorMatches).ToList();
        var viewportHeight = Math.Max(1, ImGui.GetContentRegionAvail().Y);
        using var background = ImRaii.PushColor(ImGuiCol.ChildBg, Theme.PanelBg);
        using var browser = ImRaii.Child("##resource-browser", new Vector2(0, viewportHeight), true);
        if (!browser.Success)
            return;
        TourTargets.MarkRect(TourTargetIds.OnScreenList, ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize());
        _rows.TourRows = TourTargets.Active ? PickTourRows(actors) : default;
        if (actors.Count == 0)
        {
            if (emptyMessage is null && _onScreen.IsRefreshing)
                Lu.EmptyState(FontAwesomeIcon.Sync, "Refreshing resources", "Collecting the on-screen resource list from Penumbra.");
            else if (emptyMessage is not null)
                Lu.EmptyState(FontAwesomeIcon.FolderOpen, "Nothing to show", emptyMessage);
            else if (_search.Active || _kinds.IsFlat)
                Lu.EmptyState(FontAwesomeIcon.Search, "No matching resources", "Clear the search or choose other types.");
            else
                Lu.EmptyState(FontAwesomeIcon.Eye, "No resources loaded", "Use the refresh button in the toolbar to load on-screen resources.");
            return;
        }

        using var align = ImRaii.PushStyle(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, .5f));
        foreach (var actor in actors)
            DrawActor(actor);
    }

    private void DrawActor(ActorView actor)
    {
        // On Screen's views always have their character.
        if (actor.Entity is not { } entity)
            return;
        var actorId = ExpansionState.ActorKey(entity);
        using var id = ImRaii.PushId(actorId);
        var flat = _kinds.IsFlat;
        var defaultExpanded = flat || entity.ObjectIndex == 0;
        var expanded = _expansion.IsExpanded(actorId, defaultExpanded, !flat && _search.Active);
        if (DrawActorHeader(actor, expanded))
            _expansion.Toggle(actorId, expanded, defaultExpanded);
        if (!expanded)
            return;

        using var table = ImRaii.Table("##resource-table", 4, ResourceRows.ResourceTableFlags);
        if (!table.Success)
            return;
        SetupColumns();
        DrawSection(actor, ResourceSection.CharacterFeatures, "Character features", ExpansionState.SectionKey(actorId, ResourceSection.CharacterFeatures));
        DrawSection(actor, ResourceSection.Gear, "Gear", ExpansionState.SectionKey(actorId, ResourceSection.Gear));
        DrawSection(actor, ResourceSection.Other, "Other", ExpansionState.SectionKey(actorId, ResourceSection.Other));
    }

    private static bool DrawActorHeader(ActorView actor, bool expanded)
    {
        ResourceRows.DrawOpaqueRow();
        Lu.Icon(expanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight, Theme.Muted);
        ImGui.SameLine(0, Theme.Gap);
        Lu.Icon(ActorIcon(actor.Entity!.PresentationCategory), Theme.Label);
        ImGui.SameLine(0, Theme.Gap);
        var clicked = ImGui.Selectable($"{actor.Header}##actor-label", false, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight()));
        var summary = actor.Summary;
        if (summary.Length > 0)
        {
            var width = ImGui.CalcTextSize(summary).X;
            ImGui.SameLine(ImGui.GetContentRegionMax().X - width - Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, summary);
        }
        return clicked;
    }

    private static FontAwesomeIcon ActorIcon(ActorPresentationCategory category)
        => category switch
        {
            ActorPresentationCategory.Minion => FontAwesomeIcon.Cat,
            ActorPresentationCategory.Mount => FontAwesomeIcon.Horse,
            ActorPresentationCategory.Summon => FontAwesomeIcon.Ghost,
            _ => FontAwesomeIcon.User,
        };

    private static Vector4[] KindSwatch(ResourceKinds kind)
        => kind switch
        {
            ResourceKinds.Model => ModelSwatch,
            ResourceKinds.Material => MaterialSwatch,
            ResourceKinds.Animation => AnimationSwatch,
            _ => TextureSwatch,
        };

    private void SetupColumns()
    {
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, .34f);
        ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthStretch, .18f);
        ImGui.TableSetupColumn("Path", ImGuiTableColumnFlags.WidthStretch, .48f);
        ImGui.TableSetupColumn("##actions", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoHide, _rows.ActionsColumnWidth());
        ImGui.TableHeadersRow();
        // The Source header's cell, for the tours.
        if (TourTargets.Active)
        {
            var cell = ImGuiP.TableGetCellBgRect(ImGuiP.GetCurrentTable(), 1);
            TourTargets.MarkRect(TourTargetIds.OnScreenSourceColumn, cell.Min, cell.Max);
        }
    }

    private void DrawSection(ActorView actor, ResourceSection section, string label, string key)
    {
        var searchActive = actor.Entity is not null && _search.Active;
        var filterBySearch = searchActive && !_search.ActorIdentityMatches(actor);
        var ordered = actor.RootsInSection(section)
            .Where(x => _kinds.AdmitsSubtree(x) && (!filterBySearch || _search.Matches(x)))
            .ToList();
        if (ordered.Count == 0) return;
        using var id = ImRaii.PushId(UiText.SafeId(key));
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        var flat = _kinds.IsFlat;
        // Sections start open, except Other (body connectors and the like are rarely edited);
        // the rows beneath them start collapsed. A search also opens Other in the flat view,
        // so its matches do not hide behind the collapsed header.
        var defaultExpanded = section != ResourceSection.Other;
        var expanded = _expansion.IsExpanded(key, defaultExpanded, _search.Active && (!flat || !defaultExpanded));
        if (Lu.GhostIconButton("##section-toggle", expanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight, expanded ? "Collapse" : "Expand"))
            _expansion.Toggle(key, expanded, defaultExpanded);
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Selectable($"{label}##section-label", false, ImGuiSelectableFlags.SpanAllColumns, new Vector2(0, ImGui.GetFrameHeight())))
            _expansion.Toggle(key, expanded, defaultExpanded);
        if (!expanded)
            return;
        if (flat)
        {
            var row = 0;
            foreach (var root in ordered)
                foreach (var resource in root.Flattened)
                    if (_kinds.Admits(resource) && (!filterBySearch || _search.Matches(resource)))
                        DrawFlatNode(actor, root, resource, Key(key, row++, ":flat:"));
        }
        else
        {
            for (var i = 0; i < ordered.Count; i++)
                DrawNode(actor, ordered[i], Key(key, i), new TreeGuide(Theme.TreeIndent, 0, 0, false), filterBySearch, searchActive);
        }
    }

    // Row keys ("parent:index"), made once: every visible row needs one every frame.
    private readonly Dictionary<(string Parent, int Index, string Separator), string> _keys = new();

    private string Key(string parent, int index, string separator = ":")
    {
        if (_keys.TryGetValue((parent, index, separator), out var key))
            return key;
        if (_keys.Count >= 8192)
            _keys.Clear();
        return _keys[(parent, index, separator)] = $"{parent}{separator}{index}";
    }

    /// <summary> One row of the flattened (kind-filtered) view: the resource itself, with its parent item as context. </summary>
    private void DrawFlatNode(ActorView actor, ResourceView item, ResourceView resource, string scope)
    {
        using var id = ImRaii.PushId(UiText.SafeId(scope));
        ImGui.TableNextRow();
        ResourceRows.TintRow(resource);
        ImGui.TableSetColumnIndex(0);
        var rowLeft = ImGui.GetCursorScreenPos().X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Theme.TreeIndent);
        _slotIcons.Draw(UiText.Safe(item.Slot, ResourceViews.KindLabel(item.Type)), item.Icon, item.Section);
        ImGui.SameLine(0, Theme.Gap);
        ResourceRows.DrawRowGlyph(resource);
        ImGui.SameLine(0, Theme.Gap);
        var name = UiText.Safe(resource.DisplayName, "Unnamed resource");
        var context = ReferenceEquals(item, resource) ? string.Empty : UiText.Safe(item.DisplayName);
        var labelWidth = context.Length == 0 ? 0 : ImGui.CalcTextSize(name).X + Theme.Gap;
        ImGui.Selectable(resource.LabelId, false, ImGuiSelectableFlags.None, new Vector2(labelWidth, ImGui.GetFrameHeight()));
        var hovered = ImGui.IsItemHovered();
        ImGui.OpenPopupOnItemClick(ResourceRows.RowMenuPopup, ImGuiPopupFlags.MouseButtonRight);
        _textureTab.DrawTextureSource(resource);
        if (hovered)
        {
            _hoverCards.DrawRowHover(resource, UiText.Safe(item.Slot, item.Type), scope);
            HighlightMaterial(actor, resource);
        }
        if (context.Length > 0)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Hint, context);
        }
        DrawRowCells(actor, resource, rowLeft);
        _rows.DrawRowMenu(actor, resource);
    }

    /// <summary>
    /// A row's arrow, relative to the item row's arrow. Item rows carry a slot icon after their
    /// arrow; below them, each row's arrow sits under its parent's kind glyph.
    /// </summary>
    private static float TreeArrowOffset(int level) => level == 0 ? 0 : (level + 1) * ResourceRows.TreeStep;

    /// <summary> The row's kind glyph, relative to the item row's arrow. </summary>
    private static float TreeGlyphOffset(int level) => TreeArrowOffset(level) + (level == 0 ? 2 : 1) * ResourceRows.TreeStep;

    /// <summary>
    /// Draws a row's guide lines: the lines of ancestors that have rows still to come, and the
    /// connector from the parent's line to this row, ending at its arrow or, for a row without
    /// one, running through the empty arrow slot to its glyph. A parent's line hangs from the
    /// centre of the slot beside its glyph: the slot icon of an item, the arrow of anything below.
    /// Must be called at the start of the row's first cell.
    /// </summary>
    private static void DrawTreeGuides(TreeGuide guide, bool hasArrow)
    {
        if (guide.Level == 0)
            return;
        var origin = ImGui.GetCursorScreenPos();
        var frame = ImGui.GetFrameHeight();
        var padding = ImGui.GetStyle().CellPadding.Y;
        var top = origin.Y - padding;
        var bottom = origin.Y + frame + padding;
        var middle = MathF.Floor(origin.Y + frame / 2) + .5f;
        var drawList = ImGui.GetWindowDrawList();
        var colour = ImGui.GetColorU32(Theme.TreeLine);
        var thickness = Math.Max(1, MathF.Floor(Theme.Scale));
        float LineX(int column) => MathF.Floor(origin.X + guide.Indent + (column + 1) * ResourceRows.TreeStep + frame / 2) + .5f;

        for (var column = 0; column < guide.Level - 1; column++)
            if (guide.LineContinues(column))
                drawList.AddLine(new Vector2(LineX(column), top), new Vector2(LineX(column), bottom), colour, thickness);

        var x = LineX(guide.Level - 1);
        drawList.AddLine(new Vector2(x, top), new Vector2(x, guide.Last ? middle : bottom), colour, thickness);
        var end = origin.X + guide.Indent + (hasArrow ? TreeArrowOffset(guide.Level) : TreeGlyphOffset(guide.Level)) - Theme.Scaled(3);
        drawList.AddLine(new Vector2(x, middle), new Vector2(end, middle), colour, thickness);
    }

    /// <summary> One row of the tree view, followed by its admitted children when expanded. </summary>
    private void DrawNode(ActorView actor, ResourceView node, string scope, TreeGuide guide, bool filterBySearch, bool autoExpandSearch)
    {
        var key = ExpansionState.NodeKey(scope, node);
        using var id = ImRaii.PushId(key);
        var presentation = UiText.Safe(node.Slot, ResourceViews.KindLabel(UiText.Safe(node.Type, "Resource")));
        // Only descend into children IE can actually edit (or that themselves
        // contain one) - resources like animations, skeletons, or VFX have
        // nothing to open here, so they're dropped from the tree entirely.
        var hasChildren = _kinds.AdmitsChild(node);
        var expanded = _expansion.IsExpanded(key, false, autoExpandSearch);

        ImGui.TableNextRow();
        ResourceRows.TintRow(node);
        ImGui.TableSetColumnIndex(0);
        var rowLeft = ImGui.GetCursorScreenPos().X;
        DrawTreeGuides(guide, hasChildren);
        // ImGui's persistent Indent state is reset while changing table rows/cells, so each
        // element is placed at its column's offset from the cell start.
        var start = ImGui.GetCursorPosX() + guide.Indent;
        ImGui.SetCursorPosX(start + TreeArrowOffset(guide.Level));
        if (hasChildren)
        {
            // A square arrow keeps both carets centred on the guide line that hangs from it.
            if (Lu.GhostIconButton("##expand", expanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight, expanded ? "Collapse" : "Expand",
                    size: new Vector2(ImGui.GetFrameHeight())))
                _expansion.Toggle(key, expanded, false);
        }
        else
        {
            ImGui.Dummy(new Vector2(ImGui.GetFrameHeight()));
        }
        // Only the item row shows its slot; the rows below it belong to that slot.
        if (guide.Level == 0)
        {
            ImGui.SameLine(0, 0);
            ImGui.SetCursorPosX(start + ResourceRows.TreeStep);
            _slotIcons.Draw(presentation, node.Icon, node.Section);
        }
        ImGui.SameLine(0, 0);
        ImGui.SetCursorPosX(start + TreeGlyphOffset(guide.Level));
        ResourceRows.DrawRowGlyph(node);
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Selectable(node.LabelId, false, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight())) && hasChildren)
            _expansion.Toggle(key, expanded, false);
        // A group row has no file of its own: no hover card, menu, source, path or actions.
        if (!ResourceViews.IsGroup(node))
        {
            var hovered = ImGui.IsItemHovered();
            ImGui.OpenPopupOnItemClick(ResourceRows.RowMenuPopup, ImGuiPopupFlags.MouseButtonRight);
            _textureTab.DrawTextureSource(node);
            if (hovered)
            {
                _hoverCards.DrawRowHover(node, presentation, key);
                HighlightMaterial(actor, node);
            }
            DrawRowCells(actor, node, rowLeft);
            _rows.DrawRowMenu(actor, node);
        }

        if (!expanded || !hasChildren)
            return;
        // The last visible child ends its parent's guide line, so count the visible ones first.
        var visible = 0;
        foreach (var child in node.Children)
            if (_kinds.AdmitsSubtree(child) && (!filterBySearch || _search.Matches(child)))
                visible++;
        // Child IDs count every type-matching child, including ones the search hides.
        var childIndex = 0;
        var drawn = 0;
        foreach (var child in node.Children)
        {
            if (!_kinds.AdmitsSubtree(child))
                continue;
            var i = childIndex++;
            if (!filterBySearch || _search.Matches(child))
                DrawNode(actor, child, Key(scope, i), guide.Child(++drawn == visible), filterBySearch, autoExpandSearch);
        }
    }

    /// <summary> The row's other cells; <paramref name="rowLeft"/> is where its first cell starts on screen. </summary>
    private void DrawRowCells(ActorView actor, ResourceView node, float rowLeft)
    {
        ImGui.TableSetColumnIndex(1);
        ResourceRows.DrawSourceBadge(node);
        // The tours point at the Source of the model your character sent to Blender.
        if (TourSourcePath is { } sent && actor.Entity is { ObjectIndex: 0 } && string.Equals(node.GamePath, sent, StringComparison.OrdinalIgnoreCase))
            TourTargets.Mark(TourTargetIds.OnScreenRowSource);

        ImGui.TableSetColumnIndex(2);
        LocalWidgets.PathText(UiText.Safe(node.SourceRelativePath, UiText.Safe(node.GamePath, node.ActualPath)), UiText.Safe(node.ActualPath));

        ImGui.TableSetColumnIndex(3);
        if (TextureSessionsTab.IsTextureRow(node))
            _textureTab.DrawTextureDrop(actor, node, rowLeft);
        _rows.DrawRowActions(actor, node);
        // The tours point at the ⋯ of your character's first texture row that Edit here can open, and of the texture row they picked.
        if (actor.Entity is { ObjectIndex: 0 } && TextureSessionsTab.IsTextureRow(node) && TextureSessionsTab.TextureEditAvailable(node))
        {
            TourTargets.Mark(TourTargetIds.OnScreenRowMore);
            if (ReferenceEquals(node, _rows.TourRows.Texture))
                TourTargets.Mark(TourTargetIds.OnScreenRowMorePick);
        }
    }

    /// <summary>
    /// The model, texture and material rows the tours that edit point at: on your character's gear in the best slot
    /// (<see cref="TourPicks.Slots"/>), among the rows the list draws now (the kinds picked and the search), modded or Game data.
    /// </summary>
    private (ResourceView? Model, ResourceView? Texture, ResourceView? Material) PickTourRows(IReadOnlyList<ActorView> actors)
    {
        if (actors.FirstOrDefault(actor => actor.Entity is { ObjectIndex: 0 }) is not { } you)
            return default;
        var filterBySearch = _search.Active && !_search.ActorIdentityMatches(you);
        // As DrawSection lists them.
        var items = you.RootsInSection(ResourceSection.Gear)
            .Where(root => _kinds.AdmitsSubtree(root) && (!filterBySearch || _search.Matches(root)))
            .Select(root => (UiText.Safe(root.Slot), root.Flattened.Where(row => _kinds.Admits(row) && (!filterBySearch || _search.Matches(row)))))
            .ToList();
        ResourceView? Pick(ResourceKinds kind) => TourPicks.Row(items, row => _rows.TourRank(row, kind));
        return (Pick(ResourceKinds.Model), Pick(ResourceKinds.Texture), Pick(ResourceKinds.Material));
    }

    /// <summary> The list shows textures: the Textures chip is picked. </summary>
    internal bool TexturesPicked => _kinds.Contains(ResourceKinds.Texture);

    /// <summary> Lists only <paramref name="kind"/>, as its chip alone does, with no search left to hide its rows. </summary>
    internal void ShowOnly(ResourceKinds kind)
    {
        _kinds.Set(kind);
        _filter = string.Empty;
    }

    /// <summary> The game path whose row of your character marks its Source for the tours; null for none. </summary>
    internal string? TourSourcePath { get; set; }

    /// <summary> The On Screen view model: Penumbra's resources, rebuilt only when the snapshot or the vanilla toggle changes. </summary>
    private List<ActorView> ReadActors()
    {
        var items = _onScreen.Items;
        var includeVanilla = _config.IncludeVanillaResources;
        if (ReferenceEquals(items, _actorSnapshot) && includeVanilla == _actorSnapshotIncludesVanilla)
            return _actors;

        var result = new List<ActorView>(items.Count);
        foreach (var entity in items)
        {
            var byModel = OnScreenService.ProjectVisibleResourceNodes(entity.ResourceRoots, includeVanilla)
                .Select(ResourceViews.FromNode)
                .ToList();
            result.Add(new ActorView(entity, entity.PresentationCategory.ToString(), UiText.Safe(entity.Name),
                ResourceViews.GroupBodyFeatures(byModel), entity.ObjectIndex, byModel));
        }

        _actorSnapshot = items;
        _actorSnapshotIncludesVanilla = includeVanilla;
        _actors = result;
        _search.Invalidate();
        return result;
    }

    private bool ActorMatches(ActorView actor)
        => actor.Roots.Any(_kinds.AdmitsSubtree)
        && (actor.Entity is null || !_search.Active || _search.ActorIdentityMatches(actor) || actor.Roots.Any(_search.Matches));
}
