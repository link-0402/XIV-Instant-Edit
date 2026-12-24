using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary>
/// Top file strip for the five physics slots a character can load (Body, Face, Hair, Headgear, Top).
/// Active slot gets an accent underline; empty slots stay muted and disabled; hovering shows the source mod and path.
/// </summary>
internal sealed partial class PhysicsWindow
{
    private void DrawFileStrip(PhysicsTarget found)
    {
        var p = LinkUi.Theme.Current.Palette;
        var m = LinkUi.Theme.Current.Metrics;
        var height = ImGui.GetFrameHeight();
        var padX = Theme.Scaled(10);
        var dotR = Theme.Scaled(3.5f);
        var dotGap = Theme.Scaled(6);
        var drawList = ImGui.GetWindowDrawList();

        var start = ImGui.GetCursorScreenPos();
        for (var i = 0; i < found.Files.Count; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, 0);
            var file = found.Files[i];
            var label = PhysicsSlots.Label(file.Slot);
            var source = PhysicsSlots.RowSource(file, document);
            var usable = file.Problem == null && file.GamePath.Length > 0;
            var active = document?.Slot == file.Slot;
            var textSize = ImGui.CalcTextSize(label);
            var dotSpace = usable ? dotR * 2 + dotGap : 0;
            var width = padX * 2 + dotSpace + textSize.X;

            bool clicked;
            using (ImRaii.Disabled(!usable || Busy))
                clicked = ImGui.InvisibleButton($"##physics-file-{(int)file.Slot}", new Vector2(width, height));

            var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            if (file.Slot is PhysicsSlot.Body or PhysicsSlot.Hair)
                Tours.TourTargets.Mark(file.Slot == PhysicsSlot.Body ? Tours.TourTargetIds.PhysicsFileBody : Tours.TourTargetIds.PhysicsFileHair);
            var bg = active ? p.Control : hovered && usable && !Busy ? p.FrameActive : p.Panel;
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(bg));
            drawList.AddRect(min, max, ImGui.GetColorU32(p.Border), 0, ImDrawFlags.None, 1f);
            if (active)
                drawList.AddRectFilled(new Vector2(min.X, max.Y - m.FocusLine), max, ImGui.GetColorU32(p.Accent));

            var x = min.X + padX;
            var midY = (min.Y + max.Y) / 2;
            if (usable)
            {
                var dotColour = file.Preview ? Theme.Info : file.Mine ? Theme.Success : Path.IsPathFullyQualified(file.ResolvedPath) ? Theme.Accent : Theme.Hint;
                drawList.AddCircleFilled(new Vector2(x + dotR, midY), dotR, ImGui.GetColorU32(dotColour));
                x += dotSpace;
            }
            var textColour = !usable ? p.Disabled : active ? p.Title : p.TabText;
            drawList.AddText(new Vector2(x, midY - textSize.Y / 2), ImGui.GetColorU32(textColour), label);

            if (hovered)
            {
                var lines = new List<string> { $"{label}: {file.Problem ?? source}" };
                if (file.Problem == null && file.GamePath.Length > 0 && file.Label.Length > 0 && file.Label != source)
                    lines.Add(file.Label);
                if (file.ResolvedPath.Length > 0)
                    lines.Add(file.ResolvedPath);
                lines.Add($"Collection: {found.CollectionName}");
                ImGui.SetTooltip(string.Join("\n", lines));
            }
            // The open tab reads its file again only when your character loads another one, so a stray click keeps the undo steps.
            if (clicked && usable && !Busy && (!active || PhysicsSlots.LoadsAnother(document!, found)))
                Pick(file.Slot);
        }
        if (found.Files.Count > 0)
            Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsFiles, start);

        if (loading != null)
        {
            ImGui.SameLine(0, Theme.Gap);
            Lu.Spinner();
        }
    }

    /// <summary> Edits a slot's file, after asking when the open one has unsaved changes. </summary>
    private void Pick(PhysicsSlot slot)
    {
        if (document is { Dirty: true })
        {
            pendingSlot = slot;
            openDiscard = true;
            return;
        }
        Load(slot);
    }
}
