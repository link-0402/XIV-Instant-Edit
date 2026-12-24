using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.History;
using InstantEdit.Services.ModelParts;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.ModelParts;

/// <summary> Saving: over the model, as an option of its mod or as a new mod, and undoing the last save through the save history. </summary>
internal sealed partial class ModelPartsWindow
{
    private Task<ModelPartsSaved>? saving;
    private bool saveFailed;
    private bool savingAs;
    private bool alsoOthers;
    private bool asNewMod;
    private int group;
    private string groupName = string.Empty;
    private string optionName = string.Empty;
    private string modName = string.Empty;

    private ModelPartsSaved? saved;
    private string message = string.Empty;
    private bool messageIsError;

    private void Say(string text, bool error) => (message, messageIsError) = (text, error);

    private void ClearResult() => (saved, message) = (null, string.Empty);

    /// <summary> The first choices of Save as, for the model just read. </summary>
    private void BeginSaveAs(ModelPartsItem open)
    {
        asNewMod = open.Mod is null;
        group = open.Mod is { } mod ? ModelPartsViews.FirstGroup(mod) : 0;
        groupName = ModelPartsViews.NewGroupName(open.Target.ItemName, open.Mod?.GroupNames ?? []);
        optionName = string.Empty;
        modName = $"{open.Target.ItemName} variant";
    }

    private void DrawFooter(ModelPartsItem open)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        Lu.Checkbox("Show on character", ref previewOn);
        if (previewError.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Error, "Can't be shown");
            Lu.Tooltip(previewError);
        }
        var width = open.Mod is null ? Theme.Scaled(140) : Theme.Scaled(80);
        Lu.AlignRight(open.Mod is null ? width : 2 * width + ImGui.GetStyle().ItemSpacing.X);
        if (open.Mod is not null)
        {
            // Saving into the mod needs its other files' toggles.
            var problem = ModelPartsViews.SaveProblem(open.Draft.Changed, readingOthers != null, others != null);
            if (Lu.IconTextButton(FontAwesomeIcon.Save, "Save", problem ?? "Writes over the model in its mod", width, problem == null))
                Save(open, null);
            ImGui.SameLine();
        }
        // A new mod needs none of the mod's other files, so it can be made without them too.
        var asProblem = ModelPartsViews.SaveProblem(open.Draft.Changed, readingOthers != null, ready: true);
        if (Lu.IconTextButton(FontAwesomeIcon.Clone, open.Mod is null ? "Save as new mod" : "Save as", asProblem, width, asProblem == null))
            savingAs = !savingAs;
        if (open.Mod is not null && matches > 0)
        {
            using (Lu.Disabled(savingAs && asNewMod))
                Lu.Checkbox(ModelPartsViews.OtherFiles(matches, open.File.GamePath, others?.Select(other => other.File) ?? []), ref alsoOthers);
        }
        if (open.Mod is { OtherItems: > 0 } shared)
        {
            Lu.Hint(ModelPartsViews.OtherItems(shared.OtherItems));
            Lu.Tooltip("The mod uses this model for them too. Save as keeps them as they are.");
        }
        if (savingAs && open.Draft.Changed)
            DrawSaveAs(open);
        if (saving != null || readingOthers != null && open.Draft.Changed)
        {
            Lu.Spinner();
            ImGui.SameLine();
            Lu.Muted(saving != null ? "Saving" : "Reading other sizes");
        }
    }

    private void DrawSaveAs(ModelPartsItem open)
    {
        using var id = ImRaii.PushId("save-as");
        ImGui.Spacing();
        VariantPlace? place = null;
        string? problem;
        if (open.Mod is { } mod)
        {
            Lu.Label("Save as");
            if (ImGui.RadioButton("Option in this mod", !asNewMod))
                asNewMod = false;
            ImGui.SameLine();
            if (ImGui.RadioButton("New mod", asNewMod))
                asNewMod = true;
        }
        if (asNewMod || open.Mod is not { } into)
        {
            Lu.LabeledInput("Mod name", "##mod-name", ref modName, 100);
            problem = modName.Trim().Length == 0 ? "Enter a name" : ModPaths.IsSafeNewModName(modName.Trim()) ? null : "Use another name";
        }
        else
        {
            group = Math.Clamp(group, 0, into.Groups.Count);
            Lu.LabeledCombo("Group", "##group", ref group, ["New group", .. into.Groups.Select(known => known.Name)]);
            if (group == 0)
                Lu.LabeledInput("Group name", "##group-name", ref groupName, 100);
            Lu.LabeledInput("Option", "##option", ref optionName, 100);
            place = group == 0 ? new VariantPlace(null, groupName.Trim(), optionName.Trim()) : new VariantPlace(into.Groups[group - 1].Id, into.Groups[group - 1].Name, optionName.Trim());
            problem = others == null ? "The mod's other models can't be read" : ModelPartsMod.Problem(into.Groups, into.GroupNames, place);
        }
        if (Lu.PrimaryButton("Save", enabled: problem == null))
        {
            if (place is null)
                Run(() => service.SaveNewModAsync(open, modName));
            else
                Save(open, place);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            savingAs = false;
        if (problem != null)
        {
            ImGui.SameLine();
            Lu.Hint(problem);
        }
    }

    private void Save(ModelPartsItem open, VariantPlace? place)
    {
        // The save works out itself which files the edit fits.
        var all = alsoOthers;
        Run(() => service.SaveAsync(open, all, place));
    }

    private void Run(Func<Task<ModelPartsSaved>> save)
    {
        ClearResult();
        StopPicking();
        // The task reads the draft, which can't change until it ends.
        saving = Task.Run(save);
    }

    private void PollSave()
    {
        if (saving is not { IsCompleted: true } done)
            return;
        saving = null;
        // The save took the preview off.
        previewedRevision = -1;
        if (done.IsCompletedSuccessfully)
        {
            saved = done.Result;
            foreach (var warning in saved.Warnings)
                log.Warning("Model parts: {Warning}", warning);
            Say(string.Join(" ", saved.Warnings), true);
            if (target is { } shown)
                Load(shown);
            return;
        }
        saveFailed = true;
        var error = done.Exception?.GetBaseException();
        log.Warning(error, "Could not save a model's parts.");
        Say(error is IOException or InvalidOperationException or InvalidDataException or NotSupportedException ? error.Message : "Nothing was saved.", true);
    }

    private void DrawResult()
    {
        if (saved is { } last && saving == null)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Success, last.Text);
            if (last.Entry is { } record && undo.FindShown(last, entries => entries.FirstOrDefault(entry => entry.Source == HistorySource.ModBrowser && entry.Record == record && entry.State == HistoryState.Done)) is { } entry)
            {
                ImGui.SameLine();
                // The model is read again afterwards, which would drop newer edits.
                var blocked = undo.OtherRunning ? HistoryButton.OtherRunningText : item is { Draft.Changed: true } ? "Undo your new edits first" : null;
                if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Undo save", blocked, enabled: blocked == null))
                    undo.Start(entry);
            }
        }
        if (message.Length > 0)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(messageIsError ? saved is null ? Theme.Error : Theme.Warning : Theme.Muted, message);
        }
    }

    /// <summary> An undo ended: once files went back, the window reads the model again. </summary>
    private void UndoEnded(HistoryEntry entry, HistoryRunResult? result, string? refused)
    {
        if (result is not { Undone: > 0 } undone)
        {
            if ((refused ?? result?.Stopped) is { } why && why != "Cancelled")
                Say(why, true);
            return;
        }
        ClearResult();
        Say(undone.Stopped ?? (undone.Warnings.Count > 0 ? string.Join(" ", undone.Warnings) : "Undone"), undone.Stopped != null || undone.Warnings.Count > 0);
        if (target is not { } shown)
            return;
        Load(shown);
        _ = service.RedrawAsync(shown.ObjectIndex);
    }
}
