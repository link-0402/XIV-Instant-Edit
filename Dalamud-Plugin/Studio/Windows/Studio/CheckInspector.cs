using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>The Check view's inspector: the picked finding in full, what to do about it, and its repairs with their reasons.</summary>
internal sealed class CheckInspector
{
    private readonly CheckView _view;

    public CheckInspector(CheckView view) => _view = view;

    public void Draw()
    {
        // A texture picked in Clean up needs no check.
        if (_view.SelectedTexture is { } texture)
        {
            DrawTexture(texture);
            return;
        }
        var report = _view.Check.Report;
        if (report is null)
        {
            Lu.HintWrapped("Check the mod, then pick a problem to see it here.");
            return;
        }
        if (_view.SelectedFinding is not { } key || report.Findings.FirstOrDefault(f => f.Key == key) is not { } finding)
        {
            DrawSummary(report);
            return;
        }

        Lu.Icon(CheckView.SeverityIcon(finding.Severity), LocalWidgets.SeverityColor(finding.Severity));
        ImGui.SameLine();
        using (LinkUi.Fonts.Title())
            ImGui.TextWrapped(finding.Title);
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextWrapped(finding.Detail);
        ImGui.Spacing();
        if (finding.Where is { } where)
            Lu.LabeledValue("Where", where);
        if (finding.GamePath is { } path)
        {
            Lu.Label("Game path");
            ImGui.TextColored(Theme.Muted, path);
            if (ImGui.IsItemClicked())
                ImGui.SetClipboardText(path);
            Lu.Tooltip("Click to copy.");
        }
        if (finding.Manual is { } manual)
        {
            ImGui.Spacing();
            Lu.SectionHeader("What to do");
            ImGui.TextWrapped(manual);
        }

        var repairs = finding.RepairIds.Select(report.Find).OfType<Services.Check.Repair>().ToArray();
        if (repairs.Length == 0)
            return;
        ImGui.Spacing();
        Lu.SectionHeader("Fixes");
        Lu.Tooltip("Fixes only edit meta.json and delete unused files. Models and materials are never rewritten.");
        foreach (var repair in repairs)
        {
            ImGui.PushID(repair.Id);
            Lu.Icon(repair.Preselected ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.Circle, repair.Preselected ? Theme.Good : Theme.Muted);
            ImGui.SameLine();
            ImGui.TextWrapped(repair.Title);
            ImGui.TextColored(Theme.Faint, $"{repair.Confidence} confidence{(repair.Preselected ? ", ticked automatically" : string.Empty)}");
            ImGui.TextWrapped(repair.Explanation);
            foreach (var edit in repair.EditsFor(_view.Check.Selection?.Choice(repair.Id)))
                ImGui.BulletText(edit.Describe());
            foreach (var deletion in repair.Deletions)
                ImGui.BulletText($"Delete {deletion.RelPath}");
            if (repair.Candidates is { Count: > 1 } candidates)
            {
                Lu.Label("Candidates");
                foreach (var candidate in candidates.Take(12))
                    ImGui.BulletText($"{candidate.Label} ({candidate.Confidence}): {candidate.Reason}");
            }
            ImGui.PopID();
            ImGui.Spacing();
        }
    }

    private static void DrawTexture(Services.CleanUp.TextureCandidate texture)
    {
        using (LinkUi.Fonts.Title())
            ImGui.TextWrapped(System.IO.Path.GetFileName(texture.RelPath));
        ImGui.Separator();
        ImGui.Spacing();
        Lu.LabeledValue("Mod path", texture.RelPath);
        if (texture.Unreadable is null)
        {
            Lu.LabeledValue("Size", $"{texture.Info.Width}×{texture.Info.Height}, {texture.Info.Mips} mip level{(texture.Info.Mips == 1 ? string.Empty : "s")}");
            Lu.LabeledValue("Format", InstantEdit.Services.TextureCompression.TextureCost.FormatName(texture.Info.Format));
        }
        Lu.LabeledValue("File size", CheckView.Size(texture.Length));
        if (texture.Note is { } note)
        {
            ImGui.Spacing();
            ImGui.TextWrapped(note);
        }
        if (texture.GamePaths.Count > 0)
        {
            ImGui.Spacing();
            Lu.SectionHeader("Game paths");
            foreach (var path in texture.GamePaths)
                ImGui.TextColored(Theme.Muted, path);
        }
        ImGui.Spacing();
        Lu.SectionHeader("Used as");
        Lu.Tooltip("How the mod's materials use it.");
        foreach (var use in texture.Uses)
            ImGui.BulletText(use.Material.Length > 0 ? $"{use.Role} in {System.IO.Path.GetFileName(use.Material)}" : use.Role.ToString());
    }

    private static void DrawSummary(Services.Check.ModCheckReport report)
    {
        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted("Check summary");
        ImGui.Separator();
        ImGui.Spacing();
        Lu.LabeledValue("Errors", report.Count(Services.Severity.Error).ToString());
        Lu.LabeledValue("Warnings", report.Count(Services.Severity.Warning).ToString());
        Lu.LabeledValue("Notes", report.Count(Services.Severity.Info).ToString());
        Lu.LabeledValue("Available fixes", report.Repairs.Count.ToString());
        Lu.LabeledValue("Collection", report.Collection?.Describe() ?? "Not checked");
        Lu.LabeledValue("Your character", report.PlayerRace is { } race ? Models.RaceInfo.NameOf(race) : "Not loaded");
        ImGui.Spacing();
        Lu.HintWrapped("Pick a problem to see it in full.");
    }
}
