using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace InstantEdit.Ui.Tours;

/// <summary>
/// Marks the controls tours point at as they are drawn, into one <see cref="TourTargetStore"/>. Marks are taken only
/// while a tour or a hint shows, so the rest of the time a mark costs one check.
/// </summary>
internal static class TourTargets
{
    /// <summary> A mark this many frames old still counts: some windows draw after the overlay. </summary>
    public const int MaxAge = 2;

    public static readonly TourTargetStore Store = new();

    /// <summary> Set by the overlay each frame: a tour or hint shows, or a test records (<see cref="TourTargetStore.RecordFor"/>). </summary>
    public static bool Active { get; set; }

    /// <summary> The frame the overlay last drew, which the marks' ages count from outside a draw. </summary>
    public static int Frame { get; set; }

    /// <summary> Marks the item just drawn. </summary>
    public static void Mark(string id)
    {
        if (Active)
            Put(id, ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
    }

    /// <summary> Marks a rectangle in the current window, such as several items together or painted geometry. </summary>
    public static void MarkRect(string id, Vector2 min, Vector2 max)
    {
        if (Active)
            Put(id, min, max);
    }

    /// <summary> Marks everything drawn since <paramref name="start"/> (the cursor's screen position then), up to the item just drawn. </summary>
    public static void MarkFrom(string id, Vector2 start)
    {
        if (Active)
            Put(id, start, ImGui.GetItemRectMax());
    }

    /// <summary>
    /// Marks the frame-high control about to be drawn at the cursor, <paramref name="width"/> wide: a combo, which is its list's window
    /// once it is open.
    /// </summary>
    public static void MarkNext(string id, float width)
    {
        if (!Active)
            return;
        var at = ImGui.GetCursorScreenPos();
        Put(id, at, at + new Vector2(width, ImGui.GetFrameHeight()));
    }

    /// <summary> As <see cref="MarkRect"/> for a menu item, noting when the mouse is over it there (<see cref="Hovered"/>). </summary>
    public static void MarkMenuItem(string id, Vector2 min, Vector2 max)
    {
        if (!Active)
            return;
        Put(id, min, max);
        // The menu's own window only: a submenu open over it takes the mouse there.
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByPopup) && ImGui.IsMouseHoveringRect(min, max, false))
            Store.Hover(id, ImGui.GetFrameCount());
    }

    /// <summary> The menu item marked by <see cref="MarkMenuItem"/> that the mouse is over, this frame or just before; null for none. </summary>
    public static string? Hovered() => Store.Hovered(ImGui.GetFrameCount(), MaxAge);

    /// <summary>
    /// Marks the rectangle, noting whether the current window shows it; one the running tour wants that its window scrolled away is
    /// scrolled into view, for the next frame.
    /// </summary>
    private static void Put(string id, Vector2 min, Vector2 max)
    {
        var frame = ImGui.GetFrameCount();
        if (Store.Has(id, frame))
            return;
        var top = ImGui.GetWindowPos().Y;
        var bottom = top + ImGui.GetWindowSize().Y;
        var shown = TourTargetStore.ShowsIn(min.Y, max.Y, top, bottom);
        if (!shown && MayScroll(id, max.Y - min.Y, bottom - top))
            ImGui.SetScrollFromPosY((min.Y + max.Y) / 2 - top, .5f);
        Store.Mark(id, min, max, ImGui.GetWindowViewport().ID, frame, PopupRect(), shown);
    }

    /// <summary> A control the running tour wants, <paramref name="height"/> tall in a view <paramref name="view"/> tall, may be scrolled to now. </summary>
    public static bool MayScroll(string id, float height, float view)
        => Active && !ImGui.IsAnyMouseDown() && Store.MayScroll(id, height, view, Environment.TickCount64);

    /// <summary> As <see cref="MarkRect"/>, cut to the part the current window shows (a section of a list that scrolls); with none, its top is scrolled to. </summary>
    public static void MarkVisibleRect(string id, Vector2 min, Vector2 max)
    {
        if (!Active)
            return;
        var windowMin = ImGui.GetWindowPos();
        var windowMax = windowMin + ImGui.GetWindowSize();
        var sectionTop = min.Y;
        min = Vector2.Max(min, windowMin);
        max = Vector2.Min(max, windowMax);
        if (min.X < max.X && min.Y < max.Y)
            Store.Mark(id, min, max, ImGui.GetWindowViewport().ID, ImGui.GetFrameCount(), PopupRect());
        else if (MayScroll(id, 0, windowMax.Y - windowMin.Y))
            ImGui.SetScrollFromPosY(sectionTop - windowMin.Y, 0f);
    }

    /// <summary> The id was drawn this frame or just before. </summary>
    public static bool Seen(string id) => Store.TryGet(id, ImGui.GetFrameCount(), MaxAge, out _);

    /// <summary> The rectangle of the popup, menu or modal the current window is (or is a child of); null when it is a plain window. </summary>
    private static TourRect? PopupRect()
    {
        var root = ImGuiP.GetCurrentWindow().RootWindow;
        if ((root.Flags & (ImGuiWindowFlags.Popup | ImGuiWindowFlags.Modal)) == 0)
            return null;
        return new TourRect(root.Pos, root.Pos + root.Size);
    }
}
