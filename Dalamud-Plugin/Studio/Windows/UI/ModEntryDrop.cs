using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Models;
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

/// <summary>What shows where a drag would land: an outline around a row it goes into, a line between two rows.</summary>
internal static class DropMark
{
    public static void Draw(Vector2 min, Vector2 max, DropAt at, bool takes)
    {
        var draw = ImGui.GetWindowDrawList();
        uint color = ImGui.GetColorU32(takes ? Theme.Accent : Theme.Bad);
        if (at == DropAt.Into)
        {
            draw.AddRect(min, max, color, ImGui.GetStyle().FrameRounding, ImDrawFlags.None, 2f);
            return;
        }
        float y = at == DropAt.Before ? min.Y : max.Y;
        draw.AddLine(new Vector2(min.X, y), new Vector2(max.X, y), color, Theme.S(3));
    }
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
        => ReadOnlyUi.Active || !IsDragging ? null : Target((e, _) => reject(e), hint == null ? null : (e, _) => hint(e), null)?.Entry;

    /// <summary>
    /// <see cref="Target(Func{ModEntry, string?}, Func{ModEntry, string}?)"/> on a row of a list: for an entry <paramref name="edges"/>
    /// takes, its upper and lower edge mean the place before and after it, shown as a line.
    /// </summary>
    public static (ModEntry Entry, DropAt At)? Target(Func<ModEntry, DropAt, string?> reject, Func<ModEntry, DropAt, string>? hint, Func<ModEntry, bool>? edges)
    {
        if (ReadOnlyUi.Active || !IsDragging || _dragging is not { } hovering)
            return null;

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        if (!ImGui.BeginDragDropTarget())
            return null;

        var at = edges?.Invoke(hovering) == true ? DropPlaces.At(min.Y, max.Y, ImGui.GetMousePos().Y) : DropAt.Into;
        var reason = reject(hovering, at);
        DropMark.Draw(min, max, at, reason == null);

        (ModEntry, DropAt)? landed = null;
        if (reason == null && !ImGui.AcceptDragDropPayload(Label, ImGuiDragDropFlags.AcceptNoDrawDefaultRect).IsNull)
        {
            landed = (hovering, at);
            _dragging = null;
        }
        ImGui.EndDragDropTarget();

        // Last: a tooltip opens a window of its own, which would change what "the last item" is.
        if ((reason ?? hint?.Invoke(hovering, at)) is { Length: > 0 } text)
            ImGui.SetTooltip(text);
        return landed;
    }
}
