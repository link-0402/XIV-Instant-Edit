using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace InstantEdit.Ui.Material;

/// <summary>The box a parts editor shows in the picture's place while the parts are found.</summary>
internal static class DyeablePreview
{
    public static void DrawFindingParts(Vector2 box)
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddRect(position, position + box, ImGui.GetColorU32(Theme.WithAlpha(Theme.Muted, .25f)), Theme.Scaled(3));
        const string text = "Finding parts";
        var row = ImGui.GetFrameHeight() + Theme.Gap + ImGui.CalcTextSize(text).X;
        ImGui.SetCursorScreenPos(position + new Vector2((box.X - row) / 2, (box.Y - ImGui.GetFrameHeight()) / 2));
        Lu.Spinner();
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, text);
        ImGui.SetCursorScreenPos(position);
        ImGui.Dummy(box);
    }
}
