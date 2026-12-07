using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Materials;
using InstantEdit.Studio.Services.Project;
using Penumbra.Api.Enums;

namespace InstantEdit.Ui.Material;

/// <summary>
/// Save as variant: the edited material goes into its mod as a new option of a Penumbra group made
/// for it (see <see cref="MaterialVariants"/>), and the character's collection is set to show it. The
/// file it was opened from stays as it is, and Save writes the variant from then on.
/// </summary>
internal sealed partial class MaterialWindow
{
    private const string VariantPopup = "Save as variant##material-variant";

    private string variantName = string.Empty;
    private string variantGroup = string.Empty;
    private bool variantNewGroup;
    private PenumbraModMeta? variantMeta;
    private bool openVariant;

    /// <summary>The dots menu's item: for any material of a mod, wherever it was opened from.</summary>
    private void DrawVariantMenuItem(MaterialSession current)
    {
        var block = current.Source.State != ResourceSourceState.LoadedMod || current.Source.ModRootPath.Length == 0
            ? "Save the material into a mod first to create variants."
            : copies?.Block;
        using (ImRaii.Disabled(Busy || block != null))
        {
            if (ImGui.MenuItem("Save as variant"))
                StartVariant(current);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(block ?? "Saves your edits as a new option in a Penumbra option group, leaving the original unchanged.");
    }

    private void StartVariant(MaterialSession current)
    {
        try
        {
            var meta = PenumbraModMeta.Load(current.Source.ModRootPath);
            var group = MaterialVariants.FindGroup(meta, current.Source.GamePath);
            variantMeta = meta;
            variantNewGroup = group == null;
            variantGroup = group?.Name ?? MaterialVariants.NewGroupName(meta, current.Source.GamePath);
            variantName = MaterialVariants.SuggestName(meta, current.Source.GamePath);
            openVariant = true;
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not read the mod of the material for a variant.");
            Say(FeedbackSeverity.Error, $"Could not read the mod's meta.json: {e.Message}");
        }
    }

    private void DrawVariantPopup(MaterialSession current)
    {
        if (openVariant)
        {
            openVariant = false;
            ImGui.OpenPopup(VariantPopup);
        }
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(440, 0), Theme.Scaled(640, 400));
        if (!ImGui.BeginPopupModal(VariantPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        if (variantMeta is not { } meta)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        Lu.SectionHeader("Save as variant");
        Lu.HintWrapped(variantNewGroup
            ? $"Creates the group \"{variantGroup}\" in {current.Source.ModName}, keeping the current material as \"{MaterialVariants.OriginalOption}\" alongside this variant."
            : $"Adds this variant to the group \"{variantGroup}\" in {current.Source.ModName}.");
        Lu.HintWrapped("The original file stays unchanged, and your character will use this variant.");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var enter = ImGui.InputTextWithHint("##material-variant-name", "Variant name", ref variantName, 120, ImGuiInputTextFlags.EnterReturnsTrue);
        var problem = MaterialVariants.NameProblem(meta, current.Source.GamePath, variantName);
        if (problem != null && variantName.Trim().Length > 0)
            ImGui.TextColored(Theme.Warning, problem);
        var block = copies?.Block;
        if (block != null)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Warning, block);
        }
        ImGui.Spacing();
        var ready = problem == null && block == null && !Busy;
        using (ImRaii.Disabled(!ready))
        {
            if ((ImGui.Button("Save variant##material-variant-save") || enter) && ready)
            {
                ImGui.CloseCurrentPopup();
                variantMeta = null;
                SaveVariant(current, variantName.Trim());
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##material-variant-cancel"))
        {
            variantMeta = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    /// <summary>
    /// Writes the edited material, with the textures a preset made for it, as a new variant: through
    /// the mod window it came from, or straight into the mod. A model's new second UV map goes over the
    /// model's own file, as Save writes it: other materials don't read it. Then shows it on the character.
    /// </summary>
    private void SaveVariant(MaterialSession current, string name)
    {
        var doc = current.Current;
        var models = current.ModelChangesFor(doc);
        if (models.Any(model => !model.Model.IsModFile))
        {
            Say(FeedbackSeverity.Warning, "A variant can't include a game model's new second UV map. Use Save.");
            return;
        }
        // Saves and restores of other windows may be writing the same mod's files right now.
        if (!ModWrites.Wait(0))
        {
            Say(FeedbackSeverity.Warning, "Another Material window is saving. Try again in a moment.");
            return;
        }
        MaterialVariants.Written written;
        byte[] bytes;
        try
        {
            bytes = doc.Write();
            List<(string GamePath, byte[] Bytes)> files = [(current.Source.GamePath, bytes), .. current.NewFilesFor(doc)];
            if (copies is { } window)
            {
                if (window.SaveVariant(name, files, out var error) is not { } through)
                {
                    Say(FeedbackSeverity.Error, error);
                    return;
                }
                written = through;
            }
            else
                written = MaterialVariants.WriteInto(current.Source.ModRootPath, name, files);
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not save the material as a variant.");
            Say(FeedbackSeverity.Error, $"Could not save the variant: {e.Message}");
            return;
        }
        finally { ModWrites.Release(); }

        var material = written.Files[0];
        current.SavedAsCopy(doc, material.DiskPath, material.RelPath, bytes);
        loadedDoc = current.History.Saved;
        shownDoc = null;
        previewDue = 0;
        var source = current.Source;
        var shownIn = collection;
        Action? modelsSaved = null;
        Run(async () =>
        {
            // The variant's file is what the character loads next; the temporary preview comes down without a redraw of its own.
            await current.DiscardAsync(preview, redraw: false).ConfigureAwait(false);
            string? modelWarning = null;
            if (models.Count > 0)
            {
                await ModWrites.WaitAsync(life.Token).ConfigureAwait(false);
                try
                {
                    (var result, modelsSaved) = await current.SaveModelsAsync(models, previewMods, source.ObjectIndex, "Saved variant").ConfigureAwait(false);
                    if (result.Warnings.Count > 0)
                        modelWarning = $"Saved \"{written.OptionName}\" into \"{written.GroupName}\". {string.Join(" ", result.Warnings)}";
                }
                catch (Exception e)
                {
                    log.Warning(e, "Could not save the model's second UV map with the material variant.");
                    modelWarning = $"Saved \"{written.OptionName}\" into \"{written.GroupName}\", but the model's second UV map wasn't saved: {e.Message}";
                }
                finally { ModWrites.Release(); }
            }
            var shown = await ShowVariantAsync(source, shownIn, written).ConfigureAwait(false);
            return shown is null ? modelWarning : modelWarning is null ? shown : $"{shown} {modelWarning}";
        }, warning =>
        {
            modelsSaved?.Invoke();
            if (modelsSaved != null)
                ForgetModels();
            ResolveTextures(current.Current); // new textures were shown from the preview's copies, which went with it
            var where = written.NewGroup ? $"the new group \"{written.GroupName}\"" : $"\"{written.GroupName}\"";
            return warning ?? $"Saved \"{written.OptionName}\" into {where} and selected it for your character. The original is unchanged; Save now updates this variant.";
        });
    }

    /// <summary>Lets Penumbra read the mod again, picks the variant in the character's collection and redraws; returns what didn't work.</summary>
    private Task<string?> ShowVariantAsync(MaterialSource source, Guid? target, MaterialVariants.Written written)
        => framework.RunOnFrameworkThread(() =>
        {
            var lead = $"Saved \"{written.OptionName}\" into \"{written.GroupName}\", but";
            try
            {
                var reload = penumbra.ReloadMod.Invoke(source.ModDirectory);
                if (reload is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                    return $"{lead} Penumbra did not reload the mod ({reload}). Reload the mod and select the variant in Penumbra.";
                if (target is not { } id)
                    return $"{lead} your character's collection could not be found. Select the variant in Penumbra.";
                var picked = penumbra.TrySetModSetting.Invoke(id, source.ModDirectory, written.GroupName, written.OptionName);
                if (picked is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                    return $"{lead} it could not be selected for your character ({picked}). Select it in Penumbra.";
            }
            catch (Exception e)
            {
                log.Warning(e, "Could not show the material variant through Penumbra.");
                return $"{lead} Penumbra could not be reached: {e.Message}";
            }
            return penumbra.RedrawObjectOnFramework(source.ObjectIndex);
        });
}
