using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.FaceAsymmetry;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PreviewMods;

namespace InstantEdit.Ui.Main;

/// <summary> Quick Actions' Make face asymmetric: gives each side of your face its own texture space through a preview mod. </summary>
internal sealed class FaceAsymmetryCard
{
    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly StatusFeed _feed;
    private readonly OnScreenService _onScreen;
    private FaceAsymmetryService? _service;
    private IReadOnlyList<OnScreenObject>? _snapshot;
    private OnScreenObject? _character;
    private ResourceNode? _face;
    private Guid? _confirming;
    // Set by the worker that applied or discarded; the draw clears the confirm step, so only the draw writes _confirming.
    private volatile bool _finished;

    public FaceAsymmetryCard(Configuration config, Action saveConfig, StatusFeed feed, OnScreenService onScreen)
    {
        _config = config;
        _saveConfig = saveConfig;
        _feed = feed;
        _onScreen = onScreen;
        Card = new QuickAction("face-asymmetry", FontAwesomeIcon.Adjust, "Make face asymmetric",
            "Gives each side of your face its own texture space, so you can paint the sides differently. Builds a preview mod.",
            DrawAction,
            () => _config.AutoFaceAsymmetry = false,
            () => _config.AutoFaceAsymmetry);
    }

    public QuickAction Card { get; }

    public void Attach(FaceAsymmetryService service)
    {
        _service = service;
        // The automatic mode also runs with this window closed, so what it makes goes to the status line and notifications.
        service.AutomaticallyMade += made => _feed.Report(StatusChannel.Models, FeedbackSeverity.Success, "Face asymmetry: " + made);
        service.AutomaticFailed += error => _feed.Report(StatusChannel.Models, FeedbackSeverity.Warning, "Face asymmetry: " + error);
    }

    private void DrawAction()
    {
        if (_service is not { } service)
        {
            Lu.Hint("Unavailable: the face tools did not start.");
            return;
        }
        var character = Character();
        var preview = character is null ? null : service.PreviewFor(character.Name);
        if (_finished)
        {
            _finished = false;
            _confirming = null;
        }
        if (preview is null || _confirming != preview.Id)
            _confirming = null;
        // A check or error of another face, or a check of other parts than those ticked, isn't shown for this one.
        var parts = FaceAsymmetryView.Parts(_config.FaceAsymmetrySkin, _config.FaceAsymmetryBrows);
        var last = service.LastCheck is { } check && FaceAsymmetryView.ShowsCheck(check, parts, _face?.GamePath, _face?.ActualPath) ? check.Check : null;
        var lastError = service.LastError is { } failure && FaceAsymmetryView.ForFace(failure.Face, _face?.GamePath, _face?.ActualPath) ? failure.Message : null;
        var state = FaceAsymmetryView.State(character is not null, service.Busy, last, preview is not null, _confirming is not null);
        var choosing = state is not (FaceCardState.Preview or FaceCardState.ConfirmApply);

        if (choosing)
        {
            using (ImRaii.Disabled(state is FaceCardState.NoFace or FaceCardState.Working || parts == FaceParts.None))
            {
                if (ImGui.Button("Make asymmetric##quick-face-asymmetry") && character is not null)
                    service.Make(character);
            }
            ImGui.SameLine();
        }
        var automatic = _config.AutoFaceAsymmetry;
        if (ImGui.Checkbox("Automatically##quick-face-asymmetry", ref automatic))
        {
            _config.AutoFaceAsymmetry = automatic;
            _saveConfig();
        }
        if (state == FaceCardState.Working)
        {
            ImGui.SameLine();
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, service.BusyText);
        }
        // The parts to split; a preview shows the parts it was made for in its change lines.
        if (choosing)
        {
            // A running step keeps the parts it started with.
            using var busy = ImRaii.Disabled(state == FaceCardState.Working);
            var skin = _config.FaceAsymmetrySkin;
            var brows = _config.FaceAsymmetryBrows;
            var changed = ImGui.Checkbox("Skin##quick-face-asymmetry", ref skin);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Brows and lashes##quick-face-asymmetry", ref brows);
            if (changed)
            {
                _config.FaceAsymmetrySkin = skin;
                _config.FaceAsymmetryBrows = brows;
                _saveConfig();
            }
        }
        if (_config.AutoFaceAsymmetry)
            Lu.HintWrapped("Automatically fits new face textures to a face you made asymmetric.");

        switch (state)
        {
            case FaceCardState.NoFace:
                Lu.HintWrapped(_onScreen.IsRefreshing
                    ? "Looking for your character"
                    : "Your character has no face model loaded. Refresh the list once your character is visible.");
                return;
            case FaceCardState.Preview or FaceCardState.ConfirmApply:
                DrawPreview(service, preview!, state == FaceCardState.ConfirmApply);
                break;
            default:
                if (_face is not null)
                    ImGui.TextColored(Theme.Muted, FaceAsymmetryView.FaceLine(_face.GamePath,
                        _face.SourceState == ResourceSourceState.LoadedMod ? _face.SourceModName : null));
                if (state == FaceCardState.Asymmetric)
                    Text(Theme.Success, "This face already has separate left and right sides.");
                else if (state == FaceCardState.Unsupported && last is not null)
                    Text(Theme.Warning, FaceAsymmetryView.UnsupportedLine(last));
                break;
        }
        if (state != FaceCardState.Working && lastError is not null)
            Text(Theme.Error, lastError);
    }

    private void DrawPreview(FaceAsymmetryService service, PreviewMod preview, bool confirming)
    {
        Lu.Banner("##face-asymmetry-preview", LinkUi.Severity.Info, FaceAsymmetryView.PreviewLine(preview));
        foreach (var change in preview.Changes)
            Lu.HintWrapped("• " + change);
        ImGui.Spacing();
        if (!confirming)
        {
            if (ImGui.Button("Apply to my mods##quick-face-asymmetry"))
                _confirming = preview.Id;
            ImGui.SameLine();
            if (ImGui.Button("Discard preview##quick-face-asymmetry"))
                Finish(service, preview, apply: false);
            return;
        }
        Lu.SectionHeader("Apply the change", $"backups are kept for {_config.CacheRetentionDays} days");
        foreach (var line in FaceAsymmetryView.ApplyLines(preview))
            Lu.HintWrapped("• " + line);
        foreach (var warning in preview.Warnings)
            Text(Theme.Warning, warning);
        Lu.HintWrapped("Only the files your character currently uses will change. The preview mod is removed afterwards.");
        using (ImRaii.PushColor(ImGuiCol.Button, Theme.WithAlpha(Theme.Important, .45f)))
        {
            if (ImGui.Button("Apply##quick-face-asymmetry"))
                Finish(service, preview, apply: true);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##quick-face-asymmetry"))
            _confirming = null;
    }

    /// <summary> Applies or discards the preview on a worker and reports the result to the status line. </summary>
    /// <remarks> While another step runs the service answers <see cref="FaceAsymmetryService.BusyMessage"/>: that is reported as information and the confirm step stays open. </remarks>
    private void Finish(FaceAsymmetryService service, PreviewMod preview, bool apply)
    {
        _ = Task.Run(async () =>
        {
            var message = apply ? await service.ApplyAsync(preview).ConfigureAwait(false) : await service.DiscardAsync(preview).ConfigureAwait(false);
            if (message == FaceAsymmetryService.BusyMessage)
            {
                _feed.Report(StatusChannel.Models, FeedbackSeverity.Info, "Face asymmetry: " + message);
                return;
            }
            _finished = true;
            _feed.Report(StatusChannel.Models, service.LastError is null ? FeedbackSeverity.Success : FeedbackSeverity.Error, "Face asymmetry: " + message);
        });
    }

    /// <summary> Your character when it has a face model, looked up again only when the snapshot changes. </summary>
    private OnScreenObject? Character()
    {
        var items = _onScreen.Items;
        if (!ReferenceEquals(items, _snapshot))
        {
            _snapshot = items;
            _character = items.FirstOrDefault(item => item.PresentationCategory == ActorPresentationCategory.Player
                                                      && NeckSeamCapture.HasFaceModel(item.ResourceRoots));
            _face = _character is null ? null : FaceAsymmetryPlanner.FaceNode(_character.ResourceRoots);
        }
        return _character;
    }

    private static void Text(Vector4 colour, string text)
    {
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(colour, text);
    }
}
