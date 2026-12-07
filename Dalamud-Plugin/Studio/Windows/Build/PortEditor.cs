using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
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
    private const string ConfirmMatchId          = "Match vanilla materials?##StudioConfirmMatch";
    private const string ConfirmFitId            = "Fit to model?##StudioConfirmFit";
    private const string ConfirmPresetId         = "Apply preset?##StudioConfirmPreset";
    private const string ConfirmPasteId          = "Paste material##StudioConfirmPaste";

    private readonly StudioHost _host;
    private readonly PortSession _session;

    private uint _askRemoveItem;
    // Confirmations keep the material itself: an async Fit to model can replace the item's materials under an open modal.
    private (uint Item, MaterialSetup Material)? _askRemoveMaterial;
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
            var added = files.Where(f => !model.VariantPaths.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
            model.VariantPaths.AddRange(added);
            model.IsVanillaDummy = false;
            _session.MarkDirty();
            _session.Notify($"{item.Subject.DisplayName} / {model.RaceGender.DisplayName}: added {added.Count} variant file(s) ({model.VariantPaths.Count} total).", Severity.Info);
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
            model.VariantPaths = files;
            model.ClearVariantLinks();
            model.UseVariants  = true;
            model.UseDummy     = false;
        }
        model.IsVanillaDummy = false;
        _session.MarkDirty();
        _session.Notify($"{item.Subject.DisplayName} / {model.RaceGender.DisplayName} ← {paths.Describe()}", Severity.Info);
        FitNewModel(item, files);
    });

    /// <summary>Picks the .mdl a race builds from.</summary>
    public void BrowseModel(PortItem item, RaceModelEntry model)
    {
        LocalWidgets.Dialogs.OpenFileDialog("Model file", "Model files{.mdl}", (ok, path) =>
        {
            if (!ok) return;
            _session.SetModelFile(model, path);
            FitNewModel(item, new[] { path });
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
                TextureSources.AddVariantImages(tex, picked);
                _session.MarkDirty();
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
            return;

        var addable = _session.AddableRaces(item);
        if (addable.Count == 0)
        {
            Lu.Hint("No races left to add.");
            ImGui.EndPopup();
            return;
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
                _session.AddModel(item, rg);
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

    /// <summary>The right-click menu of a material.</summary>
    public void DrawMaterialMenu(PortItem item, int index)
    {
        if (index < 0 || index >= item.Materials.Count)
            return;
        if (ImGui.MenuItem("Copy"))
            _session.CopyMaterial(item, index);
        PasteMenuItem(item, index);
        ImGui.Separator();
        if (ImGui.MenuItem("Move up", "", false, index > 0))
            _session.MoveMaterial(item, index, -1);
        if (ImGui.MenuItem("Move down", "", false, index < item.Materials.Count - 1))
            _session.MoveMaterial(item, index, +1);
        ImGui.Separator();
        if (ImGui.MenuItem("Remove"))
            AskRemoveMaterial(item, index);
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

    /// <summary>A "Paste" menu entry, disabled until a material has been copied.</summary>
    private void PasteMenuItem(PortItem item, int afterIndex)
    {
        var copied = _session.CopiedMaterial;
        var label = copied == null ? "Paste material" : $"Paste \"{copied.Name}\"{(afterIndex >= 0 ? " below" : "")}";
        if (ImGui.MenuItem(label, "", false, copied != null))
            RequestPaste(item, afterIndex);
    }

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

    /// <summary>Applies a preset, asking first when the material already has texture slots.</summary>
    public void AskPreset(PortItem item, int index, int preset)
    {
        if (index < 0 || index >= item.Materials.Count) return;
        if (item.Materials[index].Textures.Count == 0) _session.ApplyPreset(item.Materials[index], MaterialPresets.All[preset]);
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
                _session.ApplyPreset(found.Item.Materials[found.Index], MaterialPresets.All[x.Preset]);
        });
    }

    private void DrawPastePopup()
    {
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
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)))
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
