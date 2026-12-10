using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;
using LocalWidgets = InstantEdit.Ui.LocalWidgets;

namespace InstantEdit.Studio.Windows.Nodes;

/// <summary>What the line over a node view says about what the view shows.</summary>
internal sealed record NodeHeaderSpec(string Title)
{
    /// <summary>Fainter words after the name and its chips ("pick one · 3 file(s)").</summary>
    public string? Detail { get; init; }

    public IReadOnlyList<Badge> Chips { get; init; } = Array.Empty<Badge>();
    public string? Tooltip { get; init; }

    /// <summary>The view's own entry is what is selected.</summary>
    public bool Selected { get; init; }

    public Severity? Issue { get; init; }
    public string? IssueText { get; init; }

    /// <summary>Buttons after the words: what the view's own entry offers (move, remove, add).</summary>
    public IReadOnlyList<TileAction>? Actions { get; init; }
}

/// <summary>The line over a node view: what it shows and its chips, and at the right end the "Whole chain" tick and "Fold all".</summary>
internal static class NodeHeader
{
    /// <returns>Whether the name was clicked.</returns>
    public static bool Draw(NodeCanvas canvas, NodeScene scene, NodeHeaderSpec spec)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, spec.Selected ? Theme.Accent : new Vector4(1, 1, 1, 0.95f));
        ImGui.TextUnformatted(spec.Title);
        ImGui.PopStyleColor();
        bool clicked = ImGui.IsItemClicked();
        if (ImGui.IsItemHovered())
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (spec.Tooltip != null)
            Lu.Tooltip(spec.Tooltip);
        if (spec.Issue is { } severity)
        {
            ImGui.SameLine();
            Lu.Icon(Panels.IssueList.IconFor(severity), LocalWidgets.SeverityColor(severity));
            if (spec.IssueText != null)
                Lu.Tooltip(spec.IssueText);
        }
        foreach (var chip in spec.Chips)
        {
            ImGui.SameLine();
            ResourceStyle.BadgeItem(chip);
        }
        if (!string.IsNullOrEmpty(spec.Detail))
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.Faint, spec.Detail);
        }
        if (spec.Actions is { } actions)
            for (int i = 0; i < actions.Count; i++)
            {
                var action = actions[i];
                ImGui.SameLine();
                using (Lu.Disabled(!action.Enabled))
                {
                    if (action.Color is { } color)
                        ImGui.PushStyleColor(ImGuiCol.Text, color);
                    bool pressed = Lu.IconButton($"nodeheader{i}", action.Icon, action.Tooltip);
                    if (action.Color != null)
                        ImGui.PopStyleColor();
                    if (pressed)
                        action.OnClick();
                }
            }

        var style = ImGui.GetStyle();
        var unfolded = canvas.AnyUnfolded(scene);
        var foldLabel = unfolded == false ? "Unfold all" : "Fold all";
        float foldWidth = unfolded == null ? 0 : ImGui.CalcTextSize(foldLabel).X + style.FramePadding.X * 2;
        float tickWidth = scene.HasChainTick ? ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize("Whole chain").X : 0;
        float width = foldWidth + tickWidth + (foldWidth > 0 && tickWidth > 0 ? style.ItemSpacing.X : 0);
        if (width <= 0)
            return clicked;

        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - width));
        if (scene.HasChainTick)
        {
            bool whole = canvas.State.WholeChain;
            if (ImGui.Checkbox("Whole chain", ref whole))
                canvas.State.WholeChain = whole;
            Lu.Tooltip("Also show what is used from elsewhere");
            if (foldWidth > 0)
                ImGui.SameLine();
        }
        if (unfolded is { } any && ImGui.Button(foldLabel))
            canvas.FoldAll(scene, any);
        return clicked;
    }
}
