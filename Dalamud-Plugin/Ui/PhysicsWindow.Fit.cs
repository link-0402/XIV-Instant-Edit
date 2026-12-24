using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Physics;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Ui;

internal sealed partial class PhysicsWindow
{
    private const string FitPopup = "##physics-fit";

    /// <summary> The fit scales breasts by the game's own racial ranges, read from its data, which a mod changing them doesn't reach. </summary>
    private const string BustScalingNote = "Uses the game's default racial bust scaling, so remove any mod that changes it.";

    /// <summary> A measured fit: the body's rows to review, or for hair (no rows) the fitted copy, with its notes among the warnings. </summary>
    private sealed record FitMeasured(PhysicsFitResult? Fit, IReadOnlyList<string> Warnings, string Note, PhysicsBodyMeasure Measure, PhybFile File);

    private Task<FitMeasured>? fitting;
    private PhysicsFitResult? fit;
    // The body and file the fit measured, kept for the clearance the ticked rows keep.
    private PhysicsBodyMeasure? fitMeasure;
    private PhybFile? fitFile;
    private IReadOnlyList<string> fitWarnings = [];
    private string fitNote = string.Empty;
    private readonly HashSet<int> fitChosen = [];
    // The fit's rows with the ticked sizes held 1 cm clear at rest (PhysicsFitClearance), and the fit and ticks they were held for.
    private IReadOnlyList<PhysicsFitItem>? fitHeld;
    private PhysicsFitResult? fitHeldOf;
    private string fitHeldFor = string.Empty;
    private PhysicsDocument? fitDocument;
    private int fitRevision;

    private const string FitLabel = "Fit to my body";
    private const string FitResultsLabel = "Show results";

    private float FitButtonWidth(PhysicsDocument current)
    {
        var padding = ImGui.GetStyle().FramePadding.X * 2;
        var width = ImGui.CalcTextSize(FitLabel).X + padding;
        return FitHeld(current) ? width + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(FitResultsLabel).X + padding : width;
    }

    /// <summary> A measured fit waits for its review and the physics is still as it was measured. </summary>
    private bool FitHeld(PhysicsDocument current) => fit != null && ReferenceEquals(current, fitDocument) && current.Revision == fitRevision;

    /// <summary> "Fit to my body": measures the body and fits a copy of the file as it is now. Body and hair physics. </summary>
    private void DrawFitButton(PhysicsDocument current)
    {
        var fits = current.Slot is PhysicsSlot.Body or PhysicsSlot.Hair;
        using (ImRaii.Disabled(Busy || target == null || !fits))
        {
            if (ImGui.Button($"{FitLabel}##fit"))
                StartFit(current);
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsFit);
        Tip(!fits ? "Only available for body and hair physics."
            : current.Slot == PhysicsSlot.Hair ? "Fits your hair's chest and butt collision shapes to your body. Take your gear off first."
            : "Measures your body (including body mods, Customize+ and bust size) and fits collisions to it. Take your gear off first.\n\n" + BustScalingNote);
        // A click outside the results closes them, as when turning the camera to compare.
        if (!FitHeld(current))
            return;
        ImGui.SameLine();
        using (ImRaii.Disabled(Busy))
        {
            if (ImGui.Button($"{FitResultsLabel}##fit-results"))
                ImGui.OpenPopup(FitPopup);
        }
    }

    /// <summary> A fitted value in its own units, whatever the system's language. Point sizes show the tip's; their tooltip lists every point. </summary>
    private static string FitValue(PhysicsFitItem item, float value) => item.Target switch
    {
        PhysicsFitTarget.Swing => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{value:0}°"),
        PhysicsFitTarget.Points => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"tip {value * 100:0.0} cm"),
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{value * 100:0.0} cm"),
    };

    private void StartFit(PhysicsDocument current)
    {
        if (Busy)
            return;
        var file = current.File.Clone();
        var hair = current.Slot == PhysicsSlot.Hair;
        fit = null;
        fitDocument = current;
        fitRevision = current.Revision;
        Say(FeedbackSeverity.Info, "Measuring your body.");
        fitting = Task.Run(async () =>
        {
            var measured = await service.MeasureBodyAsync(life.Token).ConfigureAwait(false);
            if (!hair)
            {
                var sizes = PhysicsFit.Measure(file, measured.Body, measured.Skeleton, measured.Unshaped, measured.Race);
                return new FitMeasured(PhysicsFitClearance.Settle(file, sizes, measured.Skeleton), measured.Warnings, measured.Note, measured, file);
            }
            var notes = new List<string>();
            var body = HairBodyFit.Measured(measured.Race, measured.Body, measured.Skeleton, measured.Shape, notes);
            notes.AddRange(HairFit.Apply(file, body, measured.Skeleton));
            return new FitMeasured(null, [.. notes, .. measured.Warnings], measured.Note, measured, file);
        });
    }

    private void PollFit()
    {
        if (fitting is not { IsCompleted: true } done)
            return;
        fitting = null;
        if (!done.IsCompletedSuccessfully)
        {
            Say(FeedbackSeverity.Error, Unwrap(done.Exception));
            return;
        }
        fitsDone++;
        if (done.Result is not { Fit: { } measuredFit } result)
        {
            ApplyHairFit(done.Result.File, done.Result.Note, done.Result.Warnings);
            return;
        }
        (fit, fitWarnings, fitNote, fitMeasure, fitFile) = (measuredFit, result.Warnings, result.Note, result.Measure, result.File);
        fitChosen.Clear();
        for (var i = 0; i < fit.Items.Count; i++)
            if (fit.Items[i].Changes && !fit.Items[i].Optional)
                fitChosen.Add(i);
        if (fit.Items.All(item => !item.Changes) && fit.Notes.Count == 0 && fitWarnings.Count == 0 && fit.Waist.Count == 0)
        {
            Say(FeedbackSeverity.Success, fit.Items.Count == 0
                ? "Nothing in this file can be fitted to your body."
                : "Your physics already fits your body.");
            fit = null;
            return;
        }
        Say(FeedbackSeverity.Info, "Measured your body.");
        ImGui.OpenPopup(FitPopup);
        fitShownFrame = ImGui.GetFrameCount();
    }

    private void DrawFitPopup(PhysicsDocument current)
    {
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(420, 0), Theme.Scaled(640, 560));
        using var popup = ImRaii.Popup(FitPopup);
        if (!popup.Success)
            return;
        fitShownFrame = ImGui.GetFrameCount();
        if (fit is not { } result)
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        ImGui.TextColored(Theme.Label, "Fit to your body");
        Lu.HintWrapped($"{fitNote} Animation, jiggle and posing don't affect the measurement.");
        Lu.HintWrapped(BustScalingNote);
        foreach (var warning in fitWarnings)
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, Theme.Warning);
            ImGui.TextWrapped(warning);
        }
        ImGui.Spacing();

        // The numbers follow the ticks: geometry only, so it runs again whenever they change.
        var shown = HeldFit(result);
        var changing = Enumerable.Range(0, result.Items.Count).Where(i => result.Items[i].Changes).ToList();
        if (changing.Count > 0)
        {
            using var table = ImRaii.Table("##physics-fit-table", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
            if (table.Success)
            {
                ImGui.TableSetupColumn("Setting", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Current");
                ImGui.TableSetupColumn("Fitted");
                ImGui.TableHeadersRow();
                foreach (var i in changing)
                {
                    var item = shown[i];
                    using var id = ImRaii.PushId(i);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var on = fitChosen.Contains(i);
                    if (Lu.Checkbox(item.Label, ref on))
                    {
                        if (on)
                            fitChosen.Add(i);
                        else
                            fitChosen.Remove(i);
                    }
                    Tip(item.Detail);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(Theme.Muted, item.Shape is { NewOn: not null } && item.Current <= 0 ? "none" : FitValue(item, item.Current));
                    ImGui.TableNextColumn();
                    // A tip's size follows its tip place while that's ticked.
                    var fitted = item.FittedWith(PhysicsFit.MovesPlace(fitChosen.Select(chosen => shown[chosen]), item));
                    var moved = item.Shape is { Distance: >= 0.005f } shape
                        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $", moved {shape.Distance * 100:0.0} cm")
                        : "";
                    ImGui.TextColored(fitted > item.Current ? Theme.Accent : Theme.Info, item.Removes ? "none" : FitValue(item, fitted) + moved);
                }
            }
        }
        if (result.Waist.Count > 0)
            DrawWaist(result.Waist);
        var same = result.Items.Count - changing.Count;
        if (same > 0)
            Lu.Hint($"{same} setting{(same == 1 ? " already fits" : "s already fit")}.");
        if (result.Notes.Count > 0)
        {
            using var node = ImRaii.TreeNode($"Not measured ({result.Notes.Count})##fit-notes");
            if (node.Success)
                foreach (var note in result.Notes)
                    Lu.HintWrapped(note);
        }

        ImGui.Spacing();
        using (ImRaii.Disabled(fitChosen.Count == 0))
        {
            if (ImGui.Button($"Apply {fitChosen.Count} change{(fitChosen.Count == 1 ? "" : "s")}##physics-fit-apply"))
            {
                ApplyFit(current, result);
                ImGui.CloseCurrentPopup();
            }
        }
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.PhysicsFitApply, ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize());
        ImGui.SameLine();
        if (ImGui.Button("Cancel##physics-fit-cancel"))
        {
            fit = null;
            fitMeasure = null;
            fitFile = null;
            fitHeld = null;
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary> The skirt bones to move in Customize+, which physics can't move, copied as a template to import there. </summary>
    private void DrawWaist(IReadOnlyList<PhysicsWaistMove> waist)
    {
        ImGui.Spacing();
        ImGui.TextColored(Theme.Label, "Waistband: set in Customize+");
        Lu.HintWrapped("Physics can't move where a skirt starts. Import this template in Customize+ and add it last to your profile.");
        if (ImGui.Button("Copy Customize+ template##physics-fit-waist"))
        {
            ImGui.SetClipboardText(PhysicsPlusTemplate.Encode(waist, fitMeasure?.Plus));
            Say(FeedbackSeverity.Success, "Copied. Import it from the clipboard under Templates in Customize+.");
        }
        Tip(string.Join("\n", waist.Select(move => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{move.Bone}: X {move.Translation.X:+0.000;-0.000}, Y {move.Translation.Y:+0.000;-0.000}, Z {move.Translation.Z:+0.000;-0.000} " +
            $"({move.Distance * 100:0.0} cm out)"))));
    }

    /// <summary>
    /// The fit's rows with the ticked sizes kept 1 cm clear where physics runs, measured again when the ticks or the fit change
    /// (a test ticking rows in the builder's state). The rows as measured when the body is gone.
    /// </summary>
    private IReadOnlyList<PhysicsFitItem> HeldFit(PhysicsFitResult result)
    {
        if (fitFile is not { } file || fitMeasure is not { } measured)
            return result.Items;
        var ticks = string.Join(",", fitChosen.Order());
        if (fitHeld is null || !ReferenceEquals(fitHeldOf, result) || fitHeldFor != ticks)
        {
            fitHeld = PhysicsFitClearance.Hold(file, result.Items, fitChosen, measured.Skeleton);
            (fitHeldOf, fitHeldFor) = (result, ticks);
        }
        return fitHeld;
    }

    private void ApplyFit(PhysicsDocument current, PhysicsFitResult result)
    {
        var (measuredFile, measured) = (fitFile, fitMeasure);
        fit = null;
        fitMeasure = null;
        fitFile = null;
        fitHeld = null;
        // The sizes name shapes by name and chains by place, measured on the file as it was.
        if (!ReferenceEquals(current, fitDocument) || current.Revision != fitRevision || measuredFile is null)
        {
            Say(FeedbackSeverity.Warning, "Your physics changed while measuring your body. Run Fit to my body again.");
            return;
        }
        // Held once more on the rows as chosen, so the file written always keeps the 1 cm.
        var held = measured is null ? result.Items : PhysicsFitClearance.Hold(measuredFile, result.Items, fitChosen, measured.Skeleton);
        var chosen = fitChosen.Order().Select(i => held[i]).ToList();
        Change(current, () => PhysicsFit.Apply(current.File, chosen), FitLabel);
        Say(FeedbackSeverity.Success, $"Fitted {chosen.Count} setting{(chosen.Count == 1 ? "" : "s")} to your body. Preview to see them.");
    }

    /// <summary> Hair has nothing to review: the fitted copy's areas and shapes go in as one undo step, none when nothing changed. </summary>
    private void ApplyHairFit(PhybFile fitted, string note, IReadOnlyList<string> notes)
    {
        // The copy was fitted from the file as it was.
        if (document is not { } current || !ReferenceEquals(current, fitDocument) || current.Revision != fitRevision)
        {
            Say(FeedbackSeverity.Warning, "Your physics changed while measuring your body. Run Fit to my body again.");
            return;
        }
        var same = fitted.ToBytes().AsSpan().SequenceEqual(current.File.ToBytes());
        if (!same)
            Change(current, () =>
            {
                current.File.Simulators = fitted.Simulators;
                current.File.Collision = fitted.Collision;
            }, FitLabel);
        var said = same ? "Your hair physics already fits your body." : "Fitted the chest and butt shapes to your body.";
        Say(notes.Count == 0 ? FeedbackSeverity.Success : FeedbackSeverity.Warning,
            string.Join(" ", new[] { said, note }.Where(text => text.Length > 0).Concat(notes)));
    }
}
