using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Panels;

/// <summary>
/// In the inspector when an item's Metadata node is picked: the Penumbra metadata it needs beside its files.
/// EQDP follows the configured models and materials and is only reported; EQP (gear) and EST (hair)
/// are edited here. EQP is written only while a flag differs from the game's own, EST for every race
/// of a hair port, and EQDP only where the game does not already grant what the port writes.
/// </summary>
internal sealed class ItemMetaPanel
{
    private readonly StudioHost _host;
    private readonly PortSession _session;

    public ItemMetaPanel(StudioHost host, PortSession session)
    {
        _host  = host;
        _session = session;
    }

    // The rows edited: the item's own, or one option's own for it (PlaceMeta) in that option's view.
    private Func<ulong?> _eqpEntry = () => null;
    private Action<ulong?> _setEqp = _ => { };
    // The covered slots' entries beside it, and the item's own under an option's.
    private Dictionary<EquipSlot, ulong> _covered = new();
    private Dictionary<EquipSlot, ulong>? _underCovered;
    private Dictionary<string, ushort> _est = new();
    private Dictionary<string, ushort>? _underEst;
    private bool _eqpUnder;
    // The viewed option's own rows and the option, for the EQP's own Change in this option and Use the one underneath.
    private PlaceMeta? _ownRows;
    private string _ownPlace = string.Empty;

    /// <param name="access">
    /// Picked in an option's view: that option's own rows are edited, with "Use the one underneath"; without rows of its
    /// own, the rows that apply there are shown read only, with "Change in this option".
    /// </param>
    public void Draw(PortItem item, PlaceAccess? access = null)
    {
        var place = access?.Viewed;
        var rows = place != null && _session.PlaceOf(item) != place ? item.Meta.In(place) : null;
        bool readOnly = place != null && _session.PlaceOf(item) != place && rows == null;

        Lu.SectionHeader("Metadata");
        Lu.Tooltip("Saved to meta.json as Penumbra overrides for the game's defaults.");

        if (rows != null)
        {
            ImGui.TextColored(Theme.Muted, "Only in " + _session.Label(place!));
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Use the one underneath", "Takes out this option's own entries."))
            {
                _session.UseUnderneath(new Target(TargetKind.Meta, item.Key), place!);
                return;
            }
            ImGui.Separator();
        }
        else if (readOnly)
        {
            ImGui.TextColored(Theme.Muted, "From " + access!.FromLabel);
            if (Lu.IconTextButton(FontAwesomeIcon.Copy, "Change in this option", access.WhyNot ?? $"Gives {_session.Label(place!)} its own entries.",
                    enabled: access.WhyNot == null))
            {
                _session.ChangeMetaIn(item, place!);
                return;
            }
            ImGui.Separator();
        }

        // Read only from another place's own rows: those rows, not the item's.
        var shown = rows ?? (readOnly && access!.From != _session.PlaceOf(item) ? item.Meta.In(access.From) : null);
        if (shown != null)
        {
            // Rows with no EQP of their own: the item's applies there, shown read only.
            _eqpUnder = !shown.OwnEqp;
            _eqpEntry = shown.OwnEqp ? () => shown.EqpEntry : () => item.Meta.EqpEntry;
            _setEqp   = entry => { shown.EqpEntry = entry; shown.EqpIsDefault = false; };
            _covered  = shown.OwnEqp ? shown.CoveredEqp : item.Meta.CoveredEqp;
            _underCovered = item.Meta.CoveredEqp;
            _est      = shown.EstByRace;
            _underEst = item.Meta.EstByRace;
        }
        else
        {
            _eqpUnder = false;
            _eqpEntry = () => item.Meta.EqpEntry;
            _setEqp   = item.Meta.SetEqp;
            _covered  = item.Meta.CoveredEqp;
            _underCovered = null;
            _est      = item.Meta.EstByRace;
            _underEst = null;
        }

        (_ownRows, _ownPlace) = (rows, place ?? string.Empty);
        using (readOnly ? ReadOnlyUi.Begin() : null)
        using (Lu.Disabled(ReadOnlyUi.Active))
            DrawRows(item);
    }

    private void DrawRows(PortItem item)
    {

        if (item.Subject is GearSubject gear)
        {
            DrawEqdp(item, gear);
            ImGui.Spacing();
            if (!DrawOwnEqpButton(item))
                return;
            using (_eqpUnder ? ReadOnlyUi.Begin() : null)
            using (Lu.Disabled(ReadOnlyUi.Active))
                DrawEqp(item, gear);
        }
        else if (item.Subject is FeatureSubject { Kind: SubjectKind.Hair } hair)
        {
            DrawEst(item, hair);
        }
        else if (item.Subject is WeaponSubject)
        {
            Lu.HintWrapped("Weapons need no metadata here. IMC variants use your material automatically.");
        }
        else if (item.Subject is CreatureSubject { UsesImc: true })
        {
            Lu.HintWrapped("No metadata needed. Every colour variant of this model uses your material.");
        }
        else
        {
            Lu.Hint($"This {item.Subject.KindLabel.ToLowerInvariant()} needs no metadata. Its files replace the game's.");
        }
    }

    /// <summary>
    /// In an option's own rows: "Change in this option" for the EQP when the item's applies there, "Use the one underneath"
    /// when it has its own beside other rows. False when a click changed the rows (drawn again next frame).
    /// </summary>
    private bool DrawOwnEqpButton(PortItem item)
    {
        if (_ownRows is not { } rows)
            return true;
        if (!rows.OwnEqp)
            return !Lu.IconTextButton(FontAwesomeIcon.Copy, "Change in this option", $"Gives {_session.Label(_ownPlace)} its own EQP.")
                   || !_session.ChangeEqpIn(item, _ownPlace);
        if (rows.EstByRace.Count > 0)
            return !Lu.IconTextButton(FontAwesomeIcon.Undo, "Use the one underneath", "Takes out this option's own EQP.")
                   || !_session.UseEqpUnderneath(item, _ownPlace);
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // EQDP — derived from the race models
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawEqdp(PortItem item, GearSubject gear)
    {
        var slot = gear.Item.Slot;
        var gameData = _host.GameData;
        bool accessory = SlotInfo.IsAccessory(slot);

        Heading("EQDP", "race deformer parameters", "automatic");
        Lu.Tooltip("Controls whether each race has its own model and material. Set automatically from your race models and materials.");

        var native = gameData.GetNativeRaces(item.Subject);
        var modelsOff = VanillaModels.Off(item, native);
        if (item.Models.Count == 0 && item.Materials.Count == 0 && modelsOff.Count == 0)
        {
            Lu.Hint("(nothing set up yet, so no entries are needed)");
            return;
        }

        // Exactly what the build claims: a model for every race it writes one for, and a material
        // for each base race the materials are named after (male c0101, female c0201).
        var claims = new Dictionary<RaceGender, ushort>();
        foreach (var model in item.Models.Where(m => !native.Contains(m.RaceGender)))
            claims[model.RaceGender] = (ushort)(claims.GetValueOrDefault(model.RaceGender) | EqdpInfo.Model(slot));
        if (item.Materials.Count > 0)
            foreach (var race in gameData.MaterialRaces(item.Subject, item.Models).OfType<RaceGender>())
                claims[race] = (ushort)(claims.GetValueOrDefault(race) | EqdpInfo.Material(slot));

        int added = 0;
        foreach (var model in item.Models)
        {
            bool needed = !native.Contains(model.RaceGender);
            Lu.Icon(needed ? FontAwesomeIcon.Plus : FontAwesomeIcon.Check, needed ? Theme.Accent : Theme.Good);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Muted, needed
                ? $"{model.RaceGender.DisplayName}: model entry added, so this race uses its own model"
                : $"{model.RaceGender.DisplayName}: has a vanilla model; no entry needed");
        }

        // Switched off: the entry drops the race's own bits, so it always counts as written.
        foreach (var race in modelsOff)
        {
            added++;
            Lu.Icon(FontAwesomeIcon.Minus, Theme.Accent);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Muted, $"{race.DisplayName}: vanilla model off; uses {VanillaModels.FallbackRace(item, race, native).DisplayName}'s");
        }

        foreach (var (race, claimed) in claims.OrderBy(c => c.Key.RaceCode, StringComparer.Ordinal))
        {
            ushort vanilla = (ushort)(gameData.VanillaEqdp(race, accessory, gear.Item.ModelId) & EqdpInfo.Mask(slot));
            ushort missing = (ushort)(claimed & ~vanilla);
            if (missing != 0 && !modelsOff.Contains(race)) added++;

            if ((claimed & EqdpInfo.Material(slot)) == 0)
                continue;   // the model side is already listed above

            bool hasMaterial = (vanilla & EqdpInfo.Material(slot)) != 0;
            Lu.Icon(hasMaterial ? FontAwesomeIcon.Check : FontAwesomeIcon.Plus, hasMaterial ? Theme.Good : Theme.Accent);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Muted, hasMaterial
                ? $"{race.DisplayName}: the game already loads its material here"
                : $"{race.DisplayName}: material entry added so the game finds its .mtrl");
            Lu.Tooltip($"Materials are written as mt_c{race.RaceCode} for this gender. Races without their own material use it.");
        }

        Lu.Hint(added == 0
            ? $"Nothing to add. The game already covers {SlotInfo.DisplayLabelMap[slot]} set {gear.Item.ModelId}."
            : $"{added} entr{(added == 1 ? "y" : "ies")} for {SlotInfo.DisplayLabelMap[slot]} set {gear.Item.ModelId}.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // EQP — what the piece hides or shows
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawEqp(PortItem item, GearSubject gear)
    {
        var slot = gear.Item.Slot;
        if (!EqpInfo.HasEntry(slot))
        {
            Heading("EQP", "equipment parameters", "not used by accessories");
            return;
        }

        ulong vanilla = _host.GameData.VanillaEqp(gear.Item.ModelId);
        ulong current = _eqpEntry() ?? vanilla;
        var changes = EqpInfo.Differences(slot, vanilla, current);

        Heading("EQP", "what this piece hides or shows",
            changes.Count == 0 ? "as the game has it" : $"{changes.Count} change(s)");
        Lu.Tooltip("These flags hide or show parts of other gear, such as a coat hiding the thighs. They apply to every item with this model ID.");

        if (vanilla == 0)
        {
            Lu.Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Warn);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Warn, "The game has no entry for this set ID, so every flag starts off.");
        }

        ulong EntryOf(EquipSlot other)
            => _covered.TryGetValue(other, out var set) || _underCovered != null && _underCovered.TryGetValue(other, out set) ? set : vanilla;
        List<EquipSlot> Covered() => EqpInfo.Covered(slot, _eqpEntry() ?? vanilla, EntryOf, other => _session.OfSameSet(item, other) != null);
        void SetCovered(EquipSlot other, ulong next)
        {
            // Over an item's own entry an option's is written also when it is the game's.
            if (next == vanilla && _underCovered?.ContainsKey(other) != true) _covered.Remove(other);
            else                                                             _covered[other] = next;
        }
        // A flag that shows a slot again takes out the entry this piece had for it.
        void Change(Action set)
        {
            var before = Covered();
            set();
            foreach (var shown in before.Except(Covered()))
                _covered.Remove(shown);
            _session.MarkDirty();
        }

        DrawFlags(slot, vanilla, current, next => Change(() => _setEqp(next == vanilla ? null : next)));

        // The slots this piece stands in for, and any it has an entry for.
        foreach (var other in Covered().Union(_covered.Keys.Order()).ToList())
        {
            ImGui.Spacing();
            var name = SlotInfo.DisplayLabelMap[other];
            if (_session.OfSameSet(item, other) is { } owner)
            {
                Heading(name, "covered by this piece", $"set on {owner.Subject.DisplayName}");
                continue;
            }
            ulong entry = EntryOf(other);
            var changed = EqpInfo.Differences(other, vanilla, entry);
            Heading(name, "covered by this piece", changed.Count == 0 ? "as the game has it" : $"{changed.Count} change(s)");
            Lu.Tooltip("This piece hides that slot, so it takes over its flags.");
            DrawFlags(other, vanilla, entry, next => Change(() => SetCovered(other, next)));
            changes.AddRange(changed.Select(c => $"{name}: {c}"));
        }

        ImGui.Spacing();
        bool any = _eqpEntry() != null || _covered.Count > 0;
        using (Lu.Disabled(!any))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Reset to vanilla",
                    !any ? "Already matches the game's defaults — nothing is written." : $"Resets: {string.Join(", ", changes)}"))
            {
                _setEqp(null);
                foreach (var other in _covered.Keys.ToList())
                    SetCovered(other, vanilla);
                _session.MarkDirty();
            }
        }
        if (changes.Count > 0)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, string.Join(", ", changes));
        }
    }

    /// <summary>One slot's flags as checkboxes, the ones changed from the game's in the accent colour.</summary>
    private static void DrawFlags(EquipSlot slot, ulong vanilla, ulong current, Action<ulong> set)
    {
        int columns = ImGui.GetContentRegionAvail().X > Theme.S(560) ? 3 : 2;
        if (!ImGui.BeginTable($"##EqpFlags{slot}", columns, ImGuiTableFlags.SizingStretchSame))
            return;
        foreach (var flag in EqpInfo.Flags(slot))
        {
            ImGui.TableNextColumn();
            bool on = (current & flag.Bit) != 0;
            bool changed = (vanilla & flag.Bit) != (current & flag.Bit);
            if (changed) ImGui.PushStyleColor(ImGuiCol.Text, Theme.Accent);
            if (Lu.Checkbox($"{flag.Label}##eqp{flag.Bit}", ref on))
                set(on ? current | flag.Bit : current & ~flag.Bit);
            if (changed) ImGui.PopStyleColor();
            Lu.Tooltip(changed ? $"{flag.Help}\n\nChanged from the game's default." : flag.Help);
        }
        ImGui.EndTable();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // EST — which skeleton a hair uses per race
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Filter typed into the "from another hair" picker, shared by the rows (one is open at a time).</summary>
    private string _estFilter = string.Empty;

    private void DrawEst(PortItem item, FeatureSubject hair)
    {
        int set = _est.Count;
        Heading("EST", "extra skeleton table", set == 0 ? "as the game has it" : $"{set} race(s) set");
        Lu.Tooltip("The skeleton this hair loads on each race. Hair with its own bones needs an entry.");

        if (item.Models.Count == 0)
        {
            Lu.Hint("(add a race model first; each race gets its own entry)");
            return;
        }

        if (!ImGui.BeginTable("##Est", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
            return;

        ImGui.TableSetupColumn("Race",     ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn("Vanilla",  ImGuiTableColumnFlags.WidthFixed, Theme.S(70));
        ImGui.TableSetupColumn("Skeleton", ImGuiTableColumnFlags.WidthFixed, Theme.S(190));
        ImGui.TableSetupColumn("",         ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableHeadersRow();

        var gameData = _host.GameData;
        ushort? baseSkeleton = hair.BaseRace is { } baseRace ? gameData.VanillaHairSkeleton(baseRace, hair.Id) : null;

        foreach (var model in item.Models.ToList())
        {
            var race = model.RaceGender;
            ImGui.TableNextRow();
            ImGui.PushID(race.RaceCode);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(race.DisplayName);

            var vanilla = gameData.VanillaHairSkeleton(race, hair.Id);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (vanilla is { } v)
                ImGui.TextColored(Theme.Muted, v.ToString("D4"));
            else
                ImGui.TextColored(Theme.Faint, "none");

            // The value shown: this race's override, else (an option's rows) the item's own, else its vanilla entry, else the base race's.
            bool overridden = _est.TryGetValue(race.RaceCode, out var stored);
            int value = overridden ? stored
                : _underEst != null && _underEst.TryGetValue(race.RaceCode, out var under) ? under
                : vanilla ?? baseSkeleton ?? 0;

            ImGui.TableNextColumn();
            float pickW = Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Copy, "From hair");
            ImGui.SetNextItemWidth(-(pickW + ImGui.GetStyle().ItemSpacing.X));
            if (ImGui.InputInt("##skeleton", ref value, 1, 1))
                SetSkeleton(item, race, value, vanilla);
            Lu.Tooltip("Skeleton ID for this race. Matching the game's default writes nothing.");

            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Copy, "From hair",
                    "Use the skeleton of another hairstyle for this race. Its number rarely matches the hair ID."))
            {
                _estFilter = string.Empty;
                ImGui.OpenPopup("##fromhair");
            }
            DrawFromHairPopup(item, race, hair, vanilla);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            DrawEstStatus(item, race, hair, (ushort)System.Math.Clamp(value, 0, ushort.MaxValue), vanilla, overridden);

            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void SetSkeleton(PortItem item, RaceGender race, int value, ushort? vanilla)
    {
        ushort clamped = (ushort)System.Math.Clamp(value, 0, ushort.MaxValue);
        // An option's row is written as it is, 0 included: it applies over the rows underneath while the option is on.
        if (vanilla == clamped && _underEst == null) _est.Remove(race.RaceCode);
        else                                         _est[race.RaceCode] = clamped;
        _session.MarkDirty();
    }

    /// <summary>
    /// Every hairstyle of this race that has a skeleton entry, so one can be borrowed by id: the
    /// skeleton number is not the hair id, so picking the hair is the only way to know it.
    /// </summary>
    private void DrawFromHairPopup(PortItem item, RaceGender race, FeatureSubject hair, ushort? vanilla)
    {
        if (!ImGui.BeginPopup("##fromhair"))
            return;

        var entries = _host.GameData.HairSkeletonEntries(race);
        ImGui.TextColored(Theme.Muted, $"{race.DisplayName}: {entries.Count} hairstyle(s) with a skeleton");
        ImGui.SetNextItemWidth(Theme.S(180));
        ImGui.InputTextWithHint("##estsearch", "Hair ID", ref _estFilter, 8);

        if (ImGui.BeginChild("##estlist", new Vector2(Theme.S(220), Theme.S(240)), false))
        {
            var filter = _estFilter.Trim();
            foreach (var (hairId, skeleton) in entries)
            {
                if (filter.Length > 0 && !hairId.ToString().Contains(filter) && !hairId.ToString("D4").Contains(filter))
                    continue;

                bool self = hairId == hair.Id;
                if (self) ImGui.PushStyleColor(ImGuiCol.Text, Theme.Accent);
                if (ImGui.Selectable($"Hair {hairId}  \u2192  skeleton {skeleton:D4}{(self ? "  (this one)" : "")}"))
                {
                    SetSkeleton(item, race, skeleton, vanilla);
                    ImGui.CloseCurrentPopup();
                }
                if (self) ImGui.PopStyleColor();
                Lu.Tooltip($"Uses the skeleton of hair {hairId}. A generated dummy model uses its bones too.");
            }
        }
        ImGui.EndChild();

        if (entries.Count == 0)
            Lu.HintWrapped("No hairstyle for this race has a skeleton entry to copy.");
        ImGui.EndPopup();
    }

    /// <summary>The right-hand column: whether this value is written, and whether the game can load it.</summary>
    private void DrawEstStatus(PortItem item, RaceGender race, FeatureSubject hair, ushort skeleton, ushort? vanilla, bool overridden)
    {
        var gameData = _host.GameData;
        if (skeleton == 0)
        {
            ImGui.TextColored(Theme.Faint, "no skeleton");
            return;
        }

        if (!gameData.HasHairSkeleton(race, skeleton) && !item.Meta.ShipsHairSkeleton(race, skeleton))
        {
            ImGui.TextColored(Theme.Warn, $"this race has no skeleton h{skeleton:D4}");
            Lu.Tooltip($"chara/human/c{race.RaceCode}/skeleton/hair/h{skeleton:D4}/ does not exist, so the game cannot load it.");
            return;
        }

        var source = gameData.HairUsingSkeleton(race, skeleton);
        var from = source != null && source != hair.Id ? $" (same as hair {source})" : string.Empty;

        // Every race set up here gets an Est manipulation; the accent only marks the ones whose
        // value differs from what the game ships.
        bool differs = vanilla != skeleton;
        ImGui.TextColored(differs ? Theme.Accent : Theme.Muted,
            differs ? $"entry written{from}" : $"entry written, as the game has it{from}");
        Lu.Tooltip(source != null && source != hair.Id
            ? $"Saved as an EST entry. The generated dummy model uses hair {source}'s skeleton."
            : "Saved as an EST entry that sets this hair's skeleton.");
    }

    private static void Heading(string name, string what, string state)
    {
        ImGui.TextColored(Theme.Accent, name);
        ImGui.SameLine();
        ImGui.TextColored(Theme.Muted, what);
        ImGui.SameLine();
        Lu.AlignRight(ImGui.CalcTextSize(state).X);
        ImGui.TextColored(Theme.Faint, state);
    }
}
