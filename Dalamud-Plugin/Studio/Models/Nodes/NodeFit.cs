using System;
using System.Numerics;

namespace InstantEdit.Studio.Models.Nodes;

/// <summary>
/// How a window's three panes share its width when the centre shows nodes. Three columns need more
/// room than the centre has at the default window size, so the inspector is shown narrower by what
/// is missing; its saved width stays, and the canvas scrolls sideways only when that is not enough.
/// </summary>
internal static class NodeFit
{
    /// <param name="wantedCentre">The centre width the view asks for; 0 for a view that is not nodes.</param>
    public static (float Left, float Centre, float Inspector) Widths(float total, float savedLeft, float savedInspector,
        float wantedCentre, float minPane, float splitter)
    {
        float left = Math.Clamp(savedLeft, minPane, Math.Max(minPane, total * 0.4f));
        float inspector = Math.Clamp(savedInspector, minPane, Math.Max(minPane, total - left - minPane - splitter * 2));
        float centre = total - left - inspector - splitter * 2;
        if (wantedCentre > centre)
        {
            inspector = Math.Max(minPane, inspector - (wantedCentre - centre));
            centre = total - left - inspector - splitter * 2;
        }
        return (left, centre, inspector);
    }

    /// <summary>
    /// The widest the inspector can be dragged: what leaves the centre its minimum, and in a node
    /// view what leaves three columns their room.
    /// </summary>
    public static float MaxInspector(float total, float left, float wantedCentre, float minPane, float splitter)
    {
        float max = total - left - minPane - splitter * 2;
        return wantedCentre > 0 ? Math.Max(minPane, Math.Min(max, total - left - wantedCentre - splitter * 2)) : max;
    }

    /// <summary>The centre width three columns of the narrowest nodes need; <paramref name="chrome"/> is the canvas's padding and scrollbar.</summary>
    public static float Wanted(float chrome, float scale)
        => NodeMetrics.At(scale, NodeMetrics.MinNodeWidth * scale).Width(3) + chrome;

    /// <summary>The node width in a centre of <paramref name="centre"/> pixels: what three columns leave, between the two limits.</summary>
    public static float NodeWidth(float centre, float chrome, float scale)
    {
        var m = NodeMetrics.At(scale, 0);
        float room = (centre - chrome - m.Left * 2 - m.ColumnGap * 2) / 3;
        return Math.Clamp(room, NodeMetrics.MinNodeWidth * scale, NodeMetrics.MaxNodeWidth * scale);
    }

    /// <summary>The smallest and the largest a node view zooms.</summary>
    public const float MinZoom = 0.5f, MaxZoom = 2f;

    /// <summary>The zoom kept in the settings as a node view uses it: between the limits, and 100% when it is broken.</summary>
    public static float ClampZoom(float zoom) => float.IsFinite(zoom) && zoom > 0 ? Math.Clamp(zoom, MinZoom, MaxZoom) : 1;

    /// <summary>The zoom after the wheel turned <paramref name="notches"/> with Ctrl held: a tenth more or less per notch.</summary>
    public static float Zoomed(float zoom, float notches) => ClampZoom(ClampZoom(zoom) * MathF.Pow(1.1f, notches));

    /// <summary>
    /// The scroll after every size of the scene was multiplied by <paramref name="ratio"/>, so the point at
    /// <paramref name="anchor"/> (from the canvas's top left corner) stays where it was.
    /// </summary>
    public static Vector2 ScrollAfterZoom(Vector2 scroll, Vector2 anchor, float ratio) => Vector2.Max(Vector2.Zero, (scroll + anchor) * ratio - anchor);

    /// <summary>
    /// The inspector width to save after the right splitter was held: the width it was dragged to, or
    /// the saved one when it did not move (a click on it while the inspector is shown narrower must
    /// not save the narrow width).
    /// </summary>
    public static float SavedInspector(float saved, float shownBefore, float shownAfter)
        => Math.Abs(shownAfter - shownBefore) < 0.5f ? saved : shownAfter;
}
