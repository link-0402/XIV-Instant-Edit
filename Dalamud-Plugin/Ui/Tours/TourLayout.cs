using System.Numerics;

namespace InstantEdit.Ui.Tours;

/// <summary> A screen rectangle. </summary>
internal readonly record struct TourRect(Vector2 Min, Vector2 Max)
{
    public Vector2 Size => Max - Min;

    public bool IsEmpty => Max.X <= Min.X || Max.Y <= Min.Y;

    public float Area => IsEmpty ? 0 : Size.X * Size.Y;

    public TourRect Expand(float by) => new(Min - new Vector2(by), Max + new Vector2(by));

    /// <summary> The part inside <paramref name="within"/>; empty when they don't overlap. </summary>
    public TourRect Clamp(TourRect within)
        => new(Vector2.Clamp(Min, within.Min, within.Max), Vector2.Clamp(Max, within.Min, within.Max));

    public bool Overlaps(TourRect other) => Min.X < other.Max.X && other.Min.X < Max.X && Min.Y < other.Max.Y && other.Min.Y < Max.Y;
}

/// <summary> Where the tour bubble goes and what the dim covers. Dalamud-free. </summary>
internal static class TourLayout
{
    /// <summary>
    /// The bubble's top left: centred below <paramref name="target"/>, above it when below would leave the viewport, beside a target
    /// that leaves no room for either, and kept inside the viewport.
    /// </summary>
    public static Vector2 PlaceBubble(TourRect target, Vector2 size, TourRect viewport, float gap)
    {
        var x = (target.Min.X + target.Max.X - size.X) / 2;
        var below = target.Max.Y + gap;
        var above = target.Min.Y - gap - size.Y;
        var y = below + size.Y <= viewport.Max.Y || above < viewport.Min.Y ? below : above;
        var usual = Keep(new Vector2(x, y), size, viewport);
        ReadOnlySpan<TourRect> avoid = [target];
        if (Covered(usual, size, avoid) is var hidden && hidden <= 0)
            return usual;
        var beside = PlaceOutside(target, avoid, size, viewport, gap);
        return Covered(beside, size, avoid) < hidden ? beside : usual;
    }

    /// <summary>
    /// The bubble's top left while popups are open (<paramref name="popups"/>: the menus, submenus and modals shown): outside
    /// them when <paramref name="targetInPopup"/>, otherwise below or above the target as usual unless that would cover one.
    /// </summary>
    public static Vector2 PlaceClear(TourRect target, bool targetInPopup, ReadOnlySpan<TourRect> popups, Vector2 size, TourRect viewport, float gap)
    {
        var usual = PlaceBubble(target, size, viewport, gap);
        if (popups.IsEmpty || !targetInPopup && Covered(usual, size, popups) <= 0)
            return usual;
        return PlaceOutside(target, popups, size, viewport, gap);
    }

    /// <summary>
    /// The bubble's top left outside every rectangle in <paramref name="avoid"/> (the open popups, whose items a bubble over
    /// them would hide and let clicks through to): left of them all, else above or below them, else to their right, each lined
    /// up with <paramref name="target"/> and kept inside the viewport. Right comes last, as a submenu opens there. When none of
    /// them fits, the one that covers the least.
    /// </summary>
    public static Vector2 PlaceOutside(TourRect target, ReadOnlySpan<TourRect> avoid, Vector2 size, TourRect viewport, float gap)
    {
        var all = avoid[0];
        foreach (var rect in avoid)
            all = new TourRect(Vector2.Min(all.Min, rect.Min), Vector2.Max(all.Max, rect.Max));
        var x = (target.Min.X + target.Max.X - size.X) / 2;
        var y = (target.Min.Y + target.Max.Y - size.Y) / 2;
        Span<Vector2> sides =
        [
            new(all.Min.X - gap - size.X, y),
            new(x, all.Min.Y - gap - size.Y),
            new(x, all.Max.Y + gap),
            new(all.Max.X + gap, y),
        ];
        var best = Vector2.Zero;
        var least = float.MaxValue;
        foreach (var side in sides)
        {
            var position = Keep(side, size, viewport);
            var covered = Covered(position, size, avoid);
            if (covered < least)
            {
                least = covered;
                best = position;
            }
            if (covered <= 0)
                break;
        }
        return best;
    }

    /// <summary> How much of <paramref name="rects"/> a bubble at <paramref name="position"/> covers. </summary>
    private static float Covered(Vector2 position, Vector2 size, ReadOnlySpan<TourRect> rects)
    {
        var bubble = new TourRect(position, position + size);
        var covered = 0f;
        foreach (var rect in rects)
            covered += bubble.Clamp(rect).Area;
        return covered;
    }

    /// <summary> The bubble's top left in the middle of <paramref name="area"/>. </summary>
    public static Vector2 Centre(Vector2 size, TourRect area) => Keep(area.Min + (area.Size - size) / 2, size, area);

    /// <summary> Four rectangles that cover <paramref name="viewport"/> except <paramref name="hole"/>: above, below, left and right of it. </summary>
    public static TourRect[] DimRects(TourRect viewport, TourRect hole)
    {
        var h = hole.Clamp(viewport);
        if (h.IsEmpty)
            return [viewport];
        return
        [
            new(viewport.Min, new Vector2(viewport.Max.X, h.Min.Y)),
            new(new Vector2(viewport.Min.X, h.Max.Y), viewport.Max),
            new(new Vector2(viewport.Min.X, h.Min.Y), new Vector2(h.Min.X, h.Max.Y)),
            new(new Vector2(h.Max.X, h.Min.Y), new Vector2(viewport.Max.X, h.Max.Y)),
        ];
    }

    private static Vector2 Keep(Vector2 position, Vector2 size, TourRect area)
        => new(Math.Clamp(position.X, area.Min.X, Math.Max(area.Min.X, area.Max.X - size.X)),
            Math.Clamp(position.Y, area.Min.Y, Math.Max(area.Min.Y, area.Max.Y - size.Y)));
}
