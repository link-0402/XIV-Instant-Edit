namespace InstantEdit.Services.Physics;

/// <summary>
/// What the element panel shows: a point or a shape (exactly one of them), and the panel row a click
/// landed on (a spring, tie, connector or pin of that point), which the panel scrolls to and frames.
/// </summary>
internal sealed record PhysicsSelection(PhysicsPoint? Point, string? Shape, PhysicsLink? Row);

/// <summary> Turns a click on the character into a selection, and keeps a selection valid after an edit. </summary>
internal static class PhysicsSelections
{
    /// <summary>
    /// A link opens its first point at the link's row; a shape opens the shape; a chain part, cone or another area's
    /// chain opens the point it belongs to. Null for a part without a point or a link that names nothing.
    /// </summary>
    public static PhysicsSelection? FromHit(PhybFile file, PhysicsOverlayTarget hit)
    {
        if (hit.Part is PhysicsOverlayPart.Shape or PhysicsOverlayPart.OtherShape)
            return hit.Shape is { Length: > 0 } shape ? new PhysicsSelection(null, shape, null) : null;
        if (hit.Link is { } link)
            return PhysicsLinks.Ends(file, link) is { Count: > 0 } ends ? new PhysicsSelection(ends[0], null, link) : null;
        var point = new PhysicsPoint(hit.Simulator, hit.Chain, hit.Node);
        return hit.Node >= 0 && PhysicsLinks.Exists(file, point) ? new PhysicsSelection(point, null, null) : null;
    }

    /// <summary> The selection after an edit or undo: null once its point or shape is gone, without its row once that is. </summary>
    public static PhysicsSelection? Valid(PhybFile file, PhysicsSelection? selection)
    {
        if (selection is null)
            return null;
        if (selection.Point is { } point)
        {
            if (!PhysicsLinks.Exists(file, point))
                return null;
            return selection.Row is { } row && !PhysicsLinks.Ends(file, row).Contains(point) ? selection with { Row = null } : selection;
        }
        return selection.Shape is { } shape && file.Collision.Names.Any(name => name.Text == shape) ? selection : null;
    }

    /// <summary> The previous or next point on the chain; null past either end. </summary>
    public static PhysicsPoint? Step(PhybFile file, PhysicsPoint point, int delta)
    {
        var next = point with { Node = point.Node + delta };
        return PhysicsLinks.Exists(file, point) && PhysicsLinks.Exists(file, next) ? next : null;
    }
}
