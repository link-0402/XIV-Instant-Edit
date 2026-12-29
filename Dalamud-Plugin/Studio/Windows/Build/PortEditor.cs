using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Stash;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// Editing an item of the modpack, shared by Build mode's panes: dropping model files on a race, the
/// menus that add races, materials and texture slots, the material context menu, and the
/// confirmations those actions ask for (drawn at the window root, so any pane can open them).
/// </summary>
internal sealed class PortEditor
{
    private const string ConfirmRemoveItemId     = "Remove from modpack?##StudioConfirmRemoveItem";
    private const string ConfirmRemoveMaterialId = "Remove material?##StudioConfirmRemoveMat";
    private const string ConfirmRemoveRaceId     = "Remove race?##StudioConfirmRemoveRace";
    private const string ConfirmRemoveTextureId  = "Remove texture slot?##StudioConfirmRemoveTex";
    private const string ConfirmRemoveEffectId   = "Remove effect?##StudioConfirmRemoveEffect";
    private const string ConfirmMatchId          = "Match vanilla materials?##StudioConfirmMatch";
    private const string ConfirmFitId            = "Fit to model?##StudioConfirmFit";
    private const string ConfirmPresetId         = "Apply preset?##StudioConfirmPreset";
    private const string ConfirmPasteId          = "Paste material##StudioConfirmPaste";

    private readonly StudioHost _host;
    private readonly PortSession _session;

    private uint _askRemoveItem;
    // Confirmations keep the material itself: an async Fit to model can replace the item's materials under an open modal.
    private (uint Item, MaterialSetup Material)? _askRemoveMaterial;
    private (uint Item, RaceModelEntry Model)? _askRemoveRace;
    private (uint Item, MaterialSetup Material, TextureSlot Slot)? _askRemoveTexture;
    private uint _askRemoveEffect;
    private uint _askMatch;
    private uint _askFit;
    private (uint Item, MaterialSetup Material, int Preset)? _askPreset;
    private (uint Item, MaterialSetup? After)? _askPaste;
    private string? _openPopup;

    /// <summary>Suggested preset per subject, looked up once (tails and ears read their vanilla material).</summary>
    private readonly Dictionary<uint, int> _suggestedPreset = new();

    public PortEditor(StudioHost host, PortSession session)
    {
        _host  = host;
        _session = session;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Drop rules
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The drop rule for a race model: one .mdl sets File mode, several (or a folder) make a variant
    /// group. On a race already set to variants, whatever is dropped is added to its files — the file
    /// stash drags one file at a time.
    /// </summary>
    public FileDropRule ModelDropRule(PortItem item, RaceModelEntry model) => new(FileDrop.RejectForModel, paths =>
    {
        var files = FileDrop.ModelFiles(paths);
        if (model.UseVariants && !model.UseDummy)
        {
            int added = _session.AddVariants(model, files);
            _session.Notify($"{item.Subject.DisplayName} / {model.RaceGender.DisplayName}: added {added} variant file(s) ({model.VariantPaths.Count} total).", Severity.Info);
            FitNewModel(item, files);
            return;
        }
        if (files.Count == 1 && paths.Folders.Count == 0)
        {
            model.SourcePath  = files[0];
            model.UseVariants = false;
            model.UseDummy    = false;
        }
        else
        {
            // A dropped set replaces the list outright, so the old per-variant material
            // choices no longer belong to any file.
            model.VariantPaths = new();
            model.ClearVariantLinks();
            model.UseVariants  = true;
            model.UseDummy     = false;
            _session.AddVariants(model, files);
        }
        model.IsVanillaDummy = false;
        _session.MarkDirty();
        _session.Notify($"{item.Subject.DisplayName} / {model.RaceGender.DisplayName} ← {paths.Describe()}", Severity.Info);
        FitNewModel(item, files);
    });

    /// <summary>
    /// The drop rule for an item's "Race model" add node: model files wait for the race picked in the add-race menu
    /// <paramref name="openRaces"/> opens, and that race then takes them as its own node takes a drop.
    /// </summary>
    public FileDropRule AddRaceDropRule(PortItem item, Action openRaces) => new(
        paths => _session.AddableRaces(item).Count == 0 ? "All supported races have one." : FileDrop.RejectForModel(paths),
        paths =>
        {
            _raceFiles = (item.Key, paths);
            _raceFilesShown = false;
            openRaces();
        });

    /// <summary>The drop rule for an item's effect: one .avfx file, read and refused as the effect menu's file choice is.</summary>
    public FileDropRule EffectDropRule(PortItem item) => new(paths =>
            _session.EffectRefusal(item)
            ?? (_host.ItemEffects == null ? "The effects are not ready yet."
                : paths is { Files.Count: 1, Folders.Count: 0 } && paths.Files[0].EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) ? null
                : "Drop one .avfx file."),
        paths => UseEffectFile(item.Key, paths.Files[0]));

    /// <summary>Picks the .mdl a race builds from, or files to add to its variants.</summary>
    public void BrowseModel(PortItem item, RaceModelEntry model)
    {
        if (model.UseVariants && !model.UseDummy)
        {
            LocalWidgets.Dialogs.OpenFileDialog("Variant models", "Model files{.mdl}", (ok, picked) =>
            {
                if (!ok || picked.Count == 0) return;
                _session.AddVariants(model, picked);
                FitNewModel(item, picked);
            }, 64, string.Empty, false);
            return;
        }

        LocalWidgets.Dialogs.OpenFileDialog("Model file", "Model files{.mdl}", (ok, path) =>
        {
            if (!ok) return;
            _session.SetModelFile(model, path);
            FitNewModel(item, new[] { path });
        });
    }

    /// <summary>The drop rule for a material: one .mtrl file replaces it.</summary>
    public FileDropRule MaterialDropRule(PortItem item, MaterialSetup material) => new(FileDrop.RejectForMaterial, paths =>
    {
        if (_session.SetMaterialFile(material, paths.Files[0]))
            _session.Notify($"{item.Subject.DisplayName} / {material.Name} ← {paths.Describe()}", Severity.Info);
    });

    /// <summary>The drop rule for an item's "Material" add node and the empty canvas: each .mtrl file becomes a material of its own.</summary>
    public FileDropRule AddMaterialDropRule(PortItem item) => new(FileDrop.RejectForNewMaterials, paths => AddMaterialFiles(item, paths.Files));

    /// <summary>Picks .mtrl files that each become a material of the item.</summary>
    private void BrowseNewMaterials(PortItem item)
        => LocalWidgets.Dialogs.OpenFileDialog("Material files", "Material files{.mtrl}", (ok, picked) =>
        {
            if (ok && picked.Count > 0 && ReferenceEquals(_session.FindItem(item.Key), item))
                AddMaterialFiles(item, picked);
        }, 64, string.Empty, false);

    private void AddMaterialFiles(PortItem item, IReadOnlyList<string> files)
    {
        int added = _session.AddMaterialFiles(item, files);
        if (added == files.Count)
            _session.Notify($"{item.Subject.DisplayName}: added {(added == 1 ? Path.GetFileName(files[0]) : $"{added} materials")}.", Severity.Info);
    }

    /// <summary>Picks the .mtrl a material is replaced by.</summary>
    public void BrowseMaterial(PortItem item, MaterialSetup material)
    {
        LocalWidgets.Dialogs.OpenFileDialog("Material file", "Material files{.mtrl}", (ok, path) =>
        {
            if (ok && item.Materials.Contains(material))
                _session.SetMaterialFile(material, path);
        });
    }

    /// <summary>Picks the .mdl option <paramref name="place"/> builds <paramref name="model"/>'s race from: the option's own copy (<see cref="PortSession.ChangeModelIn"/>).</summary>
    public void BrowseModelIn(PortItem item, RaceModelEntry model, string place)
    {
        LocalWidgets.Dialogs.OpenFileDialog("Model file", "Model files{.mdl}", (ok, path) =>
        {
            // Found again: the item's models may have moved while the dialog was open.
            if (!ok || item.Models.IndexOf(model) is not (>= 0 and var index)) return;
            // An option's copy changes only its file: the item's materials and the other models' links stay as they are.
            _session.ChangeModelIn(item, index, place, path);
        });
    }

    /// <summary>Picks the image option <paramref name="place"/> writes for a texture slot (<see cref="PortSession.ChangeTextureIn"/>), its first or another.</summary>
    public void BrowseTextureIn(PortItem item, MaterialSetup material, TextureSlot slot, string place)
    {
        LocalWidgets.Dialogs.OpenFileDialog("Texture image", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", (ok, path) =>
        {
            if (!ok || item.Materials.IndexOf(material) is not (>= 0 and var m) || material.Textures.IndexOf(slot) is not (>= 0 and var t)) return;
            _session.ChangeTextureIn(item, m, t, place, path);
        });
    }

    /// <summary>
    /// A stash model set on an item without materials gets one for each material it names (of several files, the
    /// first's). A model from anywhere else keeps its own material paths. For every way a model is set: dropped,
    /// picked here or in the inspector.
    /// </summary>
    public void FitNewModel(PortItem item, IReadOnlyList<string> files)
    {
        if (MaterialFitJobs.FileToFit(item, files) is { } file)
            _session.FitMaterialsToModel(item, file, OtherPreset(item.Subject), onlyFromStash: true);
    }

    /// <summary>The preset + Material suggests for <paramref name="subject"/>, or null when it suggests none.</summary>
    private MaterialPreset? OtherPreset(PortSubject subject)
        => SuggestedPreset(subject) is var index and >= 0 ? MaterialPresets.All[index] : null;

    /// <summary>
    /// Picks the image a texture slot is made from, or images to add to its variants. An image picked for the Index slot
    /// that <paramref name="mat"/>'s dyeable diffuse makes ends Make dyeable.
    /// </summary>
    public void BrowseTexture(TextureSlot tex, MaterialSetup? mat = null)
    {
        if (tex.UseVariants && !tex.UseWhiteDummy)
        {
            LocalWidgets.Dialogs.OpenFileDialog("Variant images", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", (ok, picked) =>
            {
                if (!ok || picked.Count == 0) return;
                _session.AddVariants(tex, picked);
            }, 64, string.Empty, false);
            return;
        }

        LocalWidgets.Dialogs.OpenFileDialog("Texture image", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", (ok, path) =>
        {
            if (!ok) return;
            if (mat != null)
                DyeableSetup.ReleaseIndex(mat, tex);
            tex.SourcePath = path;
            tex.UseVariants = tex.UseWhiteDummy = false;
            _session.MarkDirty();
        });
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Add menus (opened by the tree's "+" rows)
    // ─────────────────────────────────────────────────────────────────────────

    public const string AddRacePopup     = "##addrace";
    public const string AddMaterialPopup = "##addmat";
    public const string AddTexturePopup  = "##addtex";

    /// <summary>
    /// The races a model can be added for. Gear can claim a race that has no vanilla model of its own
    /// (an Eqdp override makes the game use it); a feature is limited to races that ship this id.
    /// </summary>
    public void DrawAddRacePopup(PortItem item)
    {
        if (!ImGui.BeginPopup(AddRacePopup))
        {
            // Files dropped on "Race model" are let go once their menu closes without a race picked.
            if (_raceFilesShown)
                (_raceFiles, _raceFilesShown) = (null, false);
            return;
        }

        var addable = _session.AddableRaces(item);
        if (addable.Count == 0)
        {
            Lu.Hint("No races left to add.");
            ImGui.EndPopup();
            return;
        }

        var files = _raceFiles is { } held && held.Item == item.Key ? held.Paths : null;
        if (files != null)
        {
            _raceFilesShown = true;
            ImGui.TextColored(Theme.Muted, $"For {files.Describe()}");
            ImGui.Separator();
        }

        var native = _host.GameData.GetNativeRaces(item.Subject);
        bool separated = false;
        foreach (var rg in addable.OrderByDescending(rg => native.Contains(rg)).ThenBy(rg => rg.RaceCode, StringComparer.Ordinal))
        {
            if (!native.Contains(rg) && !separated)
            {
                separated = true;
                ImGui.Separator();
                ImGui.TextColored(Theme.Muted, "Needs a race override:");
            }
            if (ImGui.Selectable(rg.DisplayName))
            {
                _session.AddModel(item, rg);
                if (files != null && item.Models.FirstOrDefault(m => m.RaceGender == rg) is { } added)
                    ModelDropRule(item, added).OnDrop(files);
                (_raceFiles, _raceFilesShown) = (null, false);
            }
        }
        ImGui.EndPopup();
    }

    public void DrawAddMaterialPopup(PortItem item)
    {
        if (!ImGui.BeginPopup(AddMaterialPopup))
            return;

        if (_session.CopiedMaterial is { } copied)
        {
            if (ImGui.Selectable($"Paste \"{copied.Name}\""))
                RequestPaste(item, -1);
            Lu.Tooltip($"Copied from {_session.CopiedFrom?.DisplayName}.");
            ImGui.Separator();
        }

        if (ImGui.Selectable("From a .mtrl file"))
            BrowseNewMaterials(item);
        if (item.Subject.Kind is SubjectKind.Body or SubjectKind.Face)
        {
            ImGui.Separator();
            ImGui.TextColored(Theme.Muted, "Skin");
            foreach (var skin in SkinMaterials.Choices(item.Subject))
                if (ImGui.Selectable($"{SkinMaterials.Label(skin, item.Subject)}##skin{skin}"))
                    _session.AddSkin(item, skin);
        }
        ImGui.Separator();

        int suggested = SuggestedPreset(item.Subject);
        ImGui.TextColored(Theme.Muted, "From a preset");
        for (int p = 0; p < MaterialPresets.All.Count; p++)
        {
            var preset = MaterialPresets.All[p];
            if (ImGui.Selectable($"{preset.Name}{(p == suggested ? "   (suggested)" : "")}##preset{p}"))
                _session.AddMaterial(item, preset);
            Lu.Tooltip($"{ShaderInfo.DisplayName(preset.Shader)}: {string.Join(", ", preset.Textures.Select(TextureTypeInfo.DisplayName))}");
        }

        ImGui.Separator();
        var emptyShader = suggested >= 0 ? MaterialPresets.All[suggested].Shader : ShaderType.Character;
        if (ImGui.Selectable($"Empty ({ShaderInfo.DisplayName(emptyShader)}, no textures)"))
            _session.AddMaterial(item, null, emptyShader);
        Lu.Tooltip("Just a shader. Add texture slots with + Texture slot.");

        if (ImGui.Selectable("Match vanilla materials"))
            AskMatchVanilla(item);
        Lu.Tooltip("Replace this item's materials with those from the vanilla model.");

        bool hasModel = MaterialFitJobs.ModelFile(item) != null;
        if (ImGui.Selectable("Fit to model", false, hasModel ? ImGuiSelectableFlags.None : ImGuiSelectableFlags.Disabled))
            AskFitToModel(item);
        Lu.Tooltip("Create one material for each material named in the model.");
        ImGui.EndPopup();
    }

    public void DrawAddTexturePopup(PortItem item, int materialIndex)
    {
        if (!ImGui.BeginPopup(AddTexturePopup))
            return;
        if (materialIndex < 0 || materialIndex >= item.Materials.Count)
        {
            ImGui.EndPopup();
            return;
        }

        var mat = item.Materials[materialIndex];
        var used = mat.Textures.Select(t => t.Type).ToHashSet();
        var usual = ShaderInfo.SupportedTextures(mat.ShaderType);
        var common = usual.Where(t => !used.Contains(t)).ToList();
        var unusual = Enum.GetValues<TextureType>().Where(t => !used.Contains(t) && !usual.Contains(t)).ToList();
        var shader = ShaderInfo.DisplayName(mat.ShaderType);

        if (common.Count + unusual.Count == 0)
            Lu.Hint("All texture types are already added.");

        foreach (var type in common)
            if (ImGui.Selectable(TextureTypeInfo.DisplayName(type)))
                _session.AddTexture(item, materialIndex, type);

        if (unusual.Count > 0)
        {
            if (common.Count > 0) ImGui.Separator();
            ImGui.TextColored(Theme.Muted, $"Not normally used by {shader}");
            foreach (var type in unusual)
            {
                if (ImGui.Selectable($"{TextureTypeInfo.DisplayName(type)}##unusual"))
                    _session.AddTexture(item, materialIndex, type);
                Lu.Tooltip("Adds a custom sampler for special effects. The shader may ignore it.");
            }
        }
        ImGui.EndPopup();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Effect
    // ─────────────────────────────────────────────────────────────────────────

    public const string EffectPopup = "##addeffect";

    private const int EffectsShownPerGroup = 200;

    private Task<IReadOnlyList<ItemEffectChoice>>? _effectChoices;
    private string _effectSearch = string.Empty;

    /// <summary>The effect picked for an item, read off the render thread and set once it is read.</summary>
    private (uint Item, Task<ItemEffectSetup> Read)? _effectPick;

    /// <summary>Whether a picked effect is still being read: it goes to the item it was picked for once read.</summary>
    public bool ReadingEffect => _effectPick != null;

    /// <summary>Model files dropped on an item's "Race model", until a race is picked for them; and whether their menu has shown.</summary>
    private (uint Item, DroppedPaths Paths)? _raceFiles;
    private bool _raceFilesShown;

    /// <summary>The effects a gear item's set-up can take: the list the item effect window offers, and a file on disk.</summary>
    public void DrawEffectPopup(PortItem item)
    {
        if (!ImGui.BeginPopup(EffectPopup))
            return;
        if (_host.ItemEffects is not { } effects)
        {
            Lu.Hint("The effects are not ready yet.");
            ImGui.EndPopup();
            return;
        }

        bool appearing = ImGui.IsWindowAppearing();
        if (appearing)
            _effectChoices = effects.ChoicesAsync();   // the libraries are read again each time
        // The button comes first: the search box fills what is left of the row, and anything after it would
        // overflow and make the popup grow every frame.
        if (Lu.IconButton("effect-file", FontAwesomeIcon.FolderOpen, "Use an effect file"))
        {
            BrowseEffect(item);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (appearing)
            ImGui.SetKeyboardFocusHere();
        Lu.SearchBox("##effect-search", ref _effectSearch, "Search effects");

        if (ImGui.BeginChild("##effect-list", new Vector2(Theme.S(340), Theme.S(320))))
        {
            if (_effectChoices is { IsCompletedSuccessfully: true } listed)
                DrawEffectChoices(item, effects, listed.Result);
            else
                Lu.Hint(_effectChoices is { IsCompleted: true } ? "The effects can't be listed." : "Reading effects.");
        }
        ImGui.EndChild();
        ImGui.EndPopup();
    }

    private void DrawEffectChoices(PortItem item, ItemEffectService effects, IReadOnlyList<ItemEffectChoice> all)
    {
        var words = _effectSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var group in all.GroupBy(choice => choice.Group))
        {
            int shown = 0;
            bool header = false;
            foreach (var choice in group)
            {
                if (!words.All(word => choice.Label.Contains(word, StringComparison.OrdinalIgnoreCase)
                                       || choice.GamePath.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!header)
                {
                    ImGui.Spacing();
                    Lu.Muted(group.Key);
                    header = true;
                }
                if (shown++ >= EffectsShownPerGroup)
                {
                    Lu.Hint("Search to find more.");
                    break;
                }
                if (ImGui.Selectable($"{choice.Label}##{choice.Group}{choice.GamePath}"))
                {
                    _effectPick = (item.Key, Task.Run(() => effects.SetupOf(choice)));
                    ImGui.CloseCurrentPopup();
                }
                if (ImGui.IsItemHovered())
                    Lu.Tooltip(choice.GamePath);
            }
        }
    }

    /// <summary>Picks an effect file on disk for an item's set-up.</summary>
    public void BrowseEffect(PortItem item)
    {
        if (_host.ItemEffects == null)
            return;
        uint key = item.Key;
        LocalWidgets.Dialogs.OpenFileDialog("Effect file", "Effect files{.avfx}", (ok, path) =>
        {
            if (ok && !string.IsNullOrWhiteSpace(path))
                UseEffectFile(key, path);
        });
    }

    /// <summary>Reads an effect file on disk for an item's set-up; it is set once read (see <see cref="TakeEffectPick"/>).</summary>
    private void UseEffectFile(uint item, string path)
    {
        if (_host.ItemEffects is { } effects)
            _effectPick = (item, Task.Run(() => effects.SetupOfFile(path)));
    }

    /// <summary>Gives the item the effect that was read for it and shows it, or says why it can't be used.</summary>
    private void TakeEffectPick()
    {
        if (_effectPick is not { Read.IsCompleted: true } pick)
            return;
        _effectPick = null;
        if (_session.FindItem(pick.Item) is not { } item)
            return;
        if (!pick.Read.IsCompletedSuccessfully)
        {
            _session.Notify(pick.Read.Exception?.GetBaseException() is InvalidDataException refused ? refused.Message : "The effect can't be read.",
                Severity.Warning);
            return;
        }
        if (_session.SetEffect(item, pick.Read.Result) && _session.Selection is { } selected && selected.Item == item.Key)
            _session.Selection = new Target(TargetKind.Effect, item.Key);
    }

    /// <summary>Index of the preset that suits the subject (hair → Hair, face → Skin, tails and ears → their vanilla shader), or -1.</summary>
    public int SuggestedPreset(PortSubject subject)
    {
        if (_suggestedPreset.TryGetValue(subject.Key, out var cached))
            return cached;

        int index = MaterialPresets.SuggestedIndex(subject, _host.GameData);
        _suggestedPreset[subject.Key] = index;
        return index;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Confirmations
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Pastes the copied material, first asking whether its textures should stay shared with the
    /// original or be written again for this model. A material without textures just pastes.
    /// </summary>
    public void RequestPaste(PortItem item, int afterIndex)
    {
        if (_session.CopiedMaterial is not { } copied) return;
        if (copied.Textures.Count == 0) _session.PasteMaterial(item, keepTexturePaths: false, afterIndex);
        else Ask(ref _askPaste, (item.Key, afterIndex >= 0 && afterIndex < item.Materials.Count ? item.Materials[afterIndex] : null), ConfirmPasteId);
    }

    public void AskRemoveItem(PortItem item) => Ask(ref _askRemoveItem, item.Key, ConfirmRemoveItemId);

    public void AskRemoveMaterial(PortItem item, int index)
    {
        if (index >= 0 && index < item.Materials.Count)
            Ask(ref _askRemoveMaterial, (item.Key, item.Materials[index]), ConfirmRemoveMaterialId);
    }

    /// <summary>The Delete key on a race model: it asks first, as a material's removal does.</summary>
    public void AskRemoveRace(PortItem item, RaceModelEntry model) => Ask(ref _askRemoveRace, (item.Key, model), ConfirmRemoveRaceId);

    /// <summary>The Delete key on a texture slot.</summary>
    public void AskRemoveTexture(PortItem item, MaterialSetup material, TextureSlot slot)
        => Ask(ref _askRemoveTexture, (item.Key, material, slot), ConfirmRemoveTextureId);

    /// <summary>The Delete key on the effect set up for an item.</summary>
    public void AskRemoveEffect(PortItem item) => Ask(ref _askRemoveEffect, item.Key, ConfirmRemoveEffectId);

    /// <summary>Applies a preset, asking first when the material already has texture slots.</summary>
    public void AskPreset(PortItem item, int index, int preset)
    {
        if (index < 0 || index >= item.Materials.Count) return;
        if (item.Materials[index].Textures.Count == 0) _session.ApplyPreset(item, item.Materials[index], MaterialPresets.All[preset]);
        else Ask(ref _askPreset, (item.Key, item.Materials[index], preset), ConfirmPresetId);
    }

    /// <summary>Replaces an item's materials with the vanilla layout, asking first when it has any.</summary>
    public void AskMatchVanilla(PortItem item)
    {
        if (item.Materials.Count == 0) _session.MatchVanillaMaterials(item);
        else Ask(ref _askMatch, item.Key, ConfirmMatchId);
    }

    /// <summary>Sets an item's materials up again from its model file, asking first when it has any.</summary>
    public void AskFitToModel(PortItem item)
    {
        if (item.Materials.Count == 0) FitToModel(item);
        else Ask(ref _askFit, item.Key, ConfirmFitId);
    }

    private void FitToModel(PortItem item)
    {
        if (MaterialFitJobs.ModelFile(item) is { } model)
            _session.FitMaterialsToModel(item, model, OtherPreset(item.Subject));
    }

    private void Ask<T>(ref T field, T value, string popupId)
    {
        field = value;
        _openPopup = popupId;
    }

    /// <summary>Draws the confirmations; called once per frame at the window root.</summary>
    public void DrawPopups()
    {
        TakeEffectPick();
        if (_openPopup != null)
        {
            ImGui.OpenPopup(_openPopup);
            _openPopup = null;
        }

        Confirm.Modal(ConfirmRemoveItemId, () =>
        {
            var item = _session.FindItem(_askRemoveItem);
            ImGui.TextUnformatted($"Remove \"{item?.Subject.DisplayName}\" from the modpack?");
            ImGui.TextColored(Theme.Muted, "Its setup is kept if you add it again.");
        }, "Remove", () => _session.RemoveItem(_askRemoveItem));

        Confirm.Modal(ConfirmRemoveMaterialId, () =>
        {
            var mat = _askRemoveMaterial is { } a ? a.Material : null;
            ImGui.TextUnformatted($"Remove \"{mat?.Name}\" and its texture setup?");
            ImGui.TextColored(Theme.Muted, "Files on disk are not touched.");
        }, "Remove", () =>
        {
            if (_askRemoveMaterial is { } a && MaterialOf(a.Item, a.Material) is { } found)
                _session.RemoveMaterial(found.Item, found.Index);
        });

        Confirm.Modal(ConfirmRemoveRaceId, () =>
        {
            ImGui.TextUnformatted($"Remove the {_askRemoveRace?.Model.RaceGender.DisplayName} model?");
            ImGui.TextColored(Theme.Muted, "Your file is not deleted.");
        }, "Remove", () =>
        {
            if (_askRemoveRace is { } a && _session.FindItem(a.Item) is { } item && item.Models.IndexOf(a.Model) is >= 0 and var index)
                _session.RemoveModel(item, index);
        });

        Confirm.Modal(ConfirmRemoveTextureId, () =>
        {
            var slot = _askRemoveTexture?.Slot;
            ImGui.TextUnformatted($"Remove the {(slot != null ? TextureTypeInfo.DisplayName(slot.Type) : string.Empty)} slot of \"{_askRemoveTexture?.Material.Name}\"?");
            ImGui.TextColored(Theme.Muted, "Files on disk are not touched.");
        }, "Remove", () =>
        {
            if (_askRemoveTexture is { } a && MaterialOf(a.Item, a.Material) is { } found && found.Item.Materials[found.Index].Textures.IndexOf(a.Slot) is >= 0 and var slot)
                _session.RemoveTexture(found.Item, found.Index, slot);
        });

        Confirm.Modal(ConfirmRemoveEffectId, () =>
        {
            ImGui.TextUnformatted($"Remove the effect from \"{_session.FindItem(_askRemoveEffect)?.Subject.DisplayName}\"?");
            ImGui.TextColored(Theme.Muted, "The game's own effect shows again.");
        }, "Remove", () =>
        {
            if (_session.FindItem(_askRemoveEffect) is { } item)
                _session.RemoveEffect(item);
        });

        Confirm.Modal(ConfirmMatchId, () =>
        {
            var item = _session.FindItem(_askMatch);
            ImGui.TextUnformatted($"Replace all {item?.Materials.Count} material(s) on \"{item?.Subject.DisplayName}\" with the vanilla materials?");
            ImGui.TextColored(Theme.Muted, "Texture paths set on the current materials will be cleared.");
        }, "Replace", () =>
        {
            if (_session.FindItem(_askMatch) is { } item)
                _session.MatchVanillaMaterials(item);
        });

        Confirm.Modal(ConfirmFitId, () =>
        {
            var item = _session.FindItem(_askFit);
            var model = item != null ? MaterialFitJobs.ModelFile(item) : null;
            ImGui.TextUnformatted($"Replace all {item?.Materials.Count} material(s) on \"{item?.Subject.DisplayName}\" with those named in {Path.GetFileName(model)}?");
            ImGui.TextColored(Theme.Muted, "Texture paths set on the current materials will be cleared.");
        }, "Replace", () =>
        {
            if (_session.FindItem(_askFit) is { } item)
                FitToModel(item);
        });

        DrawPastePopup();

        Confirm.Modal(ConfirmPresetId, () =>
        {
            var p = _askPreset;
            var mat = p is { } x ? x.Material : null;
            ImGui.TextUnformatted($"Apply the \"{(p is { } y ? MaterialPresets.Names[y.Preset] : "")}\" preset to \"{mat?.Name}\"?");
            ImGui.TextColored(Theme.Muted, "Matching slots keep their files and settings. Other slots will be removed.");
        }, "Apply", () =>
        {
            if (_askPreset is { } x && MaterialOf(x.Item, x.Material) is { } found)
                _session.ApplyPreset(found.Item, found.Item.Materials[found.Index], MaterialPresets.All[x.Preset]);
        });
    }

    private void DrawPastePopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(ConfirmPasteId, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        var copied = _session.CopiedMaterial;
        var from = _session.CopiedFrom;
        var target = _askPaste is { } a ? _session.FindItem(a.Item) : null;
        var below = _askPaste?.After;
        int after = target == null || below == null ? -1 : IndexOfAsked(target.Materials, below);
        if (copied == null || from == null || target == null || (below != null && after < 0))
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var key = Confirm.Keys();
        ImGui.TextUnformatted($"Paste \"{copied.Name}\" from {from.DisplayName} onto {target.Subject.DisplayName}.");
        ImGui.TextUnformatted($"Which paths should its {copied.Textures.Count} texture(s) use?");
        ImGui.Spacing();

        float w = Theme.S(210);
        if (Lu.IconTextButton(FontAwesomeIcon.Link, "Keep texture paths", null, w))
        {
            _session.PasteMaterial(target, keepTexturePaths: true, after);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Theme.S(320));
        Lu.HintWrapped($"Shared: reuses the textures from {from.DisplayName}, with no duplicates.");
        ImGui.PopTextWrapPos();

        if (Lu.IconTextButton(FontAwesomeIcon.Unlink, "Retarget to this model", null, w))
        {
            _session.PasteMaterial(target, keepTexturePaths: false, after);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Theme.S(320));
        Lu.HintWrapped($"Separate: writes new copies into {target.Subject.DisplayName}'s folder.");
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>The item and index a confirmation's material has now, or null once it was removed or replaced.</summary>
    private (PortItem Item, int Index)? MaterialOf(uint key, MaterialSetup asked)
        => _session.FindItem(key) is { } item && IndexOfAsked(item.Materials, asked) is >= 0 and var index ? (item, index) : null;

    /// <summary>
    /// Where a confirmation's material is now, found by reference: -1 once it was removed or the item's materials were
    /// replaced (an async Fit to model finishing under the open modal), so confirming does nothing.
    /// </summary>
    internal static int IndexOfAsked(IReadOnlyList<MaterialSetup> materials, MaterialSetup asked)
    {
        for (var i = 0; i < materials.Count; i++)
            if (ReferenceEquals(materials[i], asked))
                return i;
        return -1;
    }
}
