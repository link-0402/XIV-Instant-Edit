using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PreviewMods;

namespace InstantEdit.Ui.Main;

/// <summary>
/// The skin seam check opened from Quick Actions: measures where your character's skin parts meet, builds a
/// preview mod with the ticked fixes, and applies or discards it. One task runs at a time (<see cref="Busy"/>). The History tab undoes an applied fix.
/// </summary>
internal sealed class SkinSeamDialog
{
    private const string NeckSeamDialog = "Skin seams##neck-seam";
    // A redraw takes a moment: until the character is drawn again, Penumbra lists its old files, only some, or none.
    private const int RedrawSettleMs = 1500;
    /// <summary> How long a measurement waits for a character that is still loading; past it, it measures what is there. </summary>
    private const int LoadWaitMs = 5000, LoadPollMs = 250;
    private readonly OnScreenService _onScreen;
    private readonly Configuration _config;
    private readonly IPluginLog _log;
    private readonly StatusFeed _feed;
    private readonly CancellationToken _lifetime;
    private NeckSeamService? _neckSeam;
    private bool _openNeckSeamDialog;
    private OnScreenObject? _neckSeamActor;
    private NeckSeamAnalysis? _neckSeamAnalysis;
    private SkinSeamFix? _neckSeamFix;
    private string _neckSeamError = string.Empty;
    /// <summary> What the last create, apply or discard did, shown until the next step. </summary>
    private NeckSeamOutcome? _neckSeamOutcome;
    private string _neckSeamBusyText = string.Empty;
    private bool _neckSeamMorph = true, _neckSeamMuscleTone = true, _neckSeamMaterial = true, _neckSeamTextures = true;
    private float _neckSeamBandCm = NeckSeamFixer.DefaultBand * 100;
    /// <summary> Where the skin settings meet: 0 keeps the face's (only the body changes), 1 takes the body's (only the face changes). </summary>
    private float _neckSeamMeet = 0.5f;
    private bool _neckSeamConfirmApply;
    /// <summary> The fixes chosen for each body seam, replaced whole on every measurement. </summary>
    private Dictionary<BodySeamKind, BodySeamChoice> _bodySeamChoices = new();
    /// <summary>
    /// Which seams the preview fixes, by tab title. Only the neck starts ticked: body seam fixes change
    /// gear models and shared skin textures, so they are opt-in. Kept across measurements, reset when
    /// the dialog opens.
    /// </summary>
    private readonly Dictionary<string, bool> _skinSeamIncluded = new(StringComparer.Ordinal);

    private bool SeamIncluded(string title) => _skinSeamIncluded.TryGetValue(title, out var included) ? included : title == NeckTab;
    private const string NeckTab = "Neck";
    private const string ToneTab = "Skin tone";
    /// <summary> The tone match's picks by material path: the skin that changes and the one it should match. Kept across measurements while both are drawn. </summary>
    private string _skinToneTargetPath = string.Empty, _skinToneBasePath = string.Empty;
    private bool _skinToneColour, _skinToneInfluence, _skinToneShine, _skinToneSettings;
    /// <summary> The mod folders of the files the last measurement read, kept after an apply: an undo from the save history over them measures again. </summary>
    private IReadOnlySet<string> _measuredMods = new HashSet<string>();
    private bool _skinSeamRemeasure;
    private HistoryUndoFlow? _history;

    /// <summary> One body seam's ticked fixes and where its two parts meet (0 keeps the first part, 1 the second). </summary>
    private sealed class BodySeamChoice
    {
        public bool Weld, Normals, Material, Textures;
        public float Meet = 0.5f;
        public float BandCm = NeckSeamFixer.DefaultBand * 100;
    }

    public SkinSeamDialog(OnScreenService onScreen, Configuration config, IPluginLog log, StatusFeed feed, CancellationToken lifetime)
    {
        _onScreen = onScreen;
        _config = config;
        _log = log;
        _feed = feed;
        _lifetime = lifetime;
    }

    /// <summary> The skin seam tools, once the plugin has started them. </summary>
    public NeckSeamService? Service => _neckSeam;

    /// <summary> Set while a measurement, preview, apply or discard runs. </summary>
    public BusyFlag Busy { get; } = new();

    public void Attach(NeckSeamService service) => _neckSeam = service;

    /// <summary> Undoing a skin or neck seam fix from the save history over the measured mods measures again; once. </summary>
    public void AttachHistory(HistoryUndoFlow flow)
    {
        if (_history is not null)
            return;
        _history = flow;
        flow.Finished += OnHistoryFinished;
    }

    public void Detach()
    {
        if (_history is not null)
            _history.Finished -= OnHistoryFinished;
        _history = null;
    }

    // On the framework thread (the flow posts it there), like the draw that reads the flag.
    private void OnHistoryFinished(HistoryEntry entry, HistoryRunResult result)
    {
        if (result.Undone > 0 && entry.Source is (HistorySource.SkinSeam or HistorySource.NeckSeam) &&
            entry.Files.Any(file => _measuredMods.Contains(file.ModDirectory)))
        {
            _neckSeamFix = null;
            _neckSeamOutcome = null;
            _skinSeamRemeasure = true;
        }
    }

    public void Open(OnScreenObject actor)
    {
        _neckSeamActor = actor;
        _neckSeamConfirmApply = false;
        // Opening measures anyway.
        _skinSeamRemeasure = false;
        _openNeckSeamDialog = true;
        _skinSeamIncluded.Clear();
        _skinToneTargetPath = _skinToneBasePath = string.Empty;
        // Mods may have changed since the last look, so every opening measures again.
        MeasureNeckSeam();
    }

    /// <param name="redrawn">Measured by itself after a change that redrew the character: waits for the redraw and keeps what the change did shown.</param>
    private void MeasureNeckSeam(bool redrawn = false)
    {
        if (_neckSeam is not { } service || _neckSeamActor is not { } actor || !Busy.TryEnter())
            return;
        _neckSeamBusyText = "Measuring the skin seams";
        _neckSeamError = string.Empty;
        _neckSeamAnalysis = null;
        if (!redrawn)
        {
            _neckSeamFix = null;
            _neckSeamOutcome = null;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (redrawn)
                    await Task.Delay(RedrawSettleMs, _lifetime).ConfigureAwait(false);
                // Read now: the On Screen list follows a redraw late, or not at all without Automatic refresh.
                var captured = _onScreen.CaptureLocalPlayer(_lifetime);
                for (var waited = 0; waited < LoadWaitMs && (captured is null || !NeckSeamCapture.SkinLoaded(captured.ResourceRoots)); waited += LoadPollMs)
                {
                    await Task.Delay(LoadPollMs, _lifetime).ConfigureAwait(false);
                    captured = _onScreen.CaptureLocalPlayer(_lifetime);
                }
                var current = captured ?? actor;
                _neckSeamActor = current;
                var analysis = await service.AnalyzeAsync(current, _lifetime).ConfigureAwait(false);
                if (analysis.Report is { } report)
                {
                    _neckSeamMorph = report.NeckMorphs.Count > 0;
                    _neckSeamMuscleTone = report.MuscleToneLost;
                    _neckSeamMaterial = report.Material.Any;
                    _neckSeamTextures = report.TexturesDiffer;
                }
                _bodySeamChoices = (analysis.Body?.Seams ?? []).ToDictionary(seam => seam.Kind, seam => new BodySeamChoice
                {
                    Weld = seam.CanWeld, Normals = seam.NormalsDiffer, Material = seam.MaterialDiffers, Textures = seam.TexturesDiffer,
                });
                if (analysis.Tone is { } tone)
                {
                    if (tone.IndexOf(_skinToneTargetPath) is null || tone.IndexOf(_skinToneBasePath) is null)
                    {
                        _skinToneTargetPath = tone.DefaultTarget is { } target ? tone.Parts[target].MaterialPath : string.Empty;
                        _skinToneBasePath = tone.DefaultBase is { } @base ? tone.Parts[@base].MaterialPath : string.Empty;
                    }
                    ResetSkinToneChoices(tone);
                }
                _measuredMods = analysis.Captured.Sources.Values.Where(source => source.IsModFile)
                    .Select(source => source.ModDirectory).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _neckSeamAnalysis = analysis;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not measure the skin seams.");
                _neckSeamError = error.Message;
            }
            finally { Busy.Exit(); }
        });
    }

    /// <summary> The fixes ticked across the ticked seams, one line each, for the create button's tooltip; empty when none is. </summary>
    private List<string> SelectedSkinSeamFixes(NeckSeamAnalysis analysis)
    {
        var lines = new List<string>();
        if (analysis.Report is { } report && SeamIncluded(NeckTab))
        {
            if (_neckSeamMorph && report.NeckMorphs.Count > 0) lines.Add("Neck: add connection data to the face model");
            if (_neckSeamMuscleTone && report.MuscleToneLost) lines.Add("Neck: match the face's muscle tone to the body");
            if (_neckSeamMaterial && report.Material.Any) lines.Add("Neck: bring the skin settings together");
            if (_neckSeamTextures && report.TexturesDiffer) lines.Add("Neck: blend the face textures into the body");
        }
        foreach (var seam in analysis.Body?.Seams ?? [])
        {
            if (!SeamIncluded(seam.Title) || !_bodySeamChoices.TryGetValue(seam.Kind, out var choice))
                continue;
            if (choice.Weld && seam.CanWeld) lines.Add($"{seam.Title}: close the gap between the edges");
            if (choice.Normals && seam.NormalsDiffer) lines.Add($"{seam.Title}: match the vertex normals");
            if (choice.Material && seam.MaterialDiffers) lines.Add($"{seam.Title}: bring the skin materials together");
            if (choice.Textures && seam.TexturesDiffer) lines.Add($"{seam.Title}: blend the skin textures");
        }
        if (SeamIncluded(ToneTab) && SkinToneOptions(analysis) is { } tone && analysis.Tone is { } toneReport &&
            toneReport.IndexOf(tone.TargetPath) is { } target && toneReport.IndexOf(tone.BasePath) is { } @base)
        {
            string changed = toneReport.Parts[target].Short, matched = toneReport.Parts[@base].Short;
            if (tone.Colour) lines.Add($"Skin tone: match the {changed} colour to the {matched}");
            if (tone.Influence) lines.Add($"Skin tone: match the {changed} skin tone influence to the {matched}");
            if (tone.Shine) lines.Add($"Skin tone: match the {changed} shine to the {matched}");
            if (tone.Settings) lines.Add($"Skin tone: match the {changed} material settings to the {matched}");
        }
        return lines;
    }

    /// <summary> The tone match's picks as indices into the measured skin materials; -1 when not picked or no longer drawn. </summary>
    private (int Target, int Base) SkinToneSelection(SkinToneReport report)
        => (report.IndexOf(_skinToneTargetPath) ?? -1, report.IndexOf(_skinToneBasePath) ?? -1);

    /// <summary> The picked pair compared, or null when the picks don't make a pair. </summary>
    private SkinToneComparison? PickedSkinTone(NeckSeamAnalysis analysis)
        => analysis.Tone is { } report && SkinToneSelection(report) is var (target, @base) && target >= 0 && @base >= 0 && target != @base
            ? report.Compare(target, @base)
            : null;

    /// <summary> Ticks every part of the match that differs for the picked pair. </summary>
    private void ResetSkinToneChoices(SkinToneReport report)
    {
        var (target, @base) = SkinToneSelection(report);
        if (target < 0 || @base < 0 || target == @base)
        {
            _skinToneColour = _skinToneInfluence = _skinToneShine = _skinToneSettings = false;
            return;
        }
        var comparison = report.Compare(target, @base);
        _skinToneColour = comparison.ColourDiffers;
        _skinToneInfluence = comparison.InfluenceDiffers;
        _skinToneShine = comparison.ShineDiffers;
        _skinToneSettings = comparison.Settings(_skinToneInfluence).Any;
    }

    /// <summary> The ticked parts of the tone match that change something, or null when none does. </summary>
    private SkinToneFixOptions? SkinToneOptions(NeckSeamAnalysis analysis)
    {
        if (PickedSkinTone(analysis) is not { } comparison)
            return null;
        var options = new SkinToneFixOptions(comparison.Target.MaterialPath, comparison.Base.MaterialPath,
            _skinToneColour && comparison.ColourDiffers, _skinToneInfluence && comparison.InfluenceDiffers, _skinToneShine && comparison.ShineDiffers,
            _skinToneSettings && comparison.Settings(_skinToneInfluence && comparison.InfluenceDiffers).Any);
        return options.Any ? options : null;
    }

    private void CreateNeckSeamPreview()
    {
        if (_neckSeam is not { } service || _neckSeamAnalysis is not { } analysis || !Busy.TryEnter())
            return;
        _neckSeamBusyText = "Building the fixed files";
        _neckSeamError = string.Empty;
        _neckSeamOutcome = null;
        var neck = analysis.Report is not null && SeamIncluded(NeckTab) && (_neckSeamMorph || _neckSeamMuscleTone || _neckSeamMaterial || _neckSeamTextures)
            ? new NeckSeamFixOptions(_neckSeamMorph, _neckSeamMaterial, _neckSeamTextures, _neckSeamBandCm / 100f, _neckSeamMeet, _neckSeamMuscleTone)
            : null;
        var body = _bodySeamChoices.Where(p => SeamIncluded(BodySeamAnalyzer.Title(p.Key)) && (p.Value.Weld || p.Value.Normals || p.Value.Material || p.Value.Textures))
            .ToDictionary(p => p.Key, p => new BodySeamFixOptions(p.Value.Weld, p.Value.Normals, p.Value.Material, p.Value.Textures, p.Value.BandCm / 100f, p.Value.Meet));
        var tone = SeamIncluded(ToneTab) ? SkinToneOptions(analysis) : null;
        _ = Task.Run(async () =>
        {
            try
            {
                var fix = await NeckSeamService.BuildFixAsync(analysis, neck, body, tone, _lifetime).ConfigureAwait(false);
                _neckSeamFix = fix;
                _neckSeamBusyText = "Creating the preview mod";
                var (_, outcome) = await service.CreatePreviewAsync(analysis, fix, _lifetime).ConfigureAwait(false);
                ReportNeckSeam(outcome);
                _skinSeamRemeasure = true;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not create the skin seam preview.");
                _neckSeamError = error.Message;
            }
            finally { Busy.Exit(); }
        });
    }

    private void FinishNeckSeamPreview(NeckSeamPreview preview, bool apply)
    {
        if (_neckSeam is not { } service || !Busy.TryEnter())
            return;
        _neckSeamBusyText = apply ? "Writing the fix into your mods" : "Removing the preview mod";
        _neckSeamError = string.Empty;
        _neckSeamOutcome = null;
        _neckSeamConfirmApply = false;
        _ = Task.Run(async () =>
        {
            try
            {
                ReportNeckSeam(apply ? await service.ApplyAsync(preview).ConfigureAwait(false) : await service.DiscardAsync(preview).ConfigureAwait(false));
                _neckSeamAnalysis = null;
                _neckSeamFix = null;
                _skinSeamRemeasure = true;
            }
            catch (Exception error)
            {
                _log.Warning(error, apply ? "Could not apply the skin seam fix." : "Could not discard the skin seam preview.");
                _neckSeamError = error.Message;
            }
            finally { Busy.Exit(); }
        });
    }

    private void ReportNeckSeam(NeckSeamOutcome outcome)
    {
        _neckSeamOutcome = outcome;
        _feed.SetStatus(OutcomeText(outcome), outcome.Warnings.Count == 0 ? FeedbackSeverity.Success : FeedbackSeverity.Warning);
    }

    private static string OutcomeText(NeckSeamOutcome outcome)
        => outcome.Warnings.Count == 0 ? outcome.Message : outcome.Message + " " + string.Join(" ", outcome.Warnings);

    public void Draw()
    {
        if (_openNeckSeamDialog)
        {
            _openNeckSeamDialog = false;
            ImGui.OpenPopup(NeckSeamDialog);
        }
        ImGui.SetNextWindowSize(Theme.Scaled(780, 680), ImGuiCond.Appearing);
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(560, 380), Theme.Scaled(1100, 1000));
        var open = true;
        if (!ImGui.BeginPopupModal(NeckSeamDialog, ref open))
            return;
        try
        {
            if (!open)
            {
                ImGui.CloseCurrentPopup();
                return;
            }
            DrawNeckSeamContent();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawNeckSeamContent()
    {
        if (_skinSeamRemeasure && !Busy.IsBusy)
        {
            _skinSeamRemeasure = false;
            MeasureNeckSeam(redrawn: true);
        }
        var busy = Busy.IsBusy;
        var actor = _neckSeamActor;
        var analysis = _neckSeamAnalysis;
        var preview = actor is null ? null : _neckSeam?.PreviewFor(actor.Name);
        ImGui.TextColored(Theme.Text, actor?.Name ?? "Character");
        Lu.HintWrapped("Compares the skin where your character's models meet: neck, wrists, waist and ankles.");

        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        using (var body = ImRaii.Child("##neck-seam-body", new Vector2(0, -footer), false))
        {
            if (body.Success)
            {
                if (busy)
                {
                    Lu.Spinner();
                    ImGui.SameLine();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(Theme.Muted, _neckSeamBusyText);
                }
                if (_neckSeamError.Length > 0)
                    Lu.Banner("##neck-seam-error", LinkUi.Severity.Error, _neckSeamError);
                if (_neckSeamOutcome is { } outcome)
                    Lu.Banner("##neck-seam-outcome", outcome.Warnings.Count == 0 ? LinkUi.Severity.Success : LinkUi.Severity.Warning, OutcomeText(outcome));
                if (preview is not null)
                    DrawNeckSeamPreview(preview, busy);
                if (analysis is not null)
                    DrawSkinSeamTabs(analysis, fixing: preview is null && analysis.PreviewSources.Count == 0);
            }
        }

        using (ImRaii.Disabled(busy || actor is null))
        {
            if (ImGui.Button("Measure again"))
                MeasureNeckSeam();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Re-measure using your character's current files, including any active preview mod.");
        if (analysis is not null && preview is null && analysis.PreviewSources.Count == 0)
        {
            ImGui.SameLine();
            var selected = SelectedSkinSeamFixes(analysis);
            using (ImRaii.Disabled(busy || selected.Count == 0))
            {
                if (ImGui.Button("Create preview mod"))
                    CreateNeckSeamPreview();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(selected.Count == 0
                    ? "Tick a seam and at least one fix in its tab first."
                    : "Puts the fixed files in a new Penumbra mod for this character. Your mods stay unchanged until you apply the fix.\n\n" +
                      string.Join("\n", selected.Select(line => "• " + line)));
            var fixing = new[] { NeckTab }.Concat(BodySeamAnalyzer.Kinds.Select(BodySeamAnalyzer.Title)).Append(ToneTab).Where(SeamIncluded).ToList();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, fixing.Count == 0 ? "No seam ticked" : "Fixing: " + string.Join(", ", fixing));
        }
        ImGui.SameLine();
        var closeWidth = ImGui.CalcTextSize("Close").X + ImGui.GetStyle().FramePadding.X * 2;
        ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - closeWidth);
        if (ImGui.Button("Close"))
            ImGui.CloseCurrentPopup();
    }

    private void DrawNeckSeamPreview(NeckSeamPreview preview, bool busy)
    {
        Lu.Banner("##neck-seam-preview", LinkUi.Severity.Info, NeckSeamViews.PreviewLine(preview));
        foreach (var change in preview.Changes)
            Lu.HintWrapped("• " + change);
        if (_neckSeamFix is { } fix)
        {
            if (fix.Neck is { } neck)
                foreach (var line in NeckSeamViews.Expected(neck))
                    Lu.HintWrapped("• Neck: " + line);
            if (fix.Body is { } body)
                foreach (var line in NeckSeamViews.Expected(body))
                    Lu.HintWrapped("• " + line);
            if (fix.Tone is { } tone)
                foreach (var line in tone.Expected)
                    Lu.HintWrapped("• Skin tone: " + line);
        }
        ImGui.Spacing();
        using (ImRaii.Disabled(busy))
        {
            if (!_neckSeamConfirmApply)
            {
                if (ImGui.Button("Apply to my mods"))
                    _neckSeamConfirmApply = true;
                ImGui.SameLine();
                if (ImGui.Button("Discard preview"))
                    FinishNeckSeamPreview(preview, apply: false);
            }
            else
            {
                Lu.SectionHeader("Apply the fix", $"backups are kept for {_config.CacheRetentionDays} days");
                foreach (var line in NeckSeamViews.ApplyLines(preview))
                    Lu.HintWrapped("• " + line);
                if (NeckSeamViews.ModelWarning(preview) is { } models)
                    Lu.HintWrapped(models);
                Lu.HintWrapped("Every character, option and collection that uses these files changes too. The preview mod is removed afterwards.");
                using (ImRaii.PushColor(ImGuiCol.Button, Theme.WithAlpha(Theme.Important, .45f)))
                {
                    if (ImGui.Button("Apply"))
                        FinishNeckSeamPreview(preview, apply: true);
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##neck-seam-apply"))
                    _neckSeamConfirmApply = false;
            }
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
    }

    /// <summary> One tab per seam; a tab's label shows how many of its findings need a look, in the colour of the worst. </summary>
    private void DrawSkinSeamTabs(NeckSeamAnalysis analysis, bool fixing)
    {
        using var tabs = ImRaii.TabBar("##skin-seams");
        if (!tabs.Success)
            return;
        SkinSeamTab(NeckTab, analysis.Report?.Findings, () => DrawNeckSeamTab(analysis, fixing));
        foreach (var kind in BodySeamAnalyzer.Kinds)
        {
            var seam = analysis.Body?.Seam(kind);
            SkinSeamTab(BodySeamAnalyzer.Title(kind), seam?.Findings, () => DrawBodySeamTab(analysis, kind, seam, fixing));
        }
        SkinSeamTab(ToneTab, PickedSkinTone(analysis)?.Findings, () => DrawSkinToneTab(analysis, fixing));
    }

    /// <summary>
    /// The skin tone match: two pickers of the skin materials the character draws (grouped by mod), the
    /// pair compared where they touch, and the ticks for what the match changes on the first one.
    /// </summary>
    private void DrawSkinToneTab(NeckSeamAnalysis analysis, bool fixing)
    {
        if (analysis.Tone is not { } report)
        {
            Lu.HintWrapped("The skin tones weren't measured: " + analysis.ToneError);
            return;
        }
        Lu.HintWrapped("Matches one skin part's tone to another, such as a face mod's ears to the face.");
        if (report.Parts.Count < 2)
        {
            Lu.HintWrapped("Your character uses fewer than two skin materials, so there is nothing to match.");
            return;
        }
        ImGui.Spacing();
        var (target, @base) = SkinToneSelection(report);
        var changed = SkinToneCombo("Change", "##skin-tone-target", report, ref target,
            "The skin material to adjust.");
        changed |= SkinToneCombo("To match", "##skin-tone-base", report, ref @base, "The skin material to match. It stays unchanged.");
        if (changed)
        {
            _skinToneTargetPath = target >= 0 ? report.Parts[target].MaterialPath : string.Empty;
            _skinToneBasePath = @base >= 0 ? report.Parts[@base].MaterialPath : string.Empty;
            ResetSkinToneChoices(report);
        }
        if (target < 0 || @base < 0)
        {
            Lu.HintWrapped("Pick the skin to change and the skin to match.");
            return;
        }
        if (target == @base)
        {
            Lu.HintWrapped("Pick two different skin materials.");
            return;
        }

        var comparison = report.Compare(target, @base);
        ImGui.Spacing();
        var (accent, _, icon) = Theme.Severity(NeckSeamViews.Feedback(comparison.Worst));
        ImGui.TextColored(accent, icon);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Text, NeckSeamViews.ToneSummary(comparison));
        Lu.HintWrapped(NeckSeamViews.ToneWhere(comparison));
        if (comparison.TargetSample.Colour is { } targetColour && comparison.BaseSample.Colour is { } baseColour)
        {
            ToneSwatch("##tone-target", targetColour, $"The {comparison.TargetName}'s diffuse: {SkinToneComparison.Rgb(targetColour)}");
            ImGui.SameLine(0, Theme.Gap);
            ToneSwatch("##tone-base", baseColour, $"The {comparison.BaseName}'s diffuse: {SkinToneComparison.Rgb(baseColour)}");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, $"{comparison.TargetName} · {comparison.BaseName} (diffuse only, before your skin colour and lighting)");
        }
        ImGui.Spacing();
        DrawSeamFindings("##skin-tone-findings", comparison.Findings, comparison.Target.Column, comparison.Base.Column);

        if (!fixing)
            return;
        ImGui.Spacing();
        Lu.SectionHeader("Fix");
        if (!comparison.AnyFix)
        {
            Lu.HintWrapped("Nothing here can be fixed automatically.");
            return;
        }
        string t = comparison.TargetName, b = comparison.BaseName;
        using var include = IncludeSeam(ToneTab,
            $"Adds the ticked fixes to the preview mod. Off by default, as they change the {t} material for everything that uses it.");
        FixOption("Match the colour##tone-colour", ref _skinToneColour, comparison.ColourDiffers,
            $"Tints the {t}'s diffuse to match the {b}'s colour. Shading and detail stay.");
        FixOption("Match the skin tone influence##tone-influence", ref _skinToneInfluence, comparison.InfluenceDiffers,
            $"Matches the {t}'s normal map blue channel to the {b}'s, so your skin colour tints both alike.");
        FixOption("Match the shine##tone-shine", ref _skinToneShine, comparison.ShineDiffers,
            $"Copies the {b}'s specular, roughness and subsurface values to the {t}.");
        FixOption("Match the material settings##tone-settings", ref _skinToneSettings, comparison.Settings(_skinToneInfluence).Any,
            $"Copies the {b}'s colour multiplier, pore tile (where shown) and other skin settings to the {t}.");
        using (ImRaii.PushIndent())
            foreach (var line in NeckSeamViews.TonePlan(comparison, _skinToneColour, _skinToneInfluence, _skinToneShine, _skinToneSettings))
                Lu.HintWrapped("• " + line);
    }

    /// <summary> A labelled picker of the measured skin materials, grouped under the mods they come from. Returns whether the pick changed. </summary>
    private static bool SkinToneCombo(string label, string id, SkinToneReport report, ref int selected, string tooltip)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, label);
        ImGui.SameLine(Theme.Scaled(90));
        ImGui.SetNextItemWidth(Math.Min(Theme.Scaled(520), ImGui.GetContentRegionAvail().X));
        var preview = selected >= 0 && selected < report.Parts.Count ? $"{report.Parts[selected].Mod} · {report.Parts[selected].Label}" : "Pick a skin material";
        var changed = false;
        using (var combo = ImRaii.Combo(id, preview))
        {
            if (!combo.Success)
            {
                // The wheel follows the list as shown: grouped by mod.
                if (LinkUi.ComboWheel.Steps() is var steps and not 0 && report.Parts.Count > 0)
                {
                    var order = report.Parts.Select((part, index) => (Part: part, Index: index)).GroupBy(p => p.Part.Mod, StringComparer.Ordinal)
                        .SelectMany(group => group.Select(p => p.Index)).ToList();
                    var next = LinkUi.ComboWheel.Pick(order, selected, steps);
                    changed = next != selected;
                    selected = next;
                }
            }
            else
                foreach (var group in report.Parts.Select((part, index) => (Part: part, Index: index)).GroupBy(p => p.Part.Mod, StringComparer.Ordinal))
                {
                    ImGui.TextColored(Theme.Muted, group.Key);
                    using var indent = ImRaii.PushIndent();
                    foreach (var (part, index) in group)
                    {
                        if (ImGui.Selectable($"{part.Label}##{id}-{index}", index == selected))
                        {
                            changed = index != selected;
                            selected = index;
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(NeckSeamViews.PartTooltip(part));
                    }
                }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        return changed;
    }

    private static void ToneSwatch(string id, Vector3 colour, string tooltip)
    {
        ImGui.ColorButton(id, new Vector4(colour, 1), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, new Vector2(ImGui.GetFrameHeight()));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
    }

    private static void SkinSeamTab(string title, IReadOnlyList<NeckSeamFinding>? findings, Action draw)
    {
        var worst = findings is { Count: > 0 } ? findings.Max(f => f.Severity) : NeckSeamSeverity.Ok;
        bool open;
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Severity(NeckSeamViews.Feedback(worst)).Accent, worst is NeckSeamSeverity.Problem or NeckSeamSeverity.Warning))
            open = ImGui.BeginTabItem(NeckSeamViews.TabLabel(title, findings));
        if (!open)
            return;
        ImGui.Spacing();
        draw();
        ImGui.EndTabItem();
    }

    private void DrawNeckSeamTab(NeckSeamAnalysis analysis, bool fixing)
    {
        if (analysis.Report is not { } report)
        {
            Lu.HintWrapped("The neck wasn't measured: " + analysis.NeckError);
            return;
        }
        var (accent, _, icon) = Theme.Severity(NeckSeamViews.Feedback(report.Worst));
        ImGui.TextColored(accent, icon);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Text, NeckSeamViews.Summary(report));
        Lu.HintWrapped($"Face: {report.FaceModelPath} · Body: {report.BodyModelPath} · {report.BodyMaterialPath}");
        ImGui.Spacing();
        DrawSeamFindings("##neck-seam-findings", report.Findings, "Face", "Body");

        if (!fixing)
            return;
        ImGui.Spacing();
        Lu.SectionHeader("Fix");
        if (!report.AnyFix)
        {
            Lu.HintWrapped("Nothing here can be fixed automatically.");
            return;
        }
        using var include = IncludeSeam(NeckTab, "Adds the ticked neck fixes to the preview mod.");
        FixOption("Add neck connection data to the face model", ref _neckSeamMorph, report.NeckMorphs.Count > 0,
            $"Adds {report.NeckMorphs.Count} connection vertices from the face's neck edge, so the game joins the body's edge to the face.");
        FixOption("Match the face's muscle tone to the body", ref _neckSeamMuscleTone, report.MuscleToneLost,
            "Removes the seam that shows when the muscle slider isn't at 100.");
        FixOption("Bring the face and body skin settings together", ref _neckSeamMaterial, report.Material.Any,
            "Matches the skin detail and other skin settings of the face and body.");
        if (report.Material.Any)
        {
            using var indent = ImRaii.PushIndent();
            using var disabled = ImRaii.Disabled(!_neckSeamMaterial);
            MeetSlider("##neck-seam-meet", ref _neckSeamMeet, "face", "body",
                "Left changes only the body, right only the face, middle moves both halfway.");
            foreach (var line in NeckSeamViews.MaterialPlan(report.Material, _neckSeamMeet))
                Lu.HintWrapped("• " + line);
        }
        FixOption("Blend the face textures into the body at the neck", ref _neckSeamTextures, report.TexturesDiffer,
            "Shifts the face's colour, mask and normal map towards the body's values at the seam, fading out above it.");
        if (report.TexturesDiffer)
        {
            using var indent = ImRaii.PushIndent();
            using var disabled = ImRaii.Disabled(!_neckSeamTextures);
            ImGui.SetNextItemWidth(Theme.Scaled(220));
            ImGui.SliderFloat("Blend height##neck-seam-band", ref _neckSeamBandCm, 0.5f, 6f, "%.1f cm");
        }
    }

    private void DrawBodySeamTab(NeckSeamAnalysis analysis, BodySeamKind kind, BodySeam? seam, bool fixing)
    {
        if (seam is null)
        {
            Lu.HintWrapped(analysis.Body?.Notes.GetValueOrDefault(kind) ??
                                (analysis.BodyError.Length > 0 ? "The body seams weren't measured: " + analysis.BodyError : "Not measured."));
            return;
        }
        string first = seam.A.Label.ToLowerInvariant(), second = seam.B.Label.ToLowerInvariant();
        var (accent, _, icon) = Theme.Severity(NeckSeamViews.Feedback(seam.Worst));
        ImGui.TextColored(accent, icon);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Text, NeckSeamViews.BodySummary(seam));
        Lu.HintWrapped($"{seam.A.Label}: {seam.A.ModelPath} · {seam.B.Label}: {seam.B.ModelPath}");
        ImGui.Spacing();
        DrawSeamFindings($"##body-seam-findings-{kind}", seam.Findings, seam.A.Label, seam.B.Label);

        if (!fixing)
            return;
        ImGui.Spacing();
        Lu.SectionHeader("Fix");
        if (!seam.AnyFix || !_bodySeamChoices.TryGetValue(kind, out var choice))
        {
            Lu.HintWrapped("Nothing here can be fixed automatically.");
            return;
        }
        using var include = IncludeSeam(seam.Title,
            $"Adds the {BodySeamAnalyzer.Of(seam.Title.ToLowerInvariant())} ticked fixes to the preview mod. Off by default, as they change the " +
            $"{BodySeamAnalyzer.Of(first)} and the {BodySeamAnalyzer.Of(second)} models and their shared skin textures for every outfit that uses them.");
        FixOption($"Close the gap between the edges##weld-{kind}", ref choice.Weld, seam.CanWeld,
            seam.Chains.Any(c => c.Overlap)
                ? "Moves the edges together so no crease forms."
                : "Moves the two parts' edges together so no crease forms.");
        FixOption($"Match the vertex normals along the edges##normals-{kind}", ref choice.Normals, seam.NormalsDiffer,
            "Gives both edges the same vertex normals so lighting flows smoothly across the seam.");
        FixOption($"Bring the two skin materials together##material-{kind}", ref choice.Material, seam.MaterialDiffers,
            $"Matches the skin detail and other skin settings of the {first} and {second}.");
        if (seam.Material is { Any: true } match && choice.Material)
        {
            using var indent = ImRaii.PushIndent();
            foreach (var line in NeckSeamViews.MaterialPlan(match, choice.Meet, first, second))
                Lu.HintWrapped("• " + line);
        }
        FixOption($"Blend the skin textures across the seam##textures-{kind}", ref choice.Textures, seam.TexturesDiffer,
            "Shifts both parts' colour, mask and normal map towards each other at the seam, fading out away from it.");
        if (seam.TexturesDiffer)
        {
            using var indent = ImRaii.PushIndent();
            using var disabled = ImRaii.Disabled(!choice.Textures);
            ImGui.SetNextItemWidth(Theme.Scaled(220));
            ImGui.SliderFloat($"Blend width##band-{kind}", ref choice.BandCm, 0.5f, 6f, "%.1f cm");
        }
        using (ImRaii.Disabled(!(choice.Weld && seam.CanWeld || choice.Normals && seam.NormalsDiffer || choice.Material && seam.MaterialDiffers ||
                                   choice.Textures && seam.TexturesDiffer)))
            MeetSlider($"##meet-{kind}", ref choice.Meet, first, second,
                $"Left changes only the {second}, right only the {first}, middle moves both halfway.");
        if (choice.Weld && seam.CanWeld || choice.Normals && seam.NormalsDiffer)
            Lu.HintWrapped("Changing a model changes it for every character and outfit that uses it.");
    }

    /// <summary>
    /// The seam's tick ("Fix the wrists"), then its fix options indented and switched off until it is
    /// ticked. Dispose the result after the options.
    /// </summary>
    private IDisposable IncludeSeam(string title, string help)
    {
        var included = SeamIncluded(title);
        if (Lu.Checkbox($"Fix the {title.ToLowerInvariant()}##include-{title}", ref included))
            _skinSeamIncluded[title] = included;
        ImGui.SameLine(0, Theme.Gap);
        Lu.HelpTip(help);
        return new SeamOptions(ImRaii.PushIndent(), ImRaii.Disabled(!included));
    }

    private sealed class SeamOptions(IDisposable indent, IDisposable disabled) : IDisposable
    {
        public void Dispose()
        {
            disabled.Dispose();
            indent.Dispose();
        }
    }

    /// <summary> The meeting point slider between two labelled ends: left changes only the second side, right only the first. </summary>
    private static void MeetSlider(string id, ref float meet, string first, string second, string tooltip)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Adjust " + second);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(260));
        ImGui.SliderFloat(id, ref meet, 0f, 1f, NeckSeamViews.MeetLabel(meet, first, second));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Adjust " + first);
    }

    /// <summary> A findings table: the check, the value on each side, and the finding's detail on hover. </summary>
    private static void DrawSeamFindings(string id, IReadOnlyList<NeckSeamFinding> findings, string first, string second)
    {
        using (var table = ImRaii.Table(id, 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("Check", ImGuiTableColumnFlags.WidthStretch, .46f);
                ImGui.TableSetupColumn(first, ImGuiTableColumnFlags.WidthStretch, .27f);
                ImGui.TableSetupColumn(second, ImGuiTableColumnFlags.WidthStretch, .27f);
                ImGui.TableHeadersRow();
                foreach (var finding in findings)
                {
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    var (colour, _, glyph) = Theme.Severity(NeckSeamViews.Feedback(finding.Severity));
                    ImGui.TextColored(colour, glyph);
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.TextUnformatted(finding.Title);
                    var hovered = ImGui.IsItemHovered();
                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextColored(Theme.Label, finding.Face);
                    hovered |= ImGui.IsItemHovered();
                    ImGui.TableSetColumnIndex(2);
                    ImGui.TextColored(Theme.Label, finding.Body);
                    hovered |= ImGui.IsItemHovered();
                    if (hovered && finding.Detail.Length > 0)
                    {
                        using var tooltip = ImRaii.Tooltip();
                        using var wrap = ImRaii.TextWrapPos(Theme.Scaled(460));
                        ImGui.TextUnformatted(finding.Detail);
                    }
                }
            }
        }
        Lu.Hint("Hover over a row to see what it measures.");
    }

    private static void FixOption(string label, ref bool value, bool available, string help)
    {
        using (ImRaii.Disabled(!available))
        {
            var shown = value && available;
            if (Lu.Checkbox(label, ref shown))
                value = shown;
        }
        ImGui.SameLine(0, Theme.Gap);
        Lu.HelpTip(available ? help : "Not needed: this part already matches.");
    }
}
