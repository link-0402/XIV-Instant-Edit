using System.Linq;
using System.Numerics;

namespace InstantEdit.Studio.Models.Nodes;

/// <summary>The part of a node under the mouse.</summary>
internal enum NodeHitPart
{
    None,
    Card,
    /// <summary>A socket's dot.</summary>
    Socket,
    /// <summary>The fold caret at the header's right end.</summary>
    Caret,
    /// <summary>The menu button in the header.</summary>
    Menu,
    /// <summary>A row that adds something ("+ New material").</summary>
    AddRow,
}

internal readonly record struct NodeHitResult(NodeHitPart Part, string? Card, int Socket)
{
    public static readonly NodeHitResult Nothing = new(NodeHitPart.None, null, -1);
}

/// <summary>What a wire held from a socket does this frame.</summary>
internal enum NodeWireStep
{
    /// <summary>Still held.</summary>
    Hold,
    /// <summary>Let go on the canvas where the user sees it: it lands on the node there, if one fits.</summary>
    Land,
    /// <summary>Let go anywhere else, Escape pressed, or the canvas missed a frame or shows another view: the wire is dropped.</summary>
    Cancel,
}

/// <summary>Finds what is under a point of an arranged scene.</summary>
internal static class NodeHit
{
    /// <summary>Add nodes and the Metadata node have no menu.</summary>
    public static bool HasMenu(NodeCard card) => card.Kind is not (NodeKind.Add or NodeKind.Metadata);

    /// <summary>
    /// Whether a point counts as on the canvas: the mouse is on the canvas itself, not on a window over it, and
    /// inside the part of the scene in view. Elsewhere it would map to a node scrolled out of sight.
    /// </summary>
    /// <param name="visible">What the canvas shows, in the scene's coordinates.</param>
    public static bool InView(bool canvasHovered, Vector2 point, NodeRect visible) => canvasHovered && visible.Contains(point);

    /// <param name="drawnBefore">The canvas drew this same view on the frame before.</param>
    /// <param name="held">The mouse button is still down.</param>
    public static NodeWireStep WireStep(bool drawnBefore, bool escape, bool held, bool canvasHovered, Vector2 point, NodeRect visible)
        => !drawnBefore || escape ? NodeWireStep.Cancel
            : held ? NodeWireStep.Hold
            : InView(canvasHovered, point, visible) ? NodeWireStep.Land
            : NodeWireStep.Cancel;

    public static NodeHitResult At(NodeScene scene, NodeArrangement arrangement, NodeMetrics m, Vector2 point)
    {
        foreach (var id in arrangement.Order)
        {
            var box = arrangement.Boxes[id];
            if (!box.Contains(point) || scene.Find(id) is not { } card)
                continue;

            if (point.Y < box.Y + m.Header)
            {
                float right = box.Right;
                if (scene.Children(card).Any())
                {
                    if (point.X >= right - m.Button)
                        return new NodeHitResult(NodeHitPart.Caret, id, -1);
                    right -= m.Button;
                }
                return new NodeHitResult(HasMenu(card) && point.X >= right - m.Button ? NodeHitPart.Menu : NodeHitPart.Card, id, -1);
            }

            if (arrangement.Folded.Contains(id))
                return new NodeHitResult(NodeHitPart.Card, id, -1);
            int row = (int)((point.Y - box.Y - m.Header) / m.Row) - NodeLayout.UsedByRows(card);
            if (row < 0 || row >= card.Sockets.Count)
                return new NodeHitResult(NodeHitPart.Card, id, -1);
            if (card.Sockets[row].Placeholder)
                return new NodeHitResult(NodeHitPart.AddRow, id, row);
            return new NodeHitResult(point.X >= box.Right - m.Dot ? NodeHitPart.Socket : NodeHitPart.Card, id, row);
        }
        return NodeHitResult.Nothing;
    }
}
