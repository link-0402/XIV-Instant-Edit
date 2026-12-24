using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// The right end of the status bar: whether the mod has everything set up here — up to date, about
/// to be written, being written, or waiting on a choice — and, opened, what the last update did and
/// the files changed elsewhere to decide on. There is no build to start: changes are written into
/// the mod as they are made.
/// </summary>
internal sealed class SyncStatus
{
    private const string PopupId = "##StudioSyncPopup";
    private const string OverwriteAllId = "Overwrite external changes?##StudioOverwriteAll";

    private readonly StudioHost _host;
    private readonly ModSession _session;
    private readonly ModSync _sync;
    private readonly Func<int> _notSaved;
    private bool _everything;

    /// <param name="notSaved">How many builder items have parts held back from saving.</param>
    public SyncStatus(StudioHost host, ModSession session, ModSync sync, Func<int> notSaved)
    {
        _host  = host;
        _session = session;
        _sync    = sync;
        _notSaved = notSaved;
    }

    /// <summary>How wide the status is drawn, for laying out what sits beside it.</summary>
    public static float Width => Theme.S(210);

    /// <summary>The status, right-aligned in the status bar; a click opens the details.</summary>
    public void Draw()
    {
        Lu.AlignRight(Width);
        bool open;
        var state = _sync.State;
        if (state == SyncState.Writing && _sync.Running is { } job)
        {
            var progress = job.Progress;
            ImGui.ProgressBar(progress.Fraction, new Vector2(Width, 0), "Updating the mod");
            open = ImGui.IsItemClicked();
            Lu.Tooltip($"{progress.Current}\n\nChanges are written into the mod as you make them.");
        }
        else
        {
            var (icon, color, text, help) = Describe(state);
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
            open = Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(icon, text, new Vector2(Width, 0));
            ImGui.PopStyleColor(2);
            Lu.Tooltip(help);
        }

        if (open)
            ImGui.OpenPopup(PopupId);
        DrawPopup();
    }

    private (FontAwesomeIcon Icon, Vector4 Color, string Text, string Help) Describe(SyncState state)
    {
        var report = _sync.LastReport;
        int notSaved = _notSaved();
        return state switch
        {
            SyncState.UpToDate when notSaved > 0
                                => (FontAwesomeIcon.ExclamationTriangle, Theme.Warn, notSaved == 1 ? "1 item not saved" : $"{notSaved} items not saved",
                                    "Fix the problems to save."),
            SyncState.Waiting   => (FontAwesomeIcon.Clock, Theme.Muted, "Changes waiting",
                                    "Saved shortly after you stop editing."),
            SyncState.Writing   => (FontAwesomeIcon.Sync, Theme.Muted, "Updating the mod", "Writing your changes into the mod."),
            SyncState.Conflicts => (FontAwesomeIcon.ExclamationTriangle, Theme.Warn, $"{_sync.Conflicts.Count} changed elsewhere",
                                    "Some files were also changed elsewhere, such as in Penumbra. Click to choose what to keep."),
            SyncState.Failed    => (FontAwesomeIcon.TimesCircle, Theme.Bad, "Update failed",
                                    $"{report?.Summary()}\n\nClick for details."),
            SyncState.UpToDate when report is { Failed: > 0 } r
                                => (FontAwesomeIcon.ExclamationTriangle, Theme.Warn, $"Up to date · {r.Failed} failed",
                                    "Everything else is in the mod. Click to see what could not be written."),
            SyncState.UpToDate  => (FontAwesomeIcon.CheckCircle, Theme.Good, "Mod up to date",
                                    "Everything is in the mod."),
            _                   => (FontAwesomeIcon.Hourglass, Theme.Faint, "Reading the mod", "Reading the mod."),
        };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Details
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawPopup()
    {
        ImGui.SetNextWindowSizeConstraints(new Vector2(Theme.S(460), 0), new Vector2(Theme.S(760), Theme.S(620)));
        if (!ImGui.BeginPopup(PopupId))
            return;

        var (icon, color, text, _) = Describe(_sync.State);
        Lu.Icon(icon, color);
        ImGui.SameLine();
        ImGui.TextColored(color, _sync.State == SyncState.Writing && _sync.Running is { } job ? $"Updating the mod — {job.Progress.Current}" : text);
        ImGui.Separator();

        DrawConflicts();
        Confirm.Modal(OverwriteAllId, () => ImGui.TextUnformatted($"Overwrite {_sync.Conflicts.Count} external change(s) with your setup here?"),
            "Overwrite", () => _sync.ResolveAll(ConflictChoice.UseMine), danger: true);
        DrawLastUpdate();

        ImGui.Spacing();
        ImGui.Separator();
        if (Lu.IconTextButton(FontAwesomeIcon.Redo, "Redraw your character"))
            _host.RedrawPlayer();
        Lu.Tooltip("Redraws you, your mount, minion and summons.");
        ImGui.SameLine();
        var project = _session.Project;
        using (Lu.Disabled(project == null || !_host.PenumbraIpc.IsAvailable))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.SyncAlt, "Reload in Penumbra") && project != null)
                _host.PenumbraIpc.ReloadMod(project.FolderName);
        }
        Lu.Tooltip("Reloads the mod in Penumbra.");
        ImGui.EndPopup();
    }

    private void DrawConflicts()
    {
        var conflicts = _sync.Conflicts.ToList();
        if (conflicts.Count == 0)
            return;

        ImGui.Spacing();
        Lu.SectionHeader($"Changed elsewhere ({conflicts.Count})");
        Lu.Tooltip("These files were changed both here and outside XIV Instant Edit. Choose which to keep.");
        Lu.HintWrapped("Overwrite each external change with your setup, or keep it.");

        float buttons = Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Check, NodeActions.UseSetupHere)
                      + Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Undo, NodeActions.KeepExternalChange)
                      + ImGui.GetStyle().ItemSpacing.X;
        float height = Math.Min(conflicts.Count, 6) * (ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing()) + Theme.S(4);
        if (ImGui.BeginChild("##conflicts", new Vector2(Math.Max(Theme.S(440), ImGui.GetContentRegionAvail().X), height), false))
        {
            for (int i = 0; i < conflicts.Count; i++)
            {
                var conflict = conflicts[i];
                ImGui.PushID(i);
                ImGui.AlignTextToFramePadding();
                if (ImGui.Selectable($"{conflict.Label}##go", false, ImGuiSelectableFlags.None,
                        new Vector2(ImGui.GetContentRegionAvail().X - buttons - ImGui.GetStyle().ItemSpacing.X, 0)))
                    Go(conflict.Source, conflict.GamePath, conflict.Option.Serialize());
                Lu.Tooltip($"{conflict.GamePath}\n{conflict.RelPath}\n\nClick to go to it.");
                ImGui.SameLine();
                if (Lu.IconTextButton(FontAwesomeIcon.Check, NodeActions.UseSetupHere))
                    _sync.Resolve(conflict, ConflictChoice.UseMine);
                Lu.Tooltip(NodeActions.UseSetupHereHelp);
                ImGui.SameLine();
                if (Lu.IconTextButton(FontAwesomeIcon.Undo, NodeActions.KeepExternalChange))
                    _sync.Resolve(conflict, ConflictChoice.KeepTheirs);
                Lu.Tooltip(NodeActions.KeepExternalChangeHelp);
                ImGui.TextColored(Theme.Muted, ResourceStyle.Fit(conflict.Reason, ImGui.GetContentRegionAvail().X));
                Lu.Tooltip(conflict.Reason);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();

        if (conflicts.Count > 1)
        {
            if (Lu.IconTextButton(FontAwesomeIcon.CheckDouble, $"{NodeActions.UseSetupHere} for all"))
                ImGui.OpenPopup(OverwriteAllId);
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, $"{NodeActions.KeepExternalChange} for all"))
                _sync.ResolveAll(ConflictChoice.KeepTheirs);
        }
    }

    private void DrawLastUpdate()
    {
        var report = _sync.LastReport;
        ImGui.Spacing();
        Lu.SectionHeader("Last update");
        if (report == null)
        {
            Lu.Hint("Nothing written since the mod was opened.");
            return;
        }

        var ago = DateTime.UtcNow - report.FinishedAt;
        var when = ago.TotalSeconds < 60 ? "just now" : ago.TotalMinutes < 60 ? $"{(int)ago.TotalMinutes} min ago" : report.FinishedAt.ToLocalTime().ToString("t");
        ImGui.PushStyleColor(ImGuiCol.Text, report.FatalError != null || report.Failed > 0 ? Theme.Bad
                                           : report.Conflicts.Count > 0 || report.Skipped > 0 ? Theme.Warn
                                           : Theme.Muted);
        ImGui.TextWrapped($"{when}: {report.Summary()}");
        ImGui.PopStyleColor();
        if (report.Unchanged > 0)
            ImGui.TextColored(Theme.Faint, $"{report.Unchanged} file(s) were already up to date.");
        if (report.ReloadResult is { } reload && reload is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            ImGui.TextColored(Theme.Warn, $"Penumbra did not reload the mod ({reload}). Reload it in Penumbra.");

        if (report.FatalError != null && Lu.IconTextButton(FontAwesomeIcon.Redo, "Try again"))
            _sync.Retry();

        var entries = report.Entries.Where(e => _everything || e.Outcome != WriteOutcome.Ok).ToList();
        Lu.Checkbox("Show every file written", ref _everything);
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Clipboard, "Copy report"))
        {
            ImGui.SetClipboardText(report.ToClipboardText());
            _session.Notify("Update report copied to clipboard.", Severity.Info);
        }

        if (entries.Count == 0)
        {
            Lu.Hint(_everything ? "Nothing was written." : "No skipped or failed files.");
            return;
        }

        float rowH = ImGui.GetTextLineHeightWithSpacing();
        if (ImGui.BeginChild("##entries", new Vector2(Math.Max(Theme.S(440), ImGui.GetContentRegionAvail().X), Math.Min(entries.Count, 12) * rowH + Theme.S(4)), false))
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var (glyph, tint) = e.Outcome switch
                {
                    WriteOutcome.Ok      => (FontAwesomeIcon.Check, Theme.Good),
                    WriteOutcome.Merged  => (FontAwesomeIcon.CodeBranch, Theme.Good),
                    WriteOutcome.Kept    => (FontAwesomeIcon.ExclamationTriangle, Theme.Warn),
                    WriteOutcome.Skipped => (FontAwesomeIcon.Minus, Theme.Warn),
                    _                    => (FontAwesomeIcon.Times, Theme.Bad),
                };
                ImGui.PushID(i);
                Lu.Icon(glyph, tint);
                ImGui.SameLine();
                var line = string.IsNullOrEmpty(e.Detail) ? e.Label : $"{e.Label} — {e.Detail}";
                if (ImGui.Selectable(ResourceStyle.Fit(line, ImGui.GetContentRegionAvail().X), false))
                    Go(e.Source, e.GamePath, string.Empty);
                Lu.Tooltip($"{e.GamePath ?? e.Label}\n{e.Detail}");
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    /// <summary>Goes to the file a line is about.</summary>
    private void Go(Target? source, string? gamePath, string option)
    {
        if (source is { } target)
            _session.Focus(target);
        else if (!string.IsNullOrEmpty(gamePath))
            _session.Focus(Target.ForResource(string.Empty, gamePath, option));
        ImGui.CloseCurrentPopup();
    }
}
