using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Panels;

/// <summary>
/// Draws validation issues as clickable rows; clicking one opens the stage or view that shows the
/// offending object and selects it. Used by the status-bar popups of both modes and the Build stage.
/// </summary>
internal static class IssueList
{
    public const string PopupId = "##StudioIssues";

    /// <summary>Returns true when a row was clicked (so a popup can close itself).</summary>
    public static bool Draw(IReadOnlyList<PortIssue> issues, Action<Target> focus, bool includeInfo = true)
    {
        var shown = includeInfo ? issues : issues.Where(i => i.Severity != Severity.Info).ToList();
        if (shown.Count == 0)
        {
            Lu.Icon(FontAwesomeIcon.CheckCircle, Theme.Good);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Good, "No problems found.");
            return false;
        }

        bool clicked = false;
        // One row per line: the same problem on many models is said once, and goes to the first of them.
        var lines = PortValidator.Lines(shown);
        for (int i = 0; i < lines.Count; i++)
        {
            var (issue, text, count) = lines[i];
            ImGui.PushID(i);

            Lu.Icon(IconFor(issue.Severity), LocalWidgets.SeverityColor(issue.Severity));
            ImGui.SameLine();

            // A problem with a clear remedy offers it before its text, so the row stays one click target.
            if (count == 1 && issue.Fix is { } fix)
            {
                if (ImGui.SmallButton("Fix"))
                    fix.Apply();
                Lu.Tooltip(fix.Tip);
                ImGui.SameLine();
            }

            if (ImGui.Selectable($"{text}##issue", false, ImGuiSelectableFlags.None))
            {
                focus(issue.Target);
                clicked = true;
            }
            Lu.Tooltip("Go to this problem");

            ImGui.PopID();
        }
        return clicked;
    }

    /// <summary>The popup opened from the status bar's issue badge.</summary>
    public static void DrawPopup(IReadOnlyList<PortIssue> issues, Action<Target> focus)
    {
        ImGui.SetNextWindowSizeConstraints(new System.Numerics.Vector2(Theme.S(360), 0),
            new System.Numerics.Vector2(Theme.S(640), Theme.S(420)));
        if (!ImGui.BeginPopup(PopupId))
            return;

        Lu.SectionHeader("Problems");
        Lu.Tooltip("Checked continuously against your set-up and the files on disk.");
        if (Draw(issues, focus))
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    public static FontAwesomeIcon IconFor(Severity severity) => severity switch
    {
        Severity.Error   => FontAwesomeIcon.TimesCircle,
        Severity.Warning => FontAwesomeIcon.ExclamationTriangle,
        _                => FontAwesomeIcon.InfoCircle,
    };

    /// <summary>
    /// Draws a severity marker for the given target, if it has an issue; otherwise an
    /// invisible spacer of the same width so rows stay aligned.
    /// </summary>
    public static void Marker(IReadOnlyList<PortIssue> issues, Target target)
    {
        var worst = PortValidator.Worst(issues, target);
        if (worst == null)
        {
            using (LinkUi.Fonts.Icons())
                ImGui.Dummy(ImGui.CalcTextSize(FontAwesomeIcon.TimesCircle.ToIconString()));
            return;
        }

        Lu.Icon(IconFor(worst.Value.Severity), LocalWidgets.SeverityColor(worst.Value.Severity));
        Lu.Tooltip(PortValidator.Describe(issues.Where(i => i.Target == target)));
    }
}
