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

    public void Draw(PortItem item)
    {
        Lu.SectionHeader("Metadata");
        Lu.Tooltip("Saved to meta.json as Penumbra overrides for the game's defaults.");

        if (item.Subject is GearSubject gear)
        {
            DrawEqdp(item, gear);
            ImGui.Spacing();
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
        ulong current = item.Meta.EqpEntry ?? vanilla;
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

        var flags = EqpInfo.Flags(slot);
        int columns = ImGui.GetContentRegionAvail().X > Theme.S(560) ? 3 : 2;
        if (ImGui.BeginTable("##EqpFlags", columns, ImGuiTableFlags.SizingStretchSame))
        {
            foreach (var flag in flags)
            {
                ImGui.TableNextColumn();
                bool on = (current & flag.Bit) != 0;
                bool changed = (vanilla & flag.Bit) != (current & flag.Bit);
                if (changed) ImGui.PushStyleColor(ImGuiCol.Text, Theme.Accent);
                if (ImGui.Checkbox($"{flag.Label}##eqp{flag.Bit}", ref on))
                {
                    ulong next = on ? current | flag.Bit : current & ~flag.Bit;
                    item.Meta.SetEqp(next == vanilla ? null : next);
                    _session.MarkDirty();
                }
                if (changed) ImGui.PopStyleColor();
                Lu.Tooltip(changed ? $"{flag.Help}\n\nChanged from the game's default." : flag.Help);
            }
            ImGui.EndTable();
        }

        ImGui.Spacing();
        using (Lu.Disabled(item.Meta.EqpEntry == null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Reset to vanilla",
                    item.Meta.EqpEntry == null ? "Already matches the game's defaults — nothing is written." : $"Resets: {string.Join(", ", changes)}"))
            {
                item.Meta.SetEqp(null);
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

    // ─────────────────────────────────────────────────────────────────────────
    // EST — which skeleton a hair uses per race
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Filter typed into the "from another hair" picker, shared by the rows (one is open at a time).</summary>
    private string _estFilter = string.Empty;

    private void DrawEst(PortItem item, FeatureSubject hair)
    {
        int set = item.Meta.EstByRace.Count;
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

            // The value shown: this race's override, else its vanilla entry, else the base race's.
            bool overridden = item.Meta.EstByRace.TryGetValue(race.RaceCode, out var stored);
            int value = overridden ? stored : vanilla ?? baseSkeleton ?? 0;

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
        if (vanilla == clamped) item.Meta.EstByRace.Remove(race.RaceCode);
        else                    item.Meta.EstByRace[race.RaceCode] = clamped;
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
