using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Heels;
using InstantEdit.Services.History;

namespace InstantEdit.Ui.Main;

/// <summary> Quick Actions' Heels offset: measures the gear that sets your height and writes the Simple Heels offset into it. </summary>
internal sealed class HeelsOffsetCard
{
    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly StatusFeed _feed;
    private HeelsOffsetService? _heels;
    // Undo through the save history, and why its last undo didn't run, for the fix it was pressed on.
    private HistoryButton? _historyUndo;
    private (HeelsOffsetResult Fix, string Text)? _historyRefused;

    /// <summary>The window that draws Undo's questions when it goes through the save history.</summary>
    public const string HistoryPromptId = "heels-undo";

    public HeelsOffsetCard(Configuration config, Action saveConfig, StatusFeed feed)
    {
        _config = config;
        _saveConfig = saveConfig;
        _feed = feed;
        Card = new QuickAction("heels-offset", FontAwesomeIcon.ShoePrints, "Heels offset",
            "Measures and fixes the heels offset for your shoes (or whichever gear sets your height) so you don't sink or float.",
            DrawHeelsOffsetAction,
            () => _config.AutoFixHeels = false,
            () => _config.AutoFixHeels);
    }

    public QuickAction Card { get; }

    public void Attach(HeelsOffsetService service)
    {
        _heels = service;
        // The automatic fix also runs with this window closed, so what it writes goes to the status line and notifications.
        service.AutomaticallyFixed += result => _feed.Report(StatusChannel.Models, FeedbackSeverity.Success,
            $"Heels offset: wrote {result.Plan.Attribute} to the {result.Model.Slot.Name()} model in {result.Source}.");
        service.AutomaticFixFailed += error => _feed.Report(StatusChannel.Models, FeedbackSeverity.Warning, $"Heels offset: {error}");
    }

    /// <summary>Undo goes through the save history when <paramref name="log"/> lists the fix.</summary>
    public void AttachHistory(HistoryLog log, HistoryUndoFlow flow) => _historyUndo = new HistoryButton(log, () => flow, HistoryPromptId, HistoryUndoEnded);

    /// <summary>Every frame, after the main window drew the undo's questions.</summary>
    public void PollHistory() => _historyUndo?.Poll();

    /// <summary>The run tells the service itself (the Heels undoer); a stop shows here, under the fix it was pressed on.</summary>
    private void HistoryUndoEnded(HistoryEntry entry, HistoryRunResult? result, string? refused)
    {
        if (result is not null)
            refused = result.Stopped is { } stopped && stopped != "Cancelled" ? stopped : null;
        if (refused is not null && _heels?.Last is { } fix)
            _historyRefused = (fix, refused);
    }

    private void DrawHeelsOffsetAction()
    {
        if (_heels is not { } service)
        {
            Lu.Hint("Unavailable: the heels tools did not start.");
            return;
        }
        var busy = service.Busy;
        using (ImRaii.Disabled(busy))
        {
            if (ImGui.Button("Fix offset##quick-heels"))
                service.Fix();
        }
        ImGui.SameLine();
        var automatic = _config.AutoFixHeels;
        if (ImGui.Checkbox("Fix automatically##quick-heels", ref automatic))
        {
            _config.AutoFixHeels = automatic;
            _saveConfig();
        }
        if (busy)
        {
            ImGui.SameLine();
            Lu.Spinner();
        }
        if (service.LastError is { } error)
            HeelsText(Theme.Error, error);
        if (service.Last is { } result)
            DrawHeelsResult(service, result);
    }

    private void DrawHeelsResult(HeelsOffsetService service, HeelsOffsetResult result)
    {
        ImGui.Spacing();
        ImGui.TextColored(Theme.Label, result.ItemName);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, result.Source);
        if (result.Model.Slot == HeelsSlot.Legs)
            Lu.HintWrapped("Your legs gear hides your feet, so the legs model carries the offset.");
        else if (result.Model.Slot == HeelsSlot.Top)
            Lu.HintWrapped("Your body gear hides your legs and feet, so the body model carries the offset.");

        var measurement = result.Measurement;
        ImGui.TextColored(Theme.Text, "Offset:");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Accent, HeelsModelOffset.Format(measurement.Offset));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, measurement.Lowest <= 0
            ? $"(reaches {HeelsFix.Centimetres(-measurement.Lowest)} below the ground)"
            : $"(stays {HeelsFix.Centimetres(measurement.Lowest)} above the ground)");

        if (result.Written)
        {
            HeelsText(Theme.Success, $"Wrote {result.Plan.Attribute} to the model{Replacing(measurement)}. The previous file is backed up for {_config.CacheRetentionDays} days.");
            var otherUndo = _historyUndo?.OtherRunning == true;
            using (ImRaii.Disabled(service.Busy || _historyUndo?.Pending == true || otherUndo))
            {
                if (ImGui.SmallButton("Undo##quick-heels-undo") && !UndoThroughHistory(result))
                    service.UndoLast();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(otherUndo ? HistoryButton.OtherRunningText : "Restores the model to how it was before this fix.");
            if (_historyRefused is { } refused && ReferenceEquals(refused.Fix, result))
                HeelsText(Theme.Error, refused.Text);
        }
        else if (result.Undone)
            HeelsText(Theme.Hint, _config.AutoFixHeels
                ? "Undone: model restored. Fix automatically will skip it until you press Fix offset while wearing it."
                : "Undone: model restored.");
        else if (result.NotWritten is { } reason)
        {
            HeelsText(Theme.Warning, reason);
            if (!result.ModFile)
            {
                // Simple Heels doesn't scale its entries by height, so the entry gets the offset at your height.
                var entry = HeelsModelOffset.Format(measurement.Offset * result.HeightScale);
                Lu.HintWrapped($"To use this in Simple Heels, add an Equipment Offsets entry for {result.ItemName} with {entry} (the offset at your height).");
                if (Lu.IconButton("##quick-heels-copy", FontAwesomeIcon.Copy, $"Copy {entry}"))
                    ImGui.SetClipboardText(entry);
            }
        }
        else
            HeelsText(result.Plan.Action == HeelsFixAction.Refuse ? Theme.Warning : Theme.Success, result.Plan.Reason);

        if (result.Earlier is { } earlier)
            HeelsText(Theme.Warning, $"Simple Heels gives priority to your {earlier.Slot.Name()} model's " +
                                     $"offset ({earlier.Offset.Attribute}). Fix offset does not change that model.");
        else if (result.Hidden is { } hiddenOffset && measurement.ModelOffset is null)
            Lu.HintWrapped($"Your hidden {hiddenOffset.Slot.Name()} model sets {hiddenOffset.Offset.Attribute}, which Simple Heels uses while this model has no offset.");
        if (service.Ipc.Offset is { } now)
        {
            var expected = (result.ModelOffset ?? result.Hidden?.Offset.Value) * result.HeightScale;
            var matches = expected is { } value && MathF.Abs(now - value) < 0.002f;
            HeelsText(matches ? Theme.Success : Theme.Hint, $"Simple Heels currently applies {HeelsModelOffset.Format(now)} to this outfit.");
            if (!matches && expected is not null && result.Earlier is null)
                Lu.HintWrapped("If this still differs, Simple Heels is either using another offset first or has Use model assigned offsets turned off.");
        }
        else
            Lu.HintWrapped("Simple Heels isn't running or this version isn't supported.");

        foreach (var warning in result.Warnings)
            HeelsText(Theme.Warning, warning);

        if (!_config.AutoFixHeels && service.LiveModel is { } live && !live.SameModel(result.Model))
            Lu.HintWrapped("Your outfit has changed. Press Fix offset again.");
    }

    /// <summary>
    /// Undo through the save history, when it lists this very fix (true): its questions first, then the run, whose Heels undoer tells the
    /// service as its own Undo does (<see cref="HeelsOffsetService.HistoryUndoStarting"/>).
    /// </summary>
    private bool UndoThroughHistory(HeelsOffsetResult result)
    {
        if (result.Undo is not { } undo || _historyUndo is not { } history ||
            history.Find(entries => HistoryViews.ForFix(entries, HistorySource.Heels, undo.Source.ModDirectory, undo.Source.RelativePath, undo.Source.Sha256)) is not { } entry)
            return false;
        _historyRefused = null;
        history.Start(entry);
        return true;
    }

    /// <summary> What writing replaced: ", replacing heels_offset=0.14", or where a new offset went. </summary>
    private static string Replacing(HeelsMeasurement measurement) => measurement.OffsetAttributes switch
    {
        0 => ", on its first part",
        1 => $", replacing {measurement.ModelOffset?.Attribute ?? "an offset Simple Heels couldn't read"}",
        var count => $", replacing its {count} offset attributes",
    };

    private static void HeelsText(Vector4 colour, string text)
    {
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(colour, text);
    }
}
