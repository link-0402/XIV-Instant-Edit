using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Library;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Studio.Windows.Panels;

/// <summary>
/// The "Add from game" view of both modes: browse the game's items and features and add them to the
/// modpack (Build mode) or the open mod (Edit mode) with the + button, or by dragging a tile onto the
/// list on the left.
/// Gear is browsed by slot and item name; character features (hair, face, body, tail, ears) by
/// race and id.
///
/// Lists draw only the tiles in view (a slot can hold thousands of items), and the
/// search waits for typing to pause before re-filtering.
/// </summary>
internal sealed class ItemBrowserPanel
{
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(150);

    private readonly SubjectKind[] _kinds =
        { SubjectKind.Gear, SubjectKind.Weapon, SubjectKind.Minion, SubjectKind.Mount, SubjectKind.Hair, SubjectKind.Face, SubjectKind.Body, SubjectKind.Tail, SubjectKind.Ear, SubjectKind.Animation };
    private readonly string[] _kindLabels;

    private readonly StudioHost _host;
    private readonly IItemShelf _session;

    private SubjectKind _kind;

    // ── Weapons ──────────────────────────────────────────────────────────────
    private string[] _weaponCategories = { "All weapons" };
    private int _weaponCategory;
    private List<WeaponModel> _filteredWeapons = new();

    // ── Minions and mounts ───────────────────────────────────────────────────
    private List<CreatureModel> _filteredCreatures = new();

    private bool IsCreatureKind => _kind is SubjectKind.Minion or SubjectKind.Mount;
    private CreatureKind CreatureKindShown => _kind == SubjectKind.Mount ? CreatureKind.Mount : CreatureKind.Minion;

    // ── Animations ───────────────────────────────────────────────────────────
    private static readonly string[] AnimationLists = { "Emotes", "Other animations" };
    private int _animationList;
    private List<AnimationTarget> _filteredAnimations = new();
    private object? _animationsFrom;

    // ── Gear ─────────────────────────────────────────────────────────────────
    private readonly EquipSlot[] _allSlots = SlotInfo.AllSlots.ToArray();
    private readonly string[]    _slotLabels;
    private int _slotIndex;
    private List<GameDataService.GameItem> _allItems = new();
    private List<GameDataService.GameItem> _filtered = new();

    // ── Free set finder (Gear) ───────────────────────────────────────────────
    private bool _findFree;
    private bool _freeAccessory;
    private readonly HashSet<EquipSlot> _freeSlots = new() { EquipSlot.Body };
    private bool _onlyFree;
    private readonly List<FreeRow> _freeRows = new();
    private int _freeSetCount;
    private bool _hideModded;
    private int _itemRevision = -1;

    /// <summary>A row of the finder's list: a set's header, or one item of a slot asked for.</summary>
    private readonly record struct FreeRow(ItemSet Set, GameDataService.GameItem? Item);

    // ── Features ─────────────────────────────────────────────────────────────
    private string _featureRace;
    private List<ushort> _featureIds = new();
    private object? _filteredFrom;
    private SkinKind _skin;

    // ── Shared ───────────────────────────────────────────────────────────────
    private string _search;
    private bool _configuredOnly;
    private readonly Stopwatch _sinceTyped = new();
    private bool _filterPending;
    private bool _loaded;
    private bool _scrollToSelection;

    public ItemBrowserPanel(StudioHost host, IItemShelf session)
    {
        _host  = host;
        _session = session;
        _slotLabels = _allSlots.Select(s => SlotInfo.DisplayLabelMap[s]).ToArray();
        _kindLabels = _kinds.Select(KindTab).ToArray();

        var cfg = host.Configuration;
        // Saved as the kind itself; older settings saved the tab index, which matched the kinds then.
        _kind        = Array.IndexOf(_kinds, (SubjectKind)cfg.LastBrowserKind) >= 0 ? (SubjectKind)cfg.LastBrowserKind : SubjectKind.Gear;
        _slotIndex   = Math.Clamp(cfg.LastSlotIndex, 0, _allSlots.Length - 1);
        _search      = cfg.LastItemSearch;
        _featureRace = cfg.LastFeatureRace;
    }

    public void Draw()
    {
        if (!_host.GameData.IsItemCacheReady)
        {
            Lu.SectionHeader("Replace");
            Waiting("Loading game items");
            return;
        }

        if (!_loaded)
        {
            // The last pick may be an animation, which resolves from the emote list read on a worker.
            if (!ModpackLoading.CanResolve(new[] { _host.Configuration.LastItemRowId }, _host.GameData.AnimationScanStatus))
            {
                Lu.SectionHeader("Replace");
                Waiting("Reading the game's emotes");
                return;
            }
            FirstLoad();
        }

        Lu.SectionHeader("Browse the game");
        Lu.Tooltip(_session is PortSession
            ? "Click + or drag an item to the modpack list on the left."
            : $"Click + or drag an item to the list on the left to add it to the {_session.ShelfName}.");
        DrawKindSwitch();
        ImGui.Spacing();

        bool listReady = _kind switch
        {
            SubjectKind.Gear      => DrawGearFilters(),
            SubjectKind.Weapon    => DrawWeaponFilters(),
            SubjectKind.Minion or SubjectKind.Mount => true,
            SubjectKind.Animation => DrawAnimationFilters(),
            _                     => DrawFeatureFilters(),
        };
        if (!listReady)
            return;

        if (_kind is SubjectKind.Gear or SubjectKind.Weapon)
            DrawModFilter();
        DrawSearchRow();
        ImGui.Spacing();

        float footerH = ImGui.GetTextLineHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;

        if (ImGui.BeginChild("##SubjectList", new Vector2(-1, -footerH), true))
        {
            switch (_kind)
            {
                case SubjectKind.Gear when _findFree: DrawFreeSetList(); break;
                case SubjectKind.Gear:      DrawGearList();      break;
                case SubjectKind.Weapon:    DrawWeaponList();    break;
                case SubjectKind.Minion or SubjectKind.Mount: DrawCreatureList(); break;
                case SubjectKind.Animation: DrawAnimationList(); break;
                default:                    DrawFeatureList();   break;
            }
        }
        ImGui.EndChild();

        var (shown, total) = _kind switch
        {
            SubjectKind.Gear when _findFree => (_freeSetCount, _freeSetCount),
            SubjectKind.Gear      => (_filtered.Count, _allItems.Count),
            SubjectKind.Weapon    => (_filteredWeapons.Count, WeaponsInCategory().Count()),
            SubjectKind.Minion or SubjectKind.Mount => (_filteredCreatures.Count, _host.GameData.GetCreatures(CreatureKindShown).Count),
            SubjectKind.Animation => (_filteredAnimations.Count, _host.GameData.AnimationTargets(_animationList == 0)?.Count ?? 0),
            _                     => (_featureIds.Count, AllIdsForRace().Count),
        };
        Lu.Hint(shown == total ? $"{total} {Noun(total)}" : $"{shown} of {total} {Noun(total)}");
        ImGui.SameLine();
        var inPack = $"{_session.ShelfCount} in the {_session.ShelfName}";
        if (_session.AddsTo is { } place)
            inPack = $"Adds to {place} · {inPack}";
        var fitted = ResourceStyle.Fit(inPack, ImGui.GetContentRegionAvail().X);
        Lu.AlignRight(ImGui.CalcTextSize(fitted).X);
        ImGui.TextColored(Theme.Accent, fitted);
        if (fitted != inPack)
            Lu.Tooltip(inPack);
    }

    private uint SelectedKey => _session.ShelfSelection;

    /// <summary>The row last clicked in this browser (highlighted even if it is not in the pack).</summary>
    private uint _picked;

    /// <summary>The subject of the last clicked tile, for the browser's inspector.</summary>
    public PortSubject? Highlighted { get; private set; }

    private string Noun(int n) => _kind switch
    {
        SubjectKind.Gear      => _findFree ? "sets" : "items",
        SubjectKind.Weapon    => "weapon models",
        SubjectKind.Minion    => "minions",
        SubjectKind.Mount     => "mount models",
        SubjectKind.Animation => _animationList == 0 ? "emotes" : "animations",
        _                     => $"{FeatureNaming.KindLabel(_kind).ToLowerInvariant()} IDs",
    };

    private static string KindTab(SubjectKind kind) => kind switch
    {
        SubjectKind.Gear      => "Gear",
        SubjectKind.Weapon    => "Weapons",
        SubjectKind.Minion    => "Minions",
        SubjectKind.Mount     => "Mounts",
        SubjectKind.Ear       => "Ears",
        SubjectKind.Animation => "Animations",
        _                     => FeatureNaming.KindLabel(kind),
    };

    private static void Waiting(string text)
    {
        Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Muted);
        ImGui.SameLine();
        Lu.Hint(text);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Kind switch and filters
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawKindSwitch()
    {
        // As many buttons per row as fit their longest label; the rest wrap to an even second row.
        float spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        float avail = ImGui.GetContentRegionAvail().X;
        float least = _kindLabels.Max(l => ImGui.CalcTextSize(l).X) + ImGui.GetStyle().FramePadding.X * 2;
        int fit = Math.Clamp((int)((avail + spacing) / (least + spacing)), 1, _kinds.Length);
        int rows = (_kinds.Length + fit - 1) / fit;
        int perRow = (_kinds.Length + rows - 1) / rows;
        float w = (avail - spacing * (perRow - 1)) / perRow;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, ImGui.GetStyle().ItemSpacing.Y));
        for (int i = 0; i < _kinds.Length; i++)
        {
            if (i % perRow != 0) ImGui.SameLine();
            bool active = _kind == _kinds[i];
            ImGui.PushStyleColor(ImGuiCol.Button, active ? Theme.Accent with { W = 0.45f } : Theme.Band);
            ImGui.PushStyleColor(ImGuiCol.Text,   active ? new Vector4(1, 1, 1, 1) : Theme.Muted);
            if (ImGui.Button($"{_kindLabels[i]}##kind", new Vector2(w, 0)) && !active)
            {
                _kind = _kinds[i];
                Reload();
                SaveBrowserState();
            }
            ImGui.PopStyleColor(2);
        }
        ImGui.PopStyleVar();
    }

    private void DrawModFilter()
    {
        bool finder = _kind == SubjectKind.Gear && _findFree;
        var occupied = _host.Library.Occupied;
        var collection = _host.Library.PlayerCollection();
        occupied.Need(collection);
        bool changed = !finder && Lu.Checkbox("Hide modded", ref _hideModded);
        if (!finder)
        {
            Lu.Tooltip("Hide items changed in your active collection, excluding the mod being edited.");
            if (collection is { } current)
            {
                ImGui.SameLine();
                Lu.Hint(ResourceStyle.Fit(current.Name, ImGui.GetContentRegionAvail().X));
            }
        }
        int revision = occupied.Revision;
        if (changed || (finder || _hideModded) && revision != _itemRevision)
            ApplyFilter();
        _itemRevision = revision;
        if (occupied.Unknown && occupied.Ready)
            Lu.HintWrapped("Penumbra is unavailable. Showing the last known results.");
        else if (!occupied.Ready && !finder)
            Lu.HintWrapped(occupied.Unknown || collection == null
                ? "Mod status unavailable. Showing all matches." : "Checking mods");
    }

    private bool DrawGearFilters()
    {
        float button = ImGui.GetFrameHeight();
        if (_findFree)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Accent, "Free item sets");
            ImGui.SameLine();
            Lu.AlignRight(button);
        }
        else
        {
            ImGui.SetNextItemWidth(-(button + ImGui.GetStyle().ItemSpacing.X));
            if (Lu.Combo("##Slot", ref _slotIndex, _slotLabels))
            {
                Reload();
                SaveBrowserState();
            }
            Lu.Tooltip("Equipment slot");
            ImGui.SameLine();
        }

        ImGui.PushStyleColor(ImGuiCol.Text, _findFree ? Theme.Accent : Theme.Muted);
        if (Lu.IconButton("FindFree", FontAwesomeIcon.LayerGroup, _findFree ? "Back to the slot list" : "Find item sets with free slots"))
        {
            _findFree = !_findFree;
            ApplyFilter();
        }
        ImGui.PopStyleColor();

        if (_findFree && DrawFreeSetFilters())
            ApplyFilter();
        return true;
    }

    /// <summary>The finder's slot boxes, gear on one row and accessories on the next, and "Only these free". Returns whether one changed.</summary>
    private bool DrawFreeSetFilters()
    {
        bool changed = SlotBoxes(FreeSets.GearSlots, accessory: false);
        changed |= SlotBoxes(FreeSets.AccessorySlots, accessory: true);
        changed |= Lu.Checkbox("Only these free##OnlyFree", ref _onlyFree);
        Lu.Tooltip("Show only sets whose other slots are all modded.");
        return changed;
    }

    /// <summary>One group's slot boxes; ticking one clears the other group, as gear and accessory ids are counted apart.</summary>
    private bool SlotBoxes(EquipSlot[] slots, bool accessory)
    {
        bool changed = false;
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            var label = $"{FreeSlotLabel(slot)}##free{slot}";
            if (i > 0)
            {
                float width = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(FreeSlotLabel(slot)).X;
                ImGui.SameLine();
                if (ImGui.GetContentRegionAvail().X < width)
                    ImGui.NewLine();
            }
            bool on = _freeAccessory == accessory && _freeSlots.Contains(slot);
            if (!Lu.Checkbox(label, ref on))
                continue;
            if (_freeAccessory != accessory)
            {
                _freeSlots.Clear();
                _freeAccessory = accessory;
            }
            if (on) _freeSlots.Add(slot);
            else    _freeSlots.Remove(slot);
            changed = true;
        }
        return changed;
    }

    private static string FreeSlotLabel(EquipSlot slot) => slot switch
    {
        EquipSlot.Earring                       => "Ears",
        EquipSlot.RingRight or EquipSlot.RingLeft => "Ring",
        _                                       => SlotInfo.DisplayLabelMap[slot],
    };

    private bool DrawWeaponFilters()
    {
        ImGui.SetNextItemWidth(-1);
        if (Lu.Combo("##WeaponCategory", ref _weaponCategory, _weaponCategories))
            ApplyFilter();
        Lu.Tooltip("Weapon class");
        return true;
    }

    /// <summary>Emotes or every other animation. Returns false while the game's sheets are still being read.</summary>
    private bool DrawAnimationFilters()
    {
        ImGui.SetNextItemWidth(-1);
        if (Lu.Combo("##AnimationList", ref _animationList, AnimationLists))
            ApplyFilter();
        Lu.Tooltip("Emotes include start and end animations. Other animations are all remaining action timelines by name.");

        var targets = _host.GameData.AnimationTargets(_animationList == 0);
        if (targets == null)
        {
            Waiting("Reading the game's emotes and animations");
            return false;
        }
        if (!ReferenceEquals(targets, _animationsFrom))
        {
            _animationsFrom = targets;
            ApplyFilter();
        }
        return true;
    }

    /// <summary>Race picker for features. Returns false while the game's files are still being scanned.</summary>
    private bool DrawFeatureFilters()
    {
        var ids = _host.GameData.GetFeatureIds(_kind);
        if (ids == null)
        {
            Waiting($"Finding every {FeatureNaming.KindLabel(_kind).ToLowerInvariant()} in the game");
            return false;
        }
        if (!ReferenceEquals(ids, _filteredFrom))
        {
            // The scan finished (or the kind changed) since the list was last filtered.
            _filteredFrom = ids;
            ApplyFilter();
        }
        if (ids.Count == 0)
        {
            Lu.HintWrapped($"No {FeatureNaming.KindLabel(_kind).ToLowerInvariant()} IDs were found in the game files.");
            return false;
        }

        var races = ids.Keys.OrderBy(rg => rg.RaceCode, StringComparer.Ordinal).ToList();
        int raceIdx = races.FindIndex(rg => rg.RaceCode == _featureRace);
        if (raceIdx < 0)
        {
            raceIdx = 0;
            _featureRace = races[0].RaceCode;
            ApplyFilter();
        }

        var labels = races.Select(rg => rg.DisplayName).ToArray();
        ImGui.SetNextItemWidth(-1);
        if (Lu.Combo("##FeatureRace", ref raceIdx, labels))
        {
            _featureRace = races[raceIdx].RaceCode;
            ApplyFilter();
            SaveBrowserState();
        }
        Lu.Tooltip(_kind == SubjectKind.Hair
            ? "Race to open this hairstyle for. You can add more races in the item's set-up."
            : "Race and gender this feature belongs to.");
        if (_kind == SubjectKind.Body)
        {
            var owner = new FeatureSubject(_kind, RaceInfo.SkinOwner(races[raceIdx]), 1);
            var skins = SkinMaterials.Choices(owner).ToList();
            int picked = skins.IndexOf(SkinFor(owner));
            ImGui.SetNextItemWidth(-1);
            if (Lu.Combo("##BodySkin", ref picked, skins.Select(s => SkinMaterials.Label(s, owner)).ToArray()))
            {
                _skin = skins[picked];
                if (Highlighted is FeatureSubject { Kind: SubjectKind.Body } body)
                    Highlighted = SkinMaterials.StartWith(body, SkinFor(body));
            }
            Lu.Tooltip("Body material your textures are for");
        }
        return true;
    }

    private void DrawSearchRow()
    {
        var hint = _kind switch
        {
            SubjectKind.Gear or SubjectKind.Weapon or SubjectKind.Minion or SubjectKind.Mount => "Search name or model ID",
            SubjectKind.Animation                  => "Search name, command or animation key",
            _                                      => "Search ID",
        };
        ImGui.SetNextItemWidth(-(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X));
        if (ImGui.InputTextWithHint("##Search", hint, ref _search, 256))
        {
            _filterPending = true;
            _sinceTyped.Restart();
        }
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, _configuredOnly ? Theme.Accent : Theme.Muted);
        if (Lu.IconButton("ConfiguredOnly", FontAwesomeIcon.Star,
                _configuredOnly ? "Showing only what you have set up — click to show all" : "Show only what you have set up"))
        {
            _configuredOnly = !_configuredOnly;
            ApplyFilter();
        }
        ImGui.PopStyleColor();

        if (_filterPending && _sinceTyped.Elapsed >= SearchDelay)
        {
            _filterPending = false;
            ApplyFilter();
            SaveBrowserState();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Lists
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawGearList()
    {
        if (_filtered.Count == 0)
        {
            Lu.Hint(_hideModded ? "No matches. Try turning off Hide modded." : _configuredOnly ? "(no items set up in this slot)" : "(no items match)");
            return;
        }

        int selected = _scrollToSelection ? _filtered.FindIndex(i => i.RowId == SelectedKey) : -1;
        DrawTiles(_filtered.Count, selected, i => DrawGearTile(_filtered[i]));
    }

    private void DrawGearTile(GameDataService.GameItem item)
        => DrawTile(item.RowId, item.Name, $"{SlotInfo.DisplayLabelMap[item.Slot]} · {item.ModelIdDisplay}", _session.HasWork(item.RowId),
            () => new GearSubject(item), item.Icon,
            $"{item.Name}\nModel {item.ModelIdDisplay}", item.Name);

    /// <summary>The finder's results: each set's header, then the items of the slots asked for.</summary>
    private void DrawFreeSetList()
    {
        var occupied = _host.Library.Occupied;
        if (!occupied.Ready)
        {
            Waiting(occupied.Unknown || _host.Library.PlayerCollection() == null ? "Penumbra isn't responding" : "Reading what your mods change");
            return;
        }
        if (_freeSlots.Count == 0)
        {
            Lu.Hint("(tick a slot)");
            return;
        }
        if (_freeRows.Count == 0)
        {
            Lu.Hint("(no sets match)");
            return;
        }

        float header = ImGui.GetFrameHeight(), tile = Tile.Height();
        var heights = _freeRows.Select(r => r.Item == null ? header : tile).ToList();
        VirtualRows.Draw(heights, i =>
        {
            var row = _freeRows[i];
            if (row.Item is { } item)
                DrawGearTile(item);
            else
                DrawSetHeader(row.Set);
        });
    }

    private void DrawSetHeader(ItemSet set)
    {
        int free = set.Slots.Count(s => !s.Taken);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Accent, set.IdDisplay);
        ImGui.SameLine();
        Lu.Hint($"{free} of {set.Slots.Count} slots free");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(string.Join("\n", set.Slots.Select(s => $"{FreeSlotLabel(s.Slot)}: {(s.Taken ? "modded" : "free")}")));
    }

    private void DrawWeaponList()
    {
        if (_filteredWeapons.Count == 0)
        {
            Lu.Hint(_hideModded ? "No matches. Try turning off Hide modded." : _configuredOnly ? "(no weapons set up here)" : "(no weapons match)");
            return;
        }

        int selected = _scrollToSelection ? _filteredWeapons.FindIndex(w => new WeaponSubject(w).Key == SelectedKey) : -1;
        DrawTiles(_filteredWeapons.Count, selected, i =>
        {
            var weapon = _filteredWeapons[i];
            var subject = new WeaponSubject(weapon);
            DrawTile(subject.Key, subject.DisplayName,
                $"{(weapon.Category.Length > 0 ? weapon.Category : "Weapon")} · {weapon.IdDisplay}{(weapon.OffHand ? " · off hand" : "")}",
                _session.HasWork(subject.Key), () => subject, weapon.Icon,
                $"{subject.DisplayName}\n{subject.ModelGamePath(default)}", weapon.Name);
        });
    }

    private void DrawCreatureList()
    {
        if (_filteredCreatures.Count == 0)
        {
            Lu.Hint(_configuredOnly ? "(nothing set up here)" : "No matches");
            return;
        }

        int selected = _scrollToSelection ? _filteredCreatures.FindIndex(c => CreatureSubject.KeyOf(c) == SelectedKey) : -1;
        DrawTiles(_filteredCreatures.Count, selected, i =>
        {
            var creature = _filteredCreatures[i];
            var subject = new CreatureSubject(creature);
            var variant = creature.Variant > 1 ? $" · v{creature.Variant}" : string.Empty;
            DrawTile(subject.Key, subject.DisplayName, $"{subject.KindLabel} · {creature.IdDisplay}{variant}", _session.HasWork(subject.Key),
                () => subject, creature.Icon, $"{subject.DisplayName}\n{subject.ModelGamePath(default)}",
                extraBadge: SharedModelBadge(_host.GameData, subject));
        });
    }

    /// <summary>A badge naming the other minions and mounts a creature's model also changes, or the races that wear a body's skin; null for anything else.</summary>
    internal static Badge? SharedModelBadge(GameDataService gameData, PortSubject subject)
    {
        if (subject is FeatureSubject { Kind: SubjectKind.Body } body)
        {
            var wearers = RaceInfo.AllRaces.Where(rg => rg != body.Race && RaceInfo.SkinOwner(rg) == body.Race).Select(rg => rg.DisplayName).ToList();
            return wearers.Count == 0 ? null : new Badge("shared skin", Theme.Warn, $"Also changes {string.Join(", ", wearers)}.");
        }
        if (subject is not CreatureSubject creature)
            return null;
        var others = gameData.CreaturesSharing(creature.Model);
        if (others.Count == 0)
            return null;
        const int shown = 6;
        var names = string.Join(", ", others.Take(shown).Select(c => new CreatureSubject(c).DisplayName));
        var more = others.Count > shown ? $" and {others.Count - shown} more" : string.Empty;
        return new Badge("shared model", Theme.Warn, $"Also changes {names}{more}.");
    }

    private void DrawAnimationList()
    {
        if (_filteredAnimations.Count == 0)
        {
            Lu.Hint(_configuredOnly ? "(nothing set up here)" : "No matches");
            return;
        }

        int selected = _scrollToSelection ? _filteredAnimations.FindIndex(t => t.Key == SelectedKey) : -1;
        DrawTiles(_filteredAnimations.Count, selected, i =>
        {
            var target = _filteredAnimations[i];
            int editable = target.Timelines.Count(t => t.Editable);
            var subtitle = target.Command.Length > 0
                ? $"{target.Command} · {editable} animation(s)"
                : editable > 0 ? target.Timelines[0].Key : target.Timelines[0].Reason ?? "can't be replaced";
            var lines = target.Timelines.Select(t => t.Editable ? t.Key : $"{t.Key}  ({t.Reason})");
            DrawTile(target.Key, target.Name, subtitle, _session.HasWork(target.Key), () => new AnimationSubject(target), target.Icon,
                $"{target.Name}\n{string.Join("\n", lines)}");
        });
    }

    private void DrawFeatureList()
    {
        if (_featureIds.Count == 0)
        {
            Lu.Hint(_configuredOnly ? "(nothing set up for this race)" : "(no IDs match)");
            return;
        }

        var race = CurrentRace();
        if (race == null) return;

        var label = FeatureNaming.KindLabel(_kind);
        int selected = -1;
        if (_scrollToSelection)
            selected = _featureIds.FindIndex(id => Feature(race.Value, id).Key == SelectedKey);

        DrawTiles(_featureIds.Count, selected, i =>
        {
            var subject = Feature(race.Value, _featureIds[i]);
            DrawTile(subject.Key, $"{label} {subject.Id}", $"{subject.Race.DisplayName} · {subject.IdDisplay}", _session.HasWork(subject.Key),
                () => subject, 0,
                $"{subject.DisplayName}\n{(subject.MaterialsOnly ? subject.MaterialFolder(subject.Race) : subject.ModelGamePath(race.Value))}",
                extraBadge: SharedModelBadge(_host.GameData, subject),
                withSkin: subject.Kind == SubjectKind.Face ? SkinMaterials.StartWith(subject, SkinKind.Vanilla) : null);
        });
    }

    /// <summary>The feature a row stands for: a body is the one of the race whose skin is worn, with the material picked above.</summary>
    private FeatureSubject Feature(RaceGender race, ushort id)
        => _kind == SubjectKind.Body
            ? Skinned(new FeatureSubject(_kind, RaceInfo.SkinOwner(race), id))
            : new FeatureSubject(_kind, race, id);

    private FeatureSubject Skinned(FeatureSubject body) => SkinMaterials.StartWith(body, SkinFor(body));

    /// <summary>The body skin picked, or the game's for a body that doesn't have that one.</summary>
    private SkinKind SkinFor(FeatureSubject body) => SkinMaterials.Choices(body).Contains(_skin) ? _skin : SkinKind.Vanilla;

    /// <summary>Submits only the tiles in view — a slot can hold thousands of items.</summary>
    private void DrawTiles(int count, int scrollTo, Action<int> drawTile)
    {
        int reveal = -1;
        if (_scrollToSelection)
        {
            _scrollToSelection = false;
            reveal = scrollTo;
        }

        var heights = Enumerable.Repeat(Tile.Height(), count).ToList();
        VirtualRows.Draw(heights, drawTile, reveal);
    }

    /// <summary>
    /// One browser tile. Clicking only highlights it (or, for something already in the pack, shows
    /// its set-up); adding takes the + button or a drag onto the modpack list, so a stray click never
    /// changes the modpack.
    /// </summary>
    private void DrawTile(uint key, string name, string subtitle, bool configured, Func<PortSubject> subject, uint icon, string tooltip,
        string? itemName = null, Badge? extraBadge = null, PortSubject? withSkin = null)
    {
        bool inPack = _session.OnShelf(key);
        bool sel = key == _picked || key == SelectedKey;
        // Gear and weapons: the mods of the player's collection that already change this item.
        var changedBy = itemName != null ? _host.Library.Occupied.ModsChanging(itemName, OwnMod) : Array.Empty<ModRef>();
        var modded = changedBy.Count > 0 ? ChangedByText(changedBy) : null;

        var badges = new List<Badge>();
        if (inPack)
            badges.Add(new Badge($"in the {_session.ShelfName}", Theme.Good));
        else if (configured)
            badges.Add(new Badge("set up before", Theme.Accent, "You have a saved set-up for this. Adding it again restores it."));
        if (modded != null)
            badges.Add(new Badge("modded", Theme.Bad, modded));
        if (extraBadge is { } extra)
            badges.Add(extra);

        var add = new TileAction(inPack ? FontAwesomeIcon.ArrowRight : FontAwesomeIcon.Plus,
            inPack ? $"In this {_session.ShelfName} — open it" : $"Add to {_session.AddsTo ?? $"this {_session.ShelfName}"}",
            () =>
            {
                _picked = key;
                Highlighted = subject();
                _session.AddToShelf(Highlighted);
            }, inPack ? Theme.Good : Theme.Accent);
        var actions = new List<TileAction> { add };
        if (withSkin != null && !inPack)
            actions.Insert(0, new TileAction(FontAwesomeIcon.Palette, "Add with its skin material", () =>
            {
                _picked = key;
                Highlighted = subject();
                _session.AddToShelf(withSkin);
            }, Theme.Accent));

        var tileAt   = ImGui.GetCursorScreenPos();
        var tileSize = new Vector2(ImGui.GetContentRegionAvail().X, Tile.Height());
        var result = Tile.Draw(new TileSpec
        {
            Id          = $"k{key}",
            Title       = name,
            TitleColor  = modded != null ? Theme.Bad : configured && !inPack ? Theme.Accent : null,
            Subtitle    = subtitle,
            Icon        = _kind switch
            {
                SubjectKind.Gear      => FontAwesomeIcon.Tshirt,
                SubjectKind.Weapon    => FontAwesomeIcon.ShieldAlt,
                SubjectKind.Minion    => FontAwesomeIcon.Paw,
                SubjectKind.Mount     => FontAwesomeIcon.Horse,
                SubjectKind.Animation => FontAwesomeIcon.Running,
                _                     => FontAwesomeIcon.User,
            },
            IconColor   = inPack ? Theme.Good : Theme.Muted,
            DrawThumb   = icon != 0 ? side => GameIcons.Draw(icon, side) : null,
            Badges      = badges,
            Actions     = actions,
            Selected    = sel,
            AfterButton = () => SubjectDrop.Source(subject(), inPack, _session.ShelfName),
            Tooltip     = tooltip + (modded != null ? $"\n\n{modded}" : string.Empty)
                        + (inPack ? $"\n\nAlready in the {_session.ShelfName}." : "\n\nAdd it with + or by dragging it onto the list on the left."),
        }, tileSize);
        // The build tour points at the first tile, in the draft's window only.
        if (_session is PortSession { ForMod: false })
            TourTargets.MarkRect(TourTargetIds.BuildBrowseTile, tileAt, tileAt + tileSize);

        if (result.Clicked)
        {
            _picked = key;
            Highlighted = subject();
        }
        if (result.DoubleClicked)
            _session.AddToShelf(subject());
    }

    /// <summary>The mod open in Edit mode, whose own changes don't count as another mod's; null in Build mode.</summary>
    private string? OwnMod => (_session as ModSession)?.Project?.FolderName;

    private string ChangedByText(IReadOnlyList<ModRef> mods)
    {
        const int shown = 8;
        var lines = string.Join("\n", mods.Take(shown).Select(m => $"• {m.Name}"));
        var more = mods.Count > shown ? $"\nand {mods.Count - shown} more" : string.Empty;
        return $"Changed in {_host.Library.Occupied.CollectionName} by:\n{lines}{more}";
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Loading / filtering
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Restores the last subject once the item cache is ready, switching kind, slot or race to show it.</summary>
    private void FirstLoad()
    {
        _loaded = true;
        var subject = PortSubject.FromKey(_host.Configuration.LastItemRowId, _host.GameData);
        switch (subject)
        {
            case GearSubject gear:
                _kind = SubjectKind.Gear;
                int slotIdx = Array.IndexOf(_allSlots, gear.Item.Slot);
                if (slotIdx >= 0) _slotIndex = slotIdx;
                break;
            case FeatureSubject feature:
                _kind = feature.Kind;
                _featureRace = feature.Race.RaceCode;
                break;
            case WeaponSubject when Array.IndexOf(_kinds, SubjectKind.Weapon) >= 0:
                _kind = SubjectKind.Weapon;
                break;
            case CreatureSubject creature when Array.IndexOf(_kinds, creature.Kind) >= 0:
                _kind = creature.Kind;
                break;
            case AnimationSubject animation when Array.IndexOf(_kinds, SubjectKind.Animation) >= 0:
                _kind = SubjectKind.Animation;
                _animationList = PortSubject.KeyTag(animation.Key) == KeyTagKind.Emote ? 0 : 1;
                break;
        }

        Reload();
        _scrollToSelection = subject != null;
    }

    private void Reload()
    {
        if (_kind == SubjectKind.Gear)
            _allItems = _host.GameData.GetAllItemsForSlot(_allSlots[_slotIndex]);
        else if (_kind == SubjectKind.Weapon)
        {
            var categories = _host.GameData.GetWeapons().Select(w => w.Category).Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            _weaponCategories = new[] { "All weapons" }.Concat(categories).ToArray();
            _weaponCategory = Math.Clamp(_weaponCategory, 0, _weaponCategories.Length - 1);
        }
        ApplyFilter();
    }

    private IEnumerable<WeaponModel> WeaponsInCategory()
    {
        var all = _host.GameData.GetWeapons();
        return _weaponCategory <= 0 || _weaponCategory >= _weaponCategories.Length
            ? all
            : all.Where(w => string.Equals(w.Category, _weaponCategories[_weaponCategory], StringComparison.OrdinalIgnoreCase));
    }

    private RaceGender? CurrentRace()
    {
        foreach (var rg in RaceInfo.AllRaces)
            if (rg.RaceCode == _featureRace)
                return rg;
        return null;
    }

    private IReadOnlyList<ushort> AllIdsForRace()
    {
        var ids = _host.GameData.GetFeatureIds(_kind);
        var race = CurrentRace();
        return ids != null && race != null && ids.TryGetValue(race.Value, out var list) ? list : Array.Empty<ushort>();
    }

    private void ApplyFilter()
    {
        var cfg = _host.Configuration;
        var q = _search.Trim();

        if (_kind == SubjectKind.Animation)
        {
            IEnumerable<AnimationTarget> targets = _host.GameData.AnimationTargets(_animationList == 0) ?? Array.Empty<AnimationTarget>();
            if (_configuredOnly)
                targets = targets.Where(t => _session.HasWork(t.Key));
            if (q.Length > 0)
                targets = targets.Where(t => t.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                          || t.Command.Contains(q, StringComparison.OrdinalIgnoreCase)
                                          || t.Timelines.Any(l => l.Key.Contains(q, StringComparison.OrdinalIgnoreCase)))
                                 .OrderBy(t => t.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1);
            _filteredAnimations = targets.ToList();
            return;
        }

        if (IsCreatureKind)
        {
            IEnumerable<CreatureModel> creatures = _host.GameData.GetCreatures(CreatureKindShown);
            if (_configuredOnly)
                creatures = creatures.Where(c => _session.HasWork(CreatureSubject.KeyOf(c)));
            if (q.Length > 0)
                creatures = creatures.Where(c => ItemSearch.Matches(c.Name, q)
                                              || c.IdDisplay.Contains(q, StringComparison.OrdinalIgnoreCase))
                                     .OrderBy(c => c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1);
            _filteredCreatures = creatures.ToList();
            return;
        }

        if (_kind == SubjectKind.Weapon)
        {
            IEnumerable<WeaponModel> weapons = WeaponsInCategory();
            if (_hideModded)
                weapons = weapons.Where(w => !_host.Library.Occupied.IsChanged(w.Name, OwnMod));
            if (_configuredOnly)
                weapons = weapons.Where(w => _session.HasWork(new WeaponSubject(w).Key));
            if (q.Length > 0)
                weapons = weapons.Where(w => ItemSearch.Matches(w.Name, q)
                                          || w.IdDisplay.Contains(q, StringComparison.OrdinalIgnoreCase))
                                 .OrderBy(w => w.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1);
            _filteredWeapons = weapons.ToList();
            return;
        }

        if (_kind != SubjectKind.Gear)
        {
            var race = CurrentRace();
            IEnumerable<ushort> ids = AllIdsForRace();
            if (race != null && _configuredOnly)
                ids = ids.Where(id => _session.HasWork(Feature(race.Value, id).Key));
            if (q.Length > 0)
                ids = ids.Where(id => id.ToString().Contains(q, StringComparison.Ordinal) || id.ToString("D4").Contains(q, StringComparison.Ordinal));
            _featureIds = ids.ToList();
            return;
        }

        if (_findFree)
        {
            RefreshFreeSets();
            return;
        }

        IEnumerable<GameDataService.GameItem> source = _allItems;
        if (_hideModded)
            source = source.Where(i => !_host.Library.Occupied.IsChanged(i.Name, OwnMod));
        if (_configuredOnly)
            source = source.Where(i => _session.HasWork(i.RowId));

        if (q.Length == 0)
        {
            _filtered = source as List<GameDataService.GameItem> ?? source.ToList();
            return;
        }

        if (ItemSearch.TryParseSetVariant(q, out var set, out var variant))
        {
            _filtered = source.Where(i => i.ModelId == set && i.Variant == variant).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return;
        }

        bool StartsWithQ(GameDataService.GameItem i) =>
            i.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ||
            i.ModelIdPadded.StartsWith(q, StringComparison.OrdinalIgnoreCase) ||
            i.ModelIdDisplay.StartsWith(q, StringComparison.OrdinalIgnoreCase);
        bool ContainsQ(GameDataService.GameItem i) =>
            ItemSearch.Matches(i.Name, q) ||
            i.ModelIdPadded.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            i.ModelIdDisplay.Contains(q, StringComparison.OrdinalIgnoreCase);

        var list = source.ToList();
        var starts   = list.Where(StartsWithQ).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var contains = list.Where(i => !StartsWithQ(i) && ContainsQ(i)).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
        _filtered = starts.Concat(contains).ToList();
    }

    /// <summary>Finds the free sets again: the slots asked for, the search (a set id or an item name), and what the mods change now.</summary>
    private void RefreshFreeSets()
    {
        var occupied = _host.Library.Occupied;
        _freeRows.Clear();
        _freeSetCount = 0;
        if (!occupied.Ready)
            return;

        var own = OwnMod;
        var q = _search.Trim();
        var sets = FreeSets.Find(_allSlots.SelectMany(s => _host.GameData.GetAllItemsForSlot(s)), _freeAccessory, _freeSlots, _onlyFree,
            item => occupied.IsChanged(item.Name, own));
        bool bySetVariant = ItemSearch.TryParseSetVariant(q, out var setId, out var variant);
        foreach (var set in sets)
        {
            if (bySetVariant)
            {
                var items = set.SetId == setId
                    ? set.Slots.Where(s => _freeSlots.Contains(s.Slot)).SelectMany(s => s.Items).Where(i => i.Variant == variant).ToList()
                    : null;
                if (items is not { Count: > 0 })
                    continue;
                _freeSetCount++;
                _freeRows.Add(new FreeRow(set, null));
                foreach (var item in items)
                    _freeRows.Add(new FreeRow(set, item));
                continue;
            }
            if (q.Length > 0 && !set.IdDisplay.Contains(q, StringComparison.OrdinalIgnoreCase) && !set.SetId.ToString().Contains(q, StringComparison.Ordinal)
                && !set.Slots.Any(s => s.Items.Any(i => ItemSearch.Matches(i.Name, q))))
                continue;
            _freeSetCount++;
            _freeRows.Add(new FreeRow(set, null));
            foreach (var slot in set.Slots.Where(s => _freeSlots.Contains(s.Slot)))
                foreach (var item in slot.Items)
                    _freeRows.Add(new FreeRow(set, item));
        }
    }

    private void SaveBrowserState()
    {
        var cfg = _host.Configuration;
        cfg.LastBrowserKind = (int)_kind;
        cfg.LastSlotIndex   = _slotIndex;
        cfg.LastItemSearch  = _search;
        cfg.LastFeatureRace = _featureRace;
        cfg.Save();
    }
}
