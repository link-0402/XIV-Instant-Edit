using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Build;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Panels;

/// <summary>
/// Build mode's inspector for an item of the modpack: everything about the tile that is selected,
/// including the settings too detailed for an inline row — game paths, variant lists, texture
/// postfixes and placeholder sizes, and what the vanilla game ships.
/// </summary>
internal sealed class ModelInspector
{
    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly TextureSlotEditor _textures;
    private readonly PortEditor _tree;
    private readonly ItemMetaPanel _meta;

    private int _presetIndex;

    // Game-data facts per subject, read once: dye variant count, vanilla material names.
    private readonly Dictionary<uint, int> _dyeVariants = new();
    private readonly Dictionary<uint, IReadOnlyList<string>> _vanillaMaterials = new();

    public ModelInspector(StudioHost host, PortSession session, TextureSlotEditor textures, PortEditor tree)
    {
        _host   = host;
        _session  = session;
        _textures = textures;
        _tree     = tree;
        _meta     = new ItemMetaPanel(host, session);
    }

    /// <summary>Opens a Parts group from a model's part tags; no button where it is null.</summary>
    public Action<PartsGroupView>? OpenParts { get; set; }

    public void Draw()
    {
        if (_session.Selection is not { } sel || _session.FindItem(sel.Item) is not { } item)
        {
            Lu.Hint(_session.Items.Count == 0 ? "Add gear or a feature from the game first." : "Pick a node to see it here.");
            return;
        }

        // Picked in an option's view: the option's own metadata is edited there; a part from underneath is only shown.
        var access = _session.Access;
        if (access != null && sel.Kind == TargetKind.Meta)
        {
            _meta.Draw(item, access);
            return;
        }
        if (access is { OwnFile: { } file })
        {
            // The option's own file for the slot: the slot itself stays the one underneath.
            ImGui.TextColored(Theme.Muted, "Only in " + _session.Label(access.Viewed));
            Lu.LabeledValue("File", Path.GetFileName(file), file);
            using (Lu.Disabled(ReadOnlyUi.Active))
            {
                if (Lu.IconTextButton(FontAwesomeIcon.FolderOpen, "Choose file", "Picks another file for this option."))
                    BrowseIn(item, sel, access.Viewed);
                ImGui.SameLine();
                if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Use the one underneath", "Takes out this option's own file."))
                    _session.UseUnderneath(sel, access.Viewed);
            }
            ImGui.Separator();
            using (ReadOnlyUi.Begin())
            using (Lu.Disabled(true))
                DrawSelected(item, sel);
            return;
        }
        if (access is { ReadOnly: true })
        {
            DrawFrom(item, sel, access);
            using (ReadOnlyUi.Begin())
            using (Lu.Disabled(true))
                DrawSelected(item, sel);
            return;
        }
        DrawSelected(item, sel);
    }

    /// <summary>
    /// Above a part an option's view shows from underneath: where it comes from, and "Change in this option": a material
    /// is copied now, a model or a texture takes a file picked for the option.
    /// </summary>
    private void DrawFrom(PortItem item, Target sel, PlaceAccess access)
    {
        ImGui.TextColored(Theme.Muted, "From " + access.FromLabel);
        if (access.FromFile is { } fromFile)
            Lu.LabeledValue("File", Path.GetFileName(fromFile), fromFile);   // that option's own file, not the slot's below
        bool copied = sel.Kind == TargetKind.Material;
        var why = access.WhyNot;
        var help = copied ? $"Gives {_session.Label(access.Viewed)} its own copy." : $"Picks a file for {_session.Label(access.Viewed)}.";
        using (Lu.Disabled(ReadOnlyUi.Active))
            if (Lu.IconTextButton(FontAwesomeIcon.Copy, "Change in this option", why ?? help, enabled: why == null))
            {
                if (copied)
                    _session.ChangeIn(sel, access.Viewed);
                else
                    BrowseIn(item, sel, access.Viewed);
            }
        ImGui.Separator();
    }

    /// <summary>Picks the file option <paramref name="place"/> has for the model or texture slot <paramref name="sel"/> names.</summary>
    private void BrowseIn(PortItem item, Target sel, string place)
    {
        if (sel.Kind == TargetKind.Model && sel.Index >= 0 && sel.Index < item.Models.Count)
            _tree.BrowseModelIn(item, item.Models[sel.Index], place);
        else if (sel.Kind == TargetKind.Texture && sel.Index >= 0 && sel.Index < item.Materials.Count
                 && sel.SubIndex >= 0 && sel.SubIndex < item.Materials[sel.Index].Textures.Count)
            _tree.BrowseTextureIn(item, item.Materials[sel.Index], item.Materials[sel.Index].Textures[sel.SubIndex], place);
    }

    private void DrawSelected(PortItem item, Target sel)
    {
        switch (sel.Kind)
        {
            case TargetKind.Model when sel.Index >= 0 && sel.Index < item.Models.Count:
                DrawModel(item, sel.Index);
                break;
            case TargetKind.Material when sel.Index >= 0 && sel.Index < item.Materials.Count:
                DrawMaterial(item, sel.Index);
                break;
            case TargetKind.Texture when sel.Index >= 0 && sel.Index < item.Materials.Count
                                      && sel.SubIndex >= 0 && sel.SubIndex < item.Materials[sel.Index].Textures.Count:
                DrawTexture(item, sel.Index, sel.SubIndex);
                break;
            case TargetKind.Meta:
                // The item's Metadata node: EQDP, EQP and EST, as under the tiles before.
                using (Lu.Disabled(ReadOnlyUi.Active))
                    _meta.Draw(item);
                break;
            case TargetKind.Effect when item.Meta.Effect is { } effect:
                DrawEffect(item, effect);
                break;
            default:
                DrawItem(item);
                break;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Effect
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The effect an item's set-up gives it: where it comes from, where it is written, and the ways to change or remove it.</summary>
    private void DrawEffect(PortItem item, ItemEffectSetup effect)
    {
        Lu.SectionHeader(effect.DisplayName);
        var number = _session.EffectNumber(item);
        if (effect.File.Length > 0)
            Lu.LabeledValue("File", effect.File);
        else
            Lu.LabeledValue("Game effect", effect.GamePath);
        if (effect.Files.Count > 0)
            Lu.LabeledValue("Other files", effect.Files.Count.ToString(), "Textures and sounds the effect needs. They are copied with it.");
        if (number is { Number: > 0 })
            Lu.LabeledValue("Game path", number.GamePath, "Where the effect is written in the mod.");
        Lu.LabeledValue("Written with", "The item's IMC entry");

        if ((number?.Problem ?? _session.EffectRefusal(item)) is { } problem)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Warn);
            ImGui.TextWrapped(problem);
            ImGui.PopStyleColor();
        }

        ImGui.Spacing();
        using (Lu.Disabled(ReadOnlyUi.Active))
        {
            // A place that takes no effect greys Browse, as the node menu greys Choose effect, and says why.
            var refusal = _session.EffectRefusal(item);
            if (Lu.IconTextButton(FontAwesomeIcon.FolderOpen, "Browse", refusal ?? "Choose another effect.", enabled: refusal == null))
                ImGui.OpenPopup(PortEditor.EffectPopup);
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove effect", null))
                _session.RemoveEffect(item);
            ImGui.PopStyleColor();
        }
        _tree.DrawEffectPopup(item);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Item
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawItem(PortItem item)
    {
        var subject = item.Subject;
        Lu.SectionHeader(subject.DisplayName);

        if (subject is GearSubject gear)
        {
            Lu.LabeledValue("Slot", SlotInfo.DisplayLabelMap[gear.Item.Slot]);
            Lu.LabeledValue("Model", gear.Item.ModelIdDisplay, "Model set ID and variant.");
        }
        else if (subject is FeatureSubject feature)
        {
            if (feature.Kind == SubjectKind.Body && !_session.ForMod)
                DrawBodyRace(item, feature);
            else
                Lu.LabeledValue("Race", feature.Race.DisplayName);
            Lu.LabeledValue("ID", feature.IdDisplay);
        }
        else if (subject is WeaponSubject weapon)
        {
            Lu.LabeledValue("Class", weapon.Model.Category.Length > 0 ? weapon.Model.Category : "Weapon");
            Lu.LabeledValue("Model", $"{weapon.IdDisplay}-{weapon.Model.Variant}{(weapon.Model.OffHand ? ", off hand" : "")}", "Weapon ID, body and variant.");
        }
        else if (subject is CreatureSubject creature)
        {
            Lu.LabeledValue("Model", $"{creature.IdDisplay}-{creature.Model.Variant}", "Model ID, body and variant.");
        }
        Lu.LabeledValue("Materials", subject.MaterialFolder(subject.BaseRace), "Every .mtrl file for this item goes here.");
        Lu.LabeledValue("Textures", subject.TextureFolder);
        PackPlaceUi.Row(_session, "##itemplace", item.Meta.Option ?? PackPlace.Default, null, p => _session.SetPlace(item, p ?? PackPlace.Default),
            "Where the item goes in the mod.", p => _session.WhyNotPlace(item, p ?? PackPlace.Default));

        ImGui.Spacing();
        Lu.Label("Setup");
        ImGui.TextUnformatted($"{item.Models.Count} {(subject.HasRaces ? "race model(s)" : "model(s)")}, {item.Materials.Count} material(s), {item.Materials.Sum(m => m.Textures.Count)} texture(s)");

        ImGui.Spacing();
        // An open mod's item is removed with its tile on the left, which takes its files out of the mod.
        if (!_session.ForMod)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove from modpack", "Its setup is kept if you add it again."))
                _tree.AskRemoveItem(item);
            ImGui.PopStyleColor();
        }
        if (_session.CopiedMaterial is { } copied)
        {
            if (!_session.ForMod)
                ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Paste, "Paste material", $"Paste \"{copied.Name}\" onto this model."))
                _tree.RequestPaste(item, -1);
        }

        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("In the game");
        Lu.Tooltip("What the vanilla game already includes.");

        if (subject is GearSubject or WeaponSubject or CreatureSubject { UsesImc: true })
        {
            if (!_dyeVariants.TryGetValue(item.Key, out var dyes))
                _dyeVariants[item.Key] = dyes = (subject switch
                {
                    GearSubject g     => _host.GameData.GetImcOverridesForcingV1(g.Item.Slot, g.Item.ModelId),
                    WeaponSubject w   => _host.GameData.GetWeaponImcOverridesForcingV1(w.Model),
                    _                 => _host.GameData.GetCreatureImcOverridesForcingV1(((CreatureSubject)subject).Model),
                })?.Count ?? 0;
            Lu.Label(subject is CreatureSubject ? "Variants" : "Dye variants");
            ImGui.TextUnformatted(dyes > 0 ? dyes.ToString() : "—");
            Lu.Tooltip("Each variant will use your material.");
        }

        DrawVanillaMaterials(item);

        // Single-race features only ever apply to their own race, so the table only helps gear and hair.
        if (!subject.MultiRace)
            return;

        ImGui.Spacing();
        var nativeRaces = _host.GameData.GetNativeRaces(subject);
        ImGui.TextColored(Theme.Muted, subject is GearSubject ? "Races with their own model" : $"Races that have {subject.KindLabel.ToLowerInvariant()} {((FeatureSubject)subject).Id}");
        Lu.Tooltip(subject is GearSubject
            ? "Races not listed use another race's model.\n\nUntick a race to turn off its own model."
            : "A race without this ID may not load the file.");

        if (ImGui.BeginTable("##NativeRaces", 2, ImGuiTableFlags.SizingStretchSame))
        {
            foreach (var rg in RaceInfo.AllRaces)
            {
                ImGui.TableNextColumn();
                bool native = nativeRaces.Contains(rg);
                if (native && subject is GearSubject)
                    DrawVanillaModelTick(item, rg, nativeRaces);
                else
                {
                    Lu.Icon(native ? FontAwesomeIcon.Check : FontAwesomeIcon.Minus, native ? Theme.Good : Theme.Faint);
                    ImGui.SameLine();
                    ImGui.TextColored(native ? Theme.Muted : Theme.Faint, rg.DisplayName);
                }
            }
            ImGui.EndTable();
        }
    }

    /// <summary>
    /// A race with its own vanilla model of this gear: ticked keeps it, unticked switches it off so
    /// the race falls back to another race's model. A race the port writes a model for is fixed.
    /// </summary>
    private void DrawVanillaModelTick(PortItem item, RaceGender rg, HashSet<RaceGender> nativeRaces)
    {
        bool writes = item.Models.Exists(m => m.RaceGender == rg);
        bool on = !VanillaModels.IsOff(item, rg);
        using (Lu.Disabled(!VanillaModels.CanTurnOff(item, rg)))
        {
            // The click changes on, so the pop follows what was pushed.
            bool marked = !on;
            if (marked) ImGui.PushStyleColor(ImGuiCol.Text, Theme.Accent);
            if (Lu.Checkbox($"{rg.DisplayName}##vanilla{rg.RaceCode}", ref on))
                _session.SetVanillaModel(item, rg, on);
            if (marked) ImGui.PopStyleColor();
        }
        Lu.Tooltip(writes
            ? "This mod includes a model for this race."
            : rg.RaceCode == "0101"
                ? "Every other race uses this one, so it keeps its model."
                : on
                    ? $"Uses its own vanilla model. Untick to use {VanillaModels.FallbackRace(item, rg, nativeRaces).DisplayName}'s."
                    : $"Uses {VanillaModels.FallbackRace(item, rg, nativeRaces).DisplayName}'s model. Adds an EQDP override.");
    }

    /// <summary>
    /// The material names the vanilla model references — what a feature port's model must use,
    /// and what "Match vanilla" sets up.
    /// </summary>
    private void DrawVanillaMaterials(PortItem item)
    {
        var subject = item.Subject;
        if (subject.BaseRace is not { } race)
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Magic, "Match vanilla materials",
                    "Replace this item's materials with those from the vanilla model."))
                _tree.AskMatchVanilla(item);
            return;
        }

        if (!_vanillaMaterials.TryGetValue(item.Key, out var names))
            _vanillaMaterials[item.Key] = names = _host.GameData.GetVanillaMaterialNames(subject, race);

        ImGui.Spacing();
        ImGui.TextColored(Theme.Muted, "Vanilla materials");
        Lu.Tooltip("The vanilla model's material names. Your mesh parts should use the same names.");
        if (names.Count == 0)
        {
            ImGui.TextColored(Theme.Warn, "No vanilla model found.");
            return;
        }

        foreach (var name in names)
        {
            ImGui.Bullet();
            ImGui.TextUnformatted(name.TrimStart('/'));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Click to copy.");
            if (ImGui.IsItemClicked()) ImGui.SetClipboardText(name);
        }

        ImGui.Spacing();
        if (Lu.IconTextButton(FontAwesomeIcon.Magic, "Match vanilla materials",
                "Replace this item's materials with these, including their shaders and texture slots."))
            _tree.AskMatchVanilla(item);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Race model
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawModel(PortItem item, int index)
    {
        var subject = item.Subject;
        var model = item.Models[index];
        Lu.SectionHeader(subject.HasRaces ? $"{subject.DisplayName} · {model.RaceGender.DisplayName}" : $"{subject.DisplayName} · model");

        Lu.LabeledValue("Game path", subject.ModelGamePath(model.RaceGender), "Where this model is placed in the mod.");

        bool native = _host.GameData.GetNativeRaces(subject).Contains(model.RaceGender);
        Lu.Label("Vanilla model");
        if (native)
            ImGui.TextColored(Theme.Muted, "yes — replaced directly");
        else if (subject is GearSubject)
            ImGui.TextColored(Theme.Accent, "no — EQDP override added");
        else
            ImGui.TextColored(Theme.Warn, "no — the game may not load this");
        if (!model.UseVariants || model.UseDummy)
            PackPlaceUi.Row(_session, "##modelplace", model.Option, $"With the item ({_session.Label(_session.PlaceOf(item))})", p => _session.SetPlace(model, p),
                "Where this race's model goes in the mod.", p => _session.WhyNotPlace(model, p));

        ImGui.Spacing();
        Lu.Label("Source", "Where this race's .mdl comes from.");
        var mode = model.UseDummy ? 2 : model.UseVariants ? 1 : 0;
        for (int m = 0; m < 3; m++)
        {
            if (m > 0) ImGui.SameLine();
            if (ImGui.RadioButton(m switch { 0 => "File##modelmode", 1 => "Variants##modelmode", _ => "Dummy##modelmode" }, mode == m))
            {
                model.UseVariants = m == 1;
                model.UseDummy    = m == 2;
                mode = m;
                _session.MarkDirty();
            }
            Lu.Tooltip(m switch
            {
                0 => "One .mdl file, copied in as the default.",
                1 => "Several .mdl files: each becomes an option named after the file.",
                _ => "Builds an empty model from the vanilla skeleton as a starting point.",
            });
        }

        var drop = _tree.ModelDropRule(item, model);
        if (mode == 2)
            DrawDummySource(item, model);
        else if (mode == 1)
            DrawModelVariants(item, model, drop);
        else
            DrawFileSource(item, model, drop);
        if (mode != 2 && subject is GearSubject gear)
            DrawPartTags(model, gear);

        if (!subject.MultiRace || PortSession.IsBaseRace(item, model.RaceGender))
            return;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove race", "Removes this race from the mod without deleting your file."))
            _session.RemoveModel(item, index);
        ImGui.PopStyleColor();
    }

    /// <summary>
    /// The part tags of a gear model's files: those of its slot make the Parts group, which opens from here where the
    /// window can; another slot's are named with the tag they need here.
    /// </summary>
    private void DrawPartTags(RaceModelEntry model, GearSubject gear)
    {
        var paths = (model.UseVariants ? model.VariantPaths : [model.SourcePath]).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count == 0)
            return;
        var slot = gear.Item.Slot;
        var tags = PartsGroupViews.TagsOf(slot, paths.SelectMany(p => _host.ModelFiles.Read(p).Attributes));
        var prefix = SlotInfo.VariantAttributePrefix(slot);

        ImGui.Spacing();
        Lu.Label("Parts");
        if (tags.Letters.Count > 0)
        {
            ImGui.TextWrapped($"{tags.Letters.Count} part tag(s): {string.Join(", ", tags.Letters.Select(l => $"{prefix}{l}"))}");
            if (OpenParts is { } open && _session.FindPartsGroup(PartToggleGroups.IdFor(slot, gear.Item.ModelId)) is { } view
                && Lu.IconTextButton(FontAwesomeIcon.CheckSquare, $"Open {view.Name}"))
                open(view);
        }
        else
        {
            ImGui.TextUnformatted("No part tags on this model.");
            ImGui.TextColored(Theme.Muted, $"Tag mesh parts {prefix}a to {prefix}j in Blender.");
        }
        foreach (var (tag, renamed) in tags.OtherSlot)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Warn);
            ImGui.TextWrapped($"{tag} is another slot's tag. Use {renamed} here.");
            ImGui.PopStyleColor();
        }
    }

    /// <summary>File mode: one .mdl copied into the mod, with its mesh parts pointed at this item's materials.</summary>
    private void DrawFileSource(PortItem item, RaceModelEntry model, FileDropRule drop)
    {
        Lu.Label("File");
        string src = model.SourcePath;
        if (LocalWidgets.PathPicker("ModelSrc", ref src, "path to a .mdl file", PathKind.File, "Model files{.mdl}",
                picked =>
                {
                    model.SourcePath = picked;
                    model.IsVanillaDummy = false;
                    _session.MarkDirty();
                    if (!model.IsOptionCopy)   // an option's copy changes only its file
                        _tree.FitNewModel(item, new[] { picked });
                },
                "Local .mdl copied into the mod at the game path above.", drop: drop))
        {
            model.SourcePath = src;
            model.IsVanillaDummy = false;
            _session.MarkDirty();
        }

        if (model.IsVanillaDummy)
        {
            Lu.Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Warn);
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Warn);
            ImGui.TextWrapped("An empty dummy exported earlier. Model it in Blender before releasing.");
            ImGui.PopStyleColor();
        }

        if (string.IsNullOrWhiteSpace(model.SourcePath))
            return;

        ImGui.Spacing();
        DrawMaterialWiring(item, model, model.SourcePath, -1, "file");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Material wiring
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The material slots of one .mdl and which of the item's materials each is switched to. A model
    /// made anywhere else references the names it was exported with, so without this the .mtrl files
    /// the build writes would sit in the mod unused.
    /// </summary>
    private void DrawMaterialWiring(PortItem item, RaceModelEntry model, string path, int variant, string id)
    {
        var stored = model.LinksOf(variant);
        var facts = _host.ModelFiles.Read(path);
        Lu.Label("Meshes in this file", "One row per mesh, numbered as in Penumbra and Blender. Meshes sharing a material can be given different ones.");

        if (!facts.Ok)
        {
            ImGui.TextColored(Theme.Warn, facts.Error);
            Lu.Tooltip("Its materials cannot be read, so the file is copied unchanged.");
            return;
        }

        if (facts.Materials.Count == 0)
        {
            Lu.Hint("This file has no meshes.");
            return;
        }

        var written = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials,
            _host.GameData.MaterialRaceFor(item.Subject, model.RaceGender));
        // Materials of the pack's other items, listed after this item's own: the build writes a copy
        // of the one picked for this item, sharing the original's textures.
        var sharable = _session.SharableMaterials(item);
        if (written.Count == 0 && sharable.Count == 0)
            Lu.HintWrapped("No materials yet. Add some to assign them here.");

        int sharedParts = 0;
        ImGui.PushID(id);
        if (ImGui.BeginTable("##wiring", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
        {
            ImGui.TableSetupColumn("In the file", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Uses",        ImGuiTableColumnFlags.WidthStretch, 1.4f);
            ImGui.TableHeadersRow();

            for (int slot = 0; slot < facts.Materials.Count; slot++)
            {
                var referenced = facts.Materials[slot];
                int link = ModelMaterialLinks.Stored(stored, slot);
                int resolved = ModelMaterialLinks.Resolve(link, slot, facts.Materials, written);

                ImGui.TableNextRow();
                ImGui.PushID(slot);

                // A part set to another item's material: which one, and whether it is still in the pack.
                var sharedLink = link == ModelMaterialLinks.Shared ? model.SharedLink(variant, slot) : null;
                int sharedChoice = sharedLink == null ? -1
                    : sharable.FindIndex(s => s.Item.Key == sharedLink.Item && s.Material.Id == sharedLink.Material);
                bool sharedGone = link == ModelMaterialLinks.Shared && sharedChoice < 0;
                if (sharedChoice >= 0)
                    sharedParts++;

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                // As the checklist: Keep picked, a shared body material or the wearer's skin is meant to keep its own.
                bool onPurpose = link != ModelMaterialLinks.Shared && ModelMaterialLinks.LeftOnPurpose(link, referenced);
                bool bodyMaterial = ModelMaterialLinks.IsSharedFeature(referenced);
                bool kept = resolved < 0 && sharedChoice < 0 && !onPurpose;
                bool warn = kept && (written.Count > 0 || sharedGone);
                ImGui.TextColored(Theme.Faint, $"{slot}");
                ImGui.SameLine();
                ImGui.TextColored(warn ? Theme.Warn : Theme.Muted, Short(referenced));
                Lu.Tooltip($"Mesh {slot} references {referenced}."
                         + (warn ? "\n\nLeft as it is, so this mod does not supply its material."
                          : bodyMaterial && resolved < 0 && sharedChoice < 0 ? "\n\nA shared body material (skin, bibo, piercings): left alone on purpose."
                          : string.Empty));

                // The options read as what happens, so "Automatic" says which material it lands on.
                int auto = ModelMaterialLinks.Resolve(ModelMaterialLinks.Auto, slot, facts.Materials, written);
                int count = 2 + written.Count + sharable.Count;
                string Option(int i) => i switch
                {
                    0 => auto >= 0 ? $"Automatic \u2192 {Short(written[auto])}" : "Automatic \u2014 keep",
                    1 => "Keep original",
                    _ when i - 2 < written.Count => Short(written[i - 2]),
                    _ => SharedName(item, sharable[i - 2 - written.Count]),
                };

                int choice = link == ModelMaterialLinks.Auto ? 0
                           : link == ModelMaterialLinks.Shared ? (sharedChoice >= 0 ? 2 + written.Count + sharedChoice : -1)
                           : link == ModelMaterialLinks.Keep || link >= written.Count ? 1
                           : link + 2;

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1);
                int picked = choice;
                if (ImGui.BeginCombo("##uses", choice >= 0 ? Option(choice) : "Missing \u2014 keeps the file's own", ImGuiComboFlags.HeightLarge))
                {
                    for (int i = 0; i < 2 + written.Count; i++)
                        if (ImGui.Selectable($"{Option(i)}##o{i}", i == choice))
                            picked = i;

                    // Other items' materials after a separator, each with the item it comes from.
                    if (sharable.Count > 0)
                    {
                        ImGui.Separator();
                        for (int s = 0; s < sharable.Count; s++)
                        {
                            int i = 2 + written.Count + s;
                            if (ImGui.Selectable($"{Option(i)}##o{i}", i == choice))
                                picked = i;
                        }
                    }
                    ImGui.EndCombo();
                }
                else
                {
                    LinkUi.ComboWheel.Scroll(ref picked, count);
                }

                if (picked != choice && picked >= 0)
                {
                    if (picked == 0)
                        model.SetLink(variant, slot, ModelMaterialLinks.Auto);
                    else if (picked == 1)
                        model.SetLink(variant, slot, ModelMaterialLinks.Keep);
                    else if (picked - 2 < written.Count)
                        model.SetLink(variant, slot, picked - 2);
                    else
                    {
                        var (other, material) = sharable[picked - 2 - written.Count];
                        model.SetSharedLink(variant, slot, other.Key, material.Id);
                    }
                    _session.MarkDirty();
                }
                Lu.Tooltip(sharedChoice >= 0
                    ? $"Copies {sharable[sharedChoice].Material.Name} from {sharable[sharedChoice].Item.Subject.DisplayName} for " +
                      "this item, sharing its textures and settings."
                    : sharedGone
                    ? "Its material belongs to an item no longer in the modpack, so the original name is kept."
                    : resolved >= 0
                    ? $"This mesh part will use {written[resolved]}."
                    : "This mesh part keeps the file's original material name.");

                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        ImGui.PopID();

        var plan = ModelMaterialLinks.Plan(facts.Materials, stored, written);
        int changes = ModelMaterialLinks.CountChanges(facts.Materials, plan) + sharedParts;
        ImGui.TextColored(changes > 0 ? Theme.Muted : Theme.Faint,
            changes > 0
                ? $"{changes} of {facts.Materials.Count} mesh(es) reassigned on build"
                : "The file is copied with its own material names");
        Lu.Tooltip("Your original file is never changed; only the copy in the mod is updated.");
    }

    /// <summary>Another item's material as the wiring lists it: the name its copy for <paramref name="item"/> starts from, and that item.</summary>
    private static string SharedName(PortItem item, (PortItem Item, MaterialSetup Material) shared)
        => $"{MaterialCopy.RetargetName(shared.Material.Name, shared.Item.Subject, item.Subject)}  ({shared.Item.Subject.DisplayName})";

    /// <summary>A material reference as the rows show it: no leading slash, no extension.</summary>
    private static string Short(string reference)
    {
        var name = reference.TrimStart('/');
        return name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
    }

    /// <summary>Dummy mode: the model is generated when the mod is built, from the configured materials.</summary>
    private void DrawDummySource(PortItem item, RaceModelEntry model)
    {
        Lu.Label("Generated");
        if (item.Materials.Count == 0)
        {
            ImGui.TextColored(Theme.Bad, "add a material first; each becomes a mesh part");
        }
        else
        {
            ImGui.TextColored(Theme.Muted, $"vanilla skeleton, {item.Materials.Count} empty mesh part(s)");
            Lu.Tooltip(string.Join("\n", item.Materials.Select((mat, i) => $"part {i + 1}: {mat.Name}.mtrl")));
        }

        // For hair, the bones come from whichever vanilla hair the mod's skeleton entry points at,
        // so the generated model already fits the skeleton the game will load.
        var (basePath, fromHair) = _session.DummyBase(item, model.RaceGender);
        Lu.Label("Skeleton");
        if (fromHair != null)
        {
            ImGui.TextColored(Theme.Accent, $"from hair {fromHair}");
            Lu.Tooltip($"This race's skeleton entry uses hair {fromHair}, so the generated model uses that hair's bones.\n\n{basePath}");
        }
        else
        {
            ImGui.TextColored(Theme.Muted, "this model's own");
            Lu.Tooltip(basePath);
        }

        ImGui.Spacing();
        Lu.HintWrapped("This model is generated on build. Export a copy to model it in Blender, then switch this race to File.");
        ImGui.Spacing();
        using (Lu.Disabled(item.Materials.Count == 0))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.FileExport, "Export a copy",
                    item.Materials.Count == 0 ? "Add a material first." : "Saves the generated model to a temporary folder and copies its path."))
                _session.ExportDummyModel(item, model);
        }
    }

    /// <summary>
    /// The variant-mode file list: one expandable row per .mdl, each with its own material wiring —
    /// every variant starts on the same automatic match and can then differ — plus add-files (which
    /// also takes drops).
    /// </summary>
    private void DrawModelVariants(PortItem item, RaceModelEntry model, FileDropRule drop)
    {
        if (model.VariantPaths.Count == 0)
            Lu.Hint("No files yet. Add or drop at least two; each becomes an option.");
        else
            PackPlaceUi.VariantGroupRow(_session, "##modelvariantgroup", _session.VariantGroupOf(model), g => _session.SetVariantGroup(model, g));

        int remove = -1;
        var names = _session.VariantNames(model, model.VariantPaths);
        for (int i = 0; i < model.VariantPaths.Count; i++)
        {
            var path = model.VariantPaths[i];
            ImGui.PushID(i);
            if (Lu.IconButton("Remove", FontAwesomeIcon.Trash, "Remove this file", danger: true))
                remove = i;
            ImGui.SameLine();
            if (Lu.IconButton("Replace", FontAwesomeIcon.FolderOpen, "Replace this file"))
                LocalWidgets.PickFile("Model files{.mdl}", picked =>
                {
                    if (_session.ReplaceVariant(model, path, picked))
                        _tree.FitNewModel(item, new[] { picked });
                }, path);
            ImGui.SameLine();
            bool leftOut = _session.IsLeftOut(model, path);
            if (leftOut)
            {
                if (Lu.IconButton("Restore", FontAwesomeIcon.Undo, "Left out of the mod. Click to add its option again."))
                    _session.BringBack(model, path);
                ImGui.SameLine();
            }
            ImGui.PushStyleColor(ImGuiCol.Text, !File.Exists(path) ? Theme.Bad : leftOut ? Theme.Faint : Theme.Muted);
            bool open = ImGui.TreeNodeEx($"{names[i]}##variant", ImGuiTreeNodeFlags.SpanAvailWidth);
            ImGui.PopStyleColor();
            Lu.Tooltip($"{path}\n\nOpen to choose which materials this variant's mesh parts use.");

            if (open)
            {
                DrawMaterialWiring(item, model, path, i, "variant");
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
        if (remove >= 0)
        {
            model.RemoveVariant(remove);
            _session.MarkDirty();
        }

        ImGui.Spacing();
        var startFrom = model.VariantPaths.Count > 0 ? model.VariantPaths[^1] : model.SourcePath;
        LocalWidgets.PickMultipleFiles("AddModelVariants", "Add files", "Model files{.mdl}", picked =>
        {
            _session.AddVariants(model, picked);
            _tree.FitNewModel(item, picked);
        }, startFrom);
        Lu.Tooltip("You can also drop .mdl files or a folder onto this button.");
        if (FileDrop.Target(drop.Reject, out var dropped))
            drop.OnDrop(dropped);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Material
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawMaterial(PortItem item, int index)
    {
        var subject = item.Subject;
        var mat = item.Materials[index];
        Lu.SectionHeader(string.IsNullOrWhiteSpace(mat.Name) ? "(unnamed material)" : mat.Name);
        Lu.Tooltip($"Mesh slot {index + 1} of {subject.DisplayName}.");

        string name = mat.Name;
        if (Lu.LabeledInput("Name", "##MatName", ref name, 128, subject.DefaultMaterialName(index + 1, _session.NamingRace(item)),
                "The .mtrl name. It also prefixes the material's texture names."))
        {
            mat.Name = name;
            _session.MarkDirty();
        }

        // A material read from the mod has a file of its own there, which stays.
        if (mat.FromMod.Length == 0 || mat.Provided)
        {
            Lu.Label("Provided", "Another mod or the game has this material, so only its textures are written.");
            bool provided = mat.Provided;
            if (Lu.Checkbox("##MatProvided", ref provided))
            {
                mat.Provided = provided;
                if (provided)
                {
                    MaterialFile.Clear(mat);
                    foreach (var slot in mat.Textures)
                        DyeableSetup.Disable(slot);
                }
                _session.MarkDirty();
            }
        }

        if (!mat.Provided)
        {
            Lu.Label("File", "A .mtrl file that replaces this material.");
            string file = mat.SourcePath;
            if (LocalWidgets.PathPicker("MaterialSrc", ref file, "path to a .mtrl file", PathKind.File, "Material files{.mtrl}",
                    picked => _session.SetMaterialFile(mat, picked), drop: _tree.MaterialDropRule(item, mat)))
            {
                // A typed path counts once it names a file.
                if (file.Length == 0)
                {
                    MaterialFile.Clear(mat);
                    _session.MarkDirty();
                }
                else if (MaterialFile.IsMaterial(file) && System.IO.File.Exists(file))
                {
                    _session.SetMaterialFile(mat, file);
                }
            }
        }

        int shaderIdx = (int)mat.ShaderType;
        if (Lu.LabeledCombo("Shader", "##MatShader", ref shaderIdx, ShaderInfo.Labels,
                $"Shader pack: {ShaderInfo.ShaderPackName(mat.ShaderType)}"))
        {
            mat.ShaderType = (ShaderType)shaderIdx;
            mat.SourcePath = string.Empty;   // its file has its own shader
            DyeableSetup.FollowShader(mat);
            _session.MarkDirty();
        }

        if (!mat.Provided && (GameNormal.ReadsBlueAsOpacity(mat.ShaderType) || mat.Translucent))
        {
            Lu.Label("Translucent", "Blends see-through parts by opacity instead of cutting them off at 50%.");
            bool translucent = mat.Translucent;
            if (Lu.Checkbox("##MatTranslucent", ref translucent))
            {
                mat.Translucent = translucent;
                _session.MarkDirty();
            }
        }

        if (!mat.Provided && (GameNormal.ReadsBlueAsOpacity(mat.ShaderType) || mat.ShowBackfaces))
        {
            Lu.Label("Backfaces", "Draws faces seen from behind.");
            bool backfaces = mat.ShowBackfaces;
            if (Lu.Checkbox("##MatBackfaces", ref backfaces))
            {
                mat.ShowBackfaces = backfaces;
                _session.MarkDirty();
            }
        }

        if (!mat.Provided)
            DrawMaterialTemplate(item, mat);

        PackPlaceUi.Row(_session, "##materialplace", mat.Option, $"With the item ({_session.Label(_session.PlaceOf(item))})", p => _session.SetPlace(mat, p),
            mat.Provided ? "Where its textures go in the mod." : "Where its .mtrl files and textures go in the mod.", p => _session.WhyNotPlace(mat, p));

        Lu.Label("Mesh slot", "Material slots follow the tree order. Reorder with the buttons below.");
        ImGui.TextUnformatted($"{index + 1}");

        ImGui.Spacing();
        var races = subject.MaterialRaces(item.Models);
        if (races.Count == 1)
        {
            var raceName = subject.MaterialNameFor(mat.Name, races[0]);
            var writtenAs = mat.ModPaths.TryGetValue(races[0]?.RaceCode ?? string.Empty, out var own) ? own : subject.MaterialGamePath(raceName, races[0]);
            if (!mat.Provided)
                Lu.LabeledValue("Written as", writtenAs, "The .mtrl this material produces.");
            Lu.LabeledValue("In the model", $"/{MaterialNaming.SanitizeFileName(raceName)}.mtrl",
                "The material path to set on this mesh part in Blender / TexTools.");
        }
        else
        {
            // Hair ported to several races, or gear with models of both genders: one copy each,
            // and every model references the one its own race resolves to.
            ImGui.TextColored(Theme.Muted, mat.Provided ? "Each model uses its own name:"
                : item.Subject is GearSubject ? "Written once per gender; each model uses its own:"
                : "Written once per race; each race's model uses its own name:");
            if (ImGui.BeginTable("##PerRace", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                foreach (var race in races)
                {
                    var raceName = subject.MaterialNameFor(mat.Name, race);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(Theme.Muted, race?.DisplayName ?? "");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"/{MaterialNaming.SanitizeFileName(raceName)}.mtrl");
                    var path = mat.ModPaths.TryGetValue(race?.RaceCode ?? string.Empty, out var own) ? own : subject.MaterialGamePath(raceName, race);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{path}\n\nClick to copy.");
                    if (ImGui.IsItemClicked()) ImGui.SetClipboardText($"/{MaterialNaming.SanitizeFileName(raceName)}.mtrl");
                }
                ImGui.EndTable();
            }
        }

        ImGui.Spacing();
        Lu.Label("Preset");
        float applyW = Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Redo, "Apply");
        ImGui.SetNextItemWidth(-(applyW + ImGui.GetStyle().ItemSpacing.X));
        Lu.Combo("##ApplyPreset", ref _presetIndex, MaterialPresets.Names);
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Redo, "Apply", "Replaces this material's shader and texture slots with the preset's."))
            _tree.AskPreset(item, index, _presetIndex);

        ImGui.Spacing();
        ImGui.Spacing();
        using (Lu.Disabled(index == 0))
            if (Lu.IconButton("up", FontAwesomeIcon.ArrowUp, "Move up — one mesh slot earlier"))
                _session.MoveMaterial(item, index, -1);
        ImGui.SameLine();
        using (Lu.Disabled(index >= item.Materials.Count - 1))
            if (Lu.IconButton("down", FontAwesomeIcon.ArrowDown, "Move down — one mesh slot later"))
                _session.MoveMaterial(item, index, +1);
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Copy, "Copy", "Copy this material to paste onto this or another model."))
            _session.CopyMaterial(item, index);
        ImGui.SameLine();
        using (Lu.Disabled(_session.CopiedMaterial == null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Paste, "Paste below",
                    _session.CopiedMaterial is { } c ? $"Paste \"{c.Name}\" as the next mesh slot." : "Copy a material first."))
                _tree.RequestPaste(item, index);
        }
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove"))
            _tree.AskRemoveMaterial(item, index);
        ImGui.PopStyleColor();
    }

    private TextureSlot? _pathSlot;
    private string _pathText = string.Empty;

    /// <summary>
    /// The slot's game path, taken when the field is left or Enter is pressed: a half-typed one would be written, or take the
    /// texture the mod has out of it.
    /// </summary>
    private void DrawTexturePath(PortItem item, MaterialSetup mat, TextureSlot tex)
    {
        Lu.Label("Game path", "Where this texture is written. Leave blank for the default.");
        var path = _pathSlot == tex ? _pathText : tex.GamePath;
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##TexGamePath", MaterialCopy.DefaultPath(item.Subject, mat, tex), ref path, 512);
        bool done = ImGui.IsItemDeactivatedAfterEdit();
        if (ImGui.IsItemActive())
        {
            (_pathSlot, _pathText) = (tex, path);
            return;
        }
        if (_pathSlot != tex)
            return;
        _pathSlot = null;
        if (!done)
            return;
        path = path.Trim();
        if (path.Length > 0 && !PortValidator.IsTexturePath(Services.Project.PathNormalizer.GamePath(path)))
        {
            _session.Notify("The game path must end in .tex, like chara/folder/name.tex.", Severity.Warning);
            return;
        }
        tex.GamePath = path;
        _session.MarkDirty();
    }

    /// <summary>The races with a skin of their own for this body; picking one moves the set-up to it.</summary>
    private void DrawBodyRace(PortItem item, FeatureSubject body)
    {
        var races = _host.GameData.GetNativeRaces(body).Where(rg => RaceInfo.SkinOwner(rg) == rg)
            .OrderBy(rg => rg.RaceCode, StringComparer.Ordinal).ToList();
        int picked = races.IndexOf(body.Race);
        if (Lu.LabeledCombo("Race", "##BodyRace", ref picked, races.Select(rg => rg.DisplayName).ToArray(), "Whose skin these textures are for.")
            && picked >= 0 && picked < races.Count)
            _session.ChangeBodyRace(item, races[picked]);
    }

    /// <summary>Where the .mtrl will come from, so a shader with no template is obvious now, not at build time.</summary>
    private void DrawMaterialTemplate(PortItem item, MaterialSetup mat)
    {
        Lu.Label("Template");
        var resolved = _host.MaterialTemplates.Resolve(item, mat);
        if (resolved == null)
        {
            ImGui.TextColored(Theme.Bad, mat.SourcePath.Length > 0 ? "the file is missing or can't be read" : "no bundled preset and no vanilla material to clone");
            return;
        }

        ImGui.PushStyleColor(ImGuiCol.Text, resolved.IsPreset || mat.SourcePath.Length > 0 ? Theme.Muted : Theme.Warn);
        ImGui.TextWrapped(resolved.Source);
        ImGui.PopStyleColor();

        // What building does to the template, so a shader key change or a dropped texture is visible now.
        // A dyeable diffuse is never written, so it adds no diffuse and no Compatibility switch.
        var dyeable = DyeableSetup.DiffuseOf(mat);
        var plan = MaterialTemplates.Plan(resolved, mat, mat.Textures.Where(t => t != dyeable));
        var changes = MaterialFile.CopiedAsIs(mat) ? string.Empty : plan.Describe();
        if (changes.Length == 0)
            return;
        Lu.Label("On build", "How the template is updated for this material's textures on build.");
        ImGui.PushStyleColor(ImGuiCol.Text, plan.NotWired.Any() ? Theme.Warn : Theme.Muted);
        ImGui.TextWrapped(changes);
        ImGui.PopStyleColor();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Texture
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawTexture(PortItem item, int materialIndex, int index)
    {
        var mat = item.Materials[materialIndex];
        var tex = mat.Textures[index];
        Lu.SectionHeader($"{TextureTypeInfo.DisplayName(tex.Type)} · {mat.Name}");

        // Dyeable reads the item's models under the material races the build writes.
        if (_textures.DrawFull(mat, tex, _host.Configuration.ShowThumbnails, gamePath: null,
                dyeable: () => DyeableSetup.SourceFor(item, materialIndex, race => _host.GameData.MaterialRaceFor(item.Subject, race)),
                findMasks: _session.FindPartMasks, holdsSlot: _session.HoldsSlot))
            _session.MarkDirty();

        // A shared slot reads another material's file, and a dyeable diffuse is never written.
        if (!tex.IsShared && !ReferenceEquals(tex, DyeableSetup.DiffuseOf(mat)))
        {
            ImGui.Spacing();
            DrawTexturePath(item, mat, tex);
        }

        // A shared slot writes no file of its own, so it goes nowhere.
        if (!tex.IsShared && tex.UseVariants && !tex.UseWhiteDummy)
        {
            ImGui.Spacing();
            PackPlaceUi.VariantGroupRow(_session, "##texvariantgroup", _session.VariantGroupOf(tex), g => _session.SetVariantGroup(tex, g));
        }
        else if (!tex.IsShared)
        {
            ImGui.Spacing();
            PackPlaceUi.Row(_session, "##texplace", tex.Option, $"With its material ({_session.Label(_session.PlaceOf(item, mat))})", p => _session.SetPlace(tex, p),
                "Where this texture goes in the mod.", p => _session.WhyNotPlace(tex, p));
        }

        ImGui.Spacing();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove texture slot"))
            _session.RemoveTexture(item, materialIndex, index);
        ImGui.PopStyleColor();
    }
}
