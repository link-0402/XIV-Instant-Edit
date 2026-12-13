using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Nodes;

/// <summary>The two halves over the Set-up view's centre, in a mod window and the build window: what is picked on the left, or every file.</summary>
internal static class FilesSwitch
{
    /// <summary>Draws the halves with <paramref name="files"/> lit; returns the half clicked, null when none was.</summary>
    public static bool? Draw(bool files, string setUpHelp, string filesHelp)
    {
        bool? picked = null;
        float spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        float w = (ImGui.GetContentRegionAvail().X - spacing) * 0.5f;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, ImGui.GetStyle().ItemSpacing.Y));
        if (Half(FontAwesomeIcon.Sitemap, "Set-up", !files, w, setUpHelp))
            picked = false;
        ImGui.SameLine();
        if (Half(FontAwesomeIcon.FolderOpen, "Files", files, w, filesHelp))
            picked = true;
        ImGui.PopStyleVar();
        ImGui.Spacing();
        return picked;
    }

    private static bool Half(FontAwesomeIcon icon, string label, bool active, float width, string help)
    {
        ImGui.PushStyleColor(ImGuiCol.Button,        active ? Theme.Accent with { W = 0.35f } : Theme.Band);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Theme.Accent with { W = active ? 0.45f : 0.2f });
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,  Theme.Accent with { W = 0.55f });
        ImGui.PushStyleColor(ImGuiCol.Text,          active ? new Vector4(1, 1, 1, 1) : Theme.Muted);
        bool clicked = Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(icon, $"{label}##itemview", new Vector2(width, 0));
        ImGui.PopStyleColor(4);
        Lu.Tooltip(help);
        return clicked && !active;
    }
}
