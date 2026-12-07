using System;
using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// Dragging an option or a group of the modpack onto another option or group of it, to move it there
/// (see <see cref="PortSession.Move"/>): the modpack's counterpart of <see cref="ModEntryDrop"/>, drawn the same way.
/// </summary>
internal static class PackEntryDrop
{
    private const string Label = "IE_STUDIO_PACKENTRY";

    /// <summary>What the drag carries. ImGui payloads are bytes; the entry stays here.</summary>
    private static PackEntry? _dragging;

    /// <summary>Makes the last drawn item draggable, carrying <paramref name="entry"/>; <paramref name="detail"/> goes under its name.</summary>
    public static void Source(PackEntry entry, string detail)
    {
        if (ReadOnlyUi.Active || !ImGui.IsItemActive() || !ImGui.BeginDragDropSource(ImGuiDragDropFlags.None))
            return;

        _dragging = entry;
        ImGui.SetDragDropPayload(Label, ReadOnlySpan<byte>.Empty, ImGuiCond.None);
        ImGui.TextUnformatted(entry.Label);
        ImGui.TextColored(Theme.Muted, detail);
        ImGui.EndDragDropSource();
    }

    private static bool IsDragging
    {
        get
        {
            var payload = ImGui.GetDragDropPayload();
            return !payload.IsNull && payload.IsDataType(Label) && _dragging != null;
        }
    }

    /// <summary>
    /// A drop target on the last drawn item. <paramref name="reject"/> says why the entry can't go here, or
    /// null when it can; <paramref name="hint"/> is the tooltip then. Returns the entry on the frame it lands.
    /// </summary>
    public static PackEntry? Target(Func<PackEntry, string?> reject, Func<PackEntry, string>? hint = null)
    {
        if (ReadOnlyUi.Active || !IsDragging || _dragging is not { } hovering)
            return null;

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        if (!ImGui.BeginDragDropTarget())
            return null;

        var reason = reject(hovering);
        ImGui.GetWindowDrawList().AddRect(min, max, ImGui.GetColorU32(reason == null ? Theme.Accent : Theme.Bad),
            ImGui.GetStyle().FrameRounding, ImDrawFlags.None, 2f);

        PackEntry? landed = null;
        if (reason == null && !ImGui.AcceptDragDropPayload(Label, ImGuiDragDropFlags.AcceptNoDrawDefaultRect).IsNull)
        {
            landed = hovering;
            _dragging = null;
        }
        ImGui.EndDragDropTarget();

        // Last: a tooltip opens a window of its own, which would change what "the last item" is.
        if ((reason ?? hint?.Invoke(hovering)) is { Length: > 0 } text)
            ImGui.SetTooltip(text);
        return landed;
    }
}
