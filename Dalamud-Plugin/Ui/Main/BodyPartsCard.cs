using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.BodyParts;
using InstantEdit.Services.Heels;
using InstantEdit.Services.History;

namespace InstantEdit.Ui.Main;

/// <summary> Quick Actions' Add body parts: puts the body mod's piercings and pubes on the worn top and bottom that leave them out. </summary>
internal sealed class BodyPartsCard
{
    private readonly Configuration _config;
    private BodyPartsService? _parts;
    private HistoryButton? _historyUndo;
    // Why the last undo didn't run, for the result it was pressed on.
    private (Guid? Entry, string Text)? _historyRefused;
    // The parts ticked, and the check they belong to.
    private readonly HashSet<string> _picked = [];
    private BodyPartsCheck? _pickedFrom;
    private bool _toggles;

    /// <summary>The window that draws Undo's questions.</summary>
    public const string HistoryPromptId = "body-parts-undo";

    public BodyPartsCard(Configuration config)
    {
        _config = config;
        Card = new QuickAction("body-parts", FontAwesomeIcon.PuzzlePiece, "Add body parts",
            "Adds the piercings and pubes of your body mod that your top or bottom leaves out.", Draw);
    }

    public QuickAction Card { get; }

    public void Attach(BodyPartsService service) => _parts = service;

    public void AttachHistory(HistoryLog log, HistoryUndoFlow flow) => _historyUndo = new HistoryButton(log, () => flow, HistoryPromptId, HistoryUndoEnded);

    /// <summary>Every frame, after the main window drew the undo's questions.</summary>
    public void PollHistory() => _historyUndo?.Poll();

    private void HistoryUndoEnded(HistoryEntry entry, HistoryRunResult? result, string? refused)
    {
        if (result is not null)
            refused = result.Stopped is { } stopped && stopped != "Cancelled" ? stopped : null;
        if (refused is not null)
            _historyRefused = (entry.Id, refused);
    }

    private void Draw()
    {
        if (_parts is not { } service)
        {
            Lu.Hint("Unavailable: the body part tools did not start.");
            return;
        }
        using (ImRaii.Disabled(service.Busy))
        {
            if (ImGui.Button("Check my gear##quick-body-parts"))
                service.Check();
        }
        if (service.Busy)
        {
            ImGui.SameLine();
            Lu.Spinner();
        }
        if (service.LastError is { } error)
            Text(Theme.Error, error);
        if (service.Checked is { } check)
            DrawCheck(service, check);
        else if (service.Last is { } result)
            DrawResult(service, result);
    }

    private void DrawCheck(BodyPartsService service, BodyPartsCheck check)
    {
        if (!ReferenceEquals(_pickedFrom, check))
        {
            _pickedFrom = check;
            _picked.Clear();
        }
        service.Watch();
        if (service.OutfitChanged)
            Lu.HintWrapped("Your outfit has changed. Press Check my gear again.");
        if (BodyPartsView.Nothing(check) is { } nothing)
        {
            Text(Theme.Hint, nothing);
            return;
        }

        using var busy = ImRaii.Disabled(service.Busy);
        foreach (var gear in check.Gear)
        {
            ImGui.Spacing();
            ImGui.TextColored(Theme.Label, gear.Slot == HeelsSlot.Legs ? "Legs" : "Body");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Text, gear.Name);
            if (BodyPartsView.GearLine(check, gear) is { } line)
                Text(line.Warning ? Theme.Warning : Theme.Hint, line.Text);
            var missing = BodyPartsView.Missing(check, gear);
            foreach (var part in missing)
                DrawPart(part);
            if (BodyPartsView.HiddenLine(missing.Where(part => _picked.Contains(part.Id))) is { } hidden)
                Text(Theme.Warning, hidden);
        }

        var pickable = BodyPartsView.Pickable(check);
        if (pickable.Count == 0)
            return;
        ImGui.Spacing();
        if (pickable.Count > 1)
        {
            var all = pickable.All(part => _picked.Contains(part.Id));
            if (Lu.Checkbox("All##quick-body-parts", ref all))
            {
                _picked.Clear();
                if (all)
                    _picked.UnionWith(pickable.Select(part => part.Id));
            }
            ImGui.SameLine();
        }
        Lu.Checkbox("With an on/off option in Penumbra##quick-body-parts", ref _toggles);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Adds an option group to the mod that turns each part on or off.");
        var picked = pickable.Where(part => _picked.Contains(part.Id)).ToList();
        using (ImRaii.Disabled(picked.Count == 0))
        {
            if (ImGui.Button($"{BodyPartsView.AddLabel(picked.Count)}##quick-body-parts-add"))
                service.Add(picked, _toggles);
        }
    }

    private void DrawPart(BodyPartOffer part)
    {
        var picked = _picked.Contains(part.Id);
        using (ImRaii.Disabled(part.Blocked is not null))
        {
            if (Lu.Checkbox($"{part.Match.Part.Label}##{part.Id}", ref picked) && !(picked ? _picked.Add(part.Id) : _picked.Remove(part.Id)))
                return;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(BodyPartsView.Tooltip(part));
        if (BodyPartsView.SizeText(part) is { Length: > 0 } size)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, size);
        }
    }

    private void DrawResult(BodyPartsService service, BodyPartsResult result)
    {
        ImGui.Spacing();
        if (result.Undone)
            Text(Theme.Hint, "Undone: the gear is as it was.");
        else
        {
            Text(Theme.Success, BodyPartsView.Added(result, _config.CacheRetentionDays));
            if (result.Entry is { } id && _historyUndo is { } history &&
                history.FindShown(result, entries => entries.FirstOrDefault(entry => entry.Id == id && entry.State == HistoryState.Done)) is { } entry)
            {
                var other = history.OtherRunning;
                using (ImRaii.Disabled(service.Busy || history.Pending || other))
                {
                    if (ImGui.SmallButton("Undo##quick-body-parts-undo"))
                    {
                        _historyRefused = null;
                        history.Start(entry);
                    }
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(other ? HistoryButton.OtherRunningText : "Takes the added parts out again.");
            }
            if (_historyRefused is { } refused && refused.Entry == result.Entry)
                Text(Theme.Error, refused.Text);
        }
        foreach (var warning in result.Warnings)
            Text(Theme.Warning, warning);
    }

    private static void Text(Vector4 colour, string text)
    {
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(colour, text);
    }
}
