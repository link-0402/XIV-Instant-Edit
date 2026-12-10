using System.Linq;

namespace InstantEdit.Studio.Models.Nodes;

internal enum NodeDirection { Up, Down, Left, Right }

/// <summary>Moves the selection with the arrow keys: up and down a column, left to what points at a node, right to what it points at.</summary>
internal static class NodeNav
{
    /// <returns>The node to select; <paramref name="current"/> when there is nowhere to go, the first node when nothing is selected.</returns>
    public static string? Move(NodeScene scene, NodeArrangement arrangement, string? current, NodeDirection direction)
    {
        if (current == null || !arrangement.Boxes.TryGetValue(current, out var box) || scene.Find(current) is not { } card)
            return arrangement.Order.FirstOrDefault();

        switch (direction)
        {
            case NodeDirection.Up:
            case NodeDirection.Down:
                bool down = direction == NodeDirection.Down;
                var column = arrangement.Order
                    .Where(id => id != current && arrangement.Boxes[id].X == box.X && (down ? arrangement.Boxes[id].Y > box.Y : arrangement.Boxes[id].Y < box.Y))
                    .OrderBy(id => arrangement.Boxes[id].Y);
                return (down ? column.FirstOrDefault() : column.LastOrDefault()) ?? current;
            case NodeDirection.Right:
                if (arrangement.Folded.Contains(current))
                    return current;
                return scene.Children(card).FirstOrDefault(child => arrangement.Shows(child.Id))?.Id ?? current;
            default:
                return arrangement.Order.FirstOrDefault(id => !arrangement.Folded.Contains(id) && scene.Find(id) is { } parent && parent.Targets.Contains(current))
                    ?? current;
        }
    }
}
