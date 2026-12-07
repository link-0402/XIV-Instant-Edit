using System;
using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// What is dragged within an open mod: an option (<see cref="GamePath"/> null), one file of an
/// option or of the default files, or a whole group (<see cref="Group"/> its id; the option is not
/// read then). <see cref="Mod"/> is the folder of the mod it comes from: another mod window's targets
/// take nothing from it.
/// </summary>
internal readonly record struct ModEntry(OptionRef Option, string? GamePath, string Label, string Mod = "", string? Group = null)
{
    /// <summary>A whole group, dragged onto another group to merge into it.</summary>
    public static ModEntry OfGroup(string groupId, string name) => new(OptionRef.Default, null, name, Group: groupId);
}

/// <summary>
/// Dragging an option or a file of an open mod onto another option or group of it, to move it there.
/// Its target sits on the item drawn just before it, after any <see cref="FileDrop.Target"/> on that
/// item (ImGui targets don't nest), and outlines it as that one does.
/// </summary>
internal static class ModEntryDrop
{
    private const string Label = "IE_STUDIO_MODENTRY";

    /// <summary>What the drag carries. ImGui payloads are bytes; the entry stays here.</summary>
    private static ModEntry? _dragging;

    /// <summary>
    /// Makes the last drawn item draggable, carrying <paramref name="entry"/>; an option shows its
    /// <paramref name="files"/> under its name, a group that many options.
    /// </summary>
    public static void Source(ModEntry entry, int files = 0)
    {
        if (ReadOnlyUi.Active || !ImGui.BeginDragDropSource(ImGuiDragDropFlags.None))
            return;

        _dragging = entry;
        ImGui.SetDragDropPayload(Label, ReadOnlySpan<byte>.Empty, ImGuiCond.None);
        ImGui.TextUnformatted(entry.Label);
        if (entry.Group != null)
            ImGui.TextColored(Theme.Muted, $"{files} option(s)");
        else if (entry.GamePath == null)
            ImGui.TextColored(Theme.Muted, $"{files} file(s)");
        ImGui.EndDragDropSource();
    }

    /// <summary>Whether an option or a file of the mod is being dragged right now.</summary>
    public static bool IsDragging
    {
        get
        {
            var payload = ImGui.GetDragDropPayload();
            return !payload.IsNull && payload.IsDataType(Label) && _dragging != null;
        }
    }

    /// <summary>
    /// A drop target on the last drawn item. <paramref name="reject"/> says why the entry can't go
    /// here, or null when it can; <paramref name="hint"/> is the tooltip then. Returns the entry on
    /// the frame it lands, else null (always inside a <see cref="ReadOnlyUi"/> scope).
    /// </summary>
    public static ModEntry? Target(Func<ModEntry, string?> reject, Func<ModEntry, string>? hint = null)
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

        ModEntry? landed = null;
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
