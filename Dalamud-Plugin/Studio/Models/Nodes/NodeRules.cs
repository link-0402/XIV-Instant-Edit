using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models.Nodes;

/// <summary>What a socket's dot does.</summary>
internal enum NodeSocketMode
{
    /// <summary>Nothing: the socket's link is not set by a wire, or the view only shows files.</summary>
    None,
    /// <summary>A wire can be dragged from it.</summary>
    Drag,
    /// <summary>No wire: the dot says where the file lives and what to do first.</summary>
    Locked,
}

/// <summary>What a locked socket's dot shows: one line, then "Make unique", "Go to" or "Replace with your own file".</summary>
internal sealed record NodePopup(string Text, bool MakeUnique, IReadOnlyList<NodePlace> GoTo, bool Replace);

/// <summary>
/// Which nodes can be changed where they are drawn. A wire starts only from a file the place carries
/// alone: a file from elsewhere and a file two places share have to be made unique first.
/// </summary>
internal static class NodeRules
{
    /// <summary>A file the place only uses: another place's, one underneath it, the game's or the body mod's.</summary>
    public static bool External(NodeCard card) => card.Origin is NodeOrigin.Elsewhere or NodeOrigin.Beneath or NodeOrigin.Game or NodeOrigin.BodyMod;

    /// <summary>A file of this place that another place has too, as one file on disk.</summary>
    public static bool Shared(NodeCard card, NodeScene scene)
        => !scene.Draft && card.Origin == NodeOrigin.Here && (card.SharedWith != null || card.Places.Count > 1);

    public static bool Editable(NodeCard card, NodeScene scene)
        => card.Origin == NodeOrigin.Here && scene.Kind != NodeSceneKind.Files && !Shared(card, scene);

    public static NodeSocketMode Mode(NodeCard card, NodeSocket socket, NodeScene scene)
    {
        if (socket.Takes == null || socket.Placeholder || scene.Kind == NodeSceneKind.Files)
            return NodeSocketMode.None;
        if (Editable(card, scene))
            return socket.Blocked == null ? NodeSocketMode.Drag : NodeSocketMode.Locked;
        return External(card) || Shared(card, scene) ? NodeSocketMode.Locked : NodeSocketMode.None;
    }

    /// <summary>What a locked socket's dot says when pointed at.</summary>
    public static string LockedHint(NodeCard card, NodeSocket socket, NodeScene scene)
        => Shared(card, scene) ? "Shared with another option" : External(card) ? "Not in this option" : socket.Blocked ?? string.Empty;

    /// <summary>
    /// A wire from <paramref name="socket"/> can go to a node of the kind it takes, in the next column, that it
    /// does not point at yet and that has a file. The page adds what its own write needs.
    /// </summary>
    public static bool CanDrop(NodeCard card, NodeSocket socket, NodeCard target)
        => target.Id != card.Id && target.Origin is not (NodeOrigin.Missing or NodeOrigin.Empty) && !target.RefusesWire
           && socket.Takes == target.Kind && target.Column == card.Column + 1 && !socket.To.Contains(target.Id);

    public static string DropHint(NodeSocket socket) => socket.Takes == NodeKind.Effect ? "Use this effect" : "Use for this slot";

    /// <summary>
    /// Why a wire from <paramref name="socket"/> can't go to a node of the kind it takes; null when it can, for a
    /// node of another kind and for the node itself. The page's own reason comes first.
    /// </summary>
    public static string? WhyNotDrop(NodeCard card, NodeSocket socket, NodeCard target)
    {
        if (target.Id == card.Id || socket.Takes != target.Kind || CanDrop(card, socket, target))
            return null;
        if (target.Origin == NodeOrigin.Missing)
            return "The file is missing";
        if (target.Origin == NodeOrigin.Empty)
            return "No file here yet";
        if (socket.To.Contains(target.Id))
            return socket.Takes == NodeKind.Effect ? "Already uses this effect" : "Already used for this slot";
        if (target.RefusesWire)
            return "Can't be used here";
        return "Only nodes in the next column";
    }

    /// <summary>
    /// What dropping one file from disk on a node does, or null when the node takes none or the page's drop
    /// does more than one thing there. A file from elsewhere is replaced where it lives, which the hint names; where a game,
    /// body mod or swap file's drop lands depends on the chain, and a set-up's race model may add a variant.
    /// </summary>
    public static string? FileDropHint(NodeCard card, NodeScene scene)
    {
        if (card.Kind == NodeKind.Metadata || card.Kind == NodeKind.Model && scene.Kind == NodeSceneKind.Item)
            return null;
        return card.Origin switch
        {
            NodeOrigin.Add       => "Adds one from the file",
            NodeOrigin.Empty     => "Sets this file",
            // One node of a group's view standing for the file in several options: the drop goes to each.
            NodeOrigin.Here      => scene.Draft ? "Sets this file"
                                  : scene.Kind == NodeSceneKind.Group && card.Places.Count > 1
                                      ? "Replaces this file in " + Joined(card.Places.Select(place => place.Short))
                                  // One node of the whole mod's view stands for the file wherever it is used.
                                  : scene.Kind == NodeSceneKind.Files && card.UsedBy is { Count: > 1 } usedBy
                                      ? $"Replaces this file in all {usedBy.Count} options"
                                      : "Replaces this file",
            NodeOrigin.Elsewhere => card.From is { } from ? "Replaces this file in " + from.Label : "Replaces this file",
            NodeOrigin.Beneath   => "Sets this file in this option",
            NodeOrigin.Missing   => "Provides the file",
            _                    => null,
        };
    }

    /// <param name="socket">The socket whose dot was pressed: one that can't be set on a node of the place's own says why.</param>
    public static NodePopup? Popup(NodeCard card, NodeScene scene, NodeSocket? socket = null)
    {
        // A copy of its own is made where one place of a mod is looked at: a group shows several at
        // once, and an item's set-up has one part per file, so a second copy would not show there.
        bool unique = !scene.Draft && scene.Kind == NodeSceneKind.Option;
        if (Shared(card, scene))
        {
            bool several = card.Places.Count > 1;
            var text = several ? "One file in " + Joined(card.Places.Select(place => place.Short)) : "Shared with " + card.SharedWith?.Label;
            IReadOnlyList<NodePlace> go = several || scene.Kind == NodeSceneKind.Group ? card.Places : [];
            return new NodePopup(text, go.Count == 0 && unique, go, false);
        }
        return card.Origin switch
        {
            NodeOrigin.Elsewhere when card.From is { } from => new NodePopup("Lives in " + from.Label, unique, [from], false),
            // Changed in this option from its menu or by a drop, never made unique.
            NodeOrigin.Beneath when card.From is { } from   => new NodePopup("From " + from.Label, false, [from], false),
            NodeOrigin.Game    => new NodePopup("A game file", false, [], true),
            NodeOrigin.BodyMod => new NodePopup("From the body mod", false, [], true),
            _                  => socket?.Blocked is { } blocked ? new NodePopup(blocked, false, [], false) : null,
        };
    }

    /// <summary>The other places that have a shared node's file, as the inspector lists them; null for a file of one place.</summary>
    public static string? SameFileIn(NodeCard card, NodeScene scene)
    {
        if (!Shared(card, scene))
            return null;
        var names = card.Places.Skip(1).Select(place => place.Label).ToList();
        if (card.SharedWith is { } other)
            names.Add(other.Label);
        int more = card.SharedCount - 1 - names.Count;
        if (more > 0)
            names.Add($"{more} more");
        return Joined(names);
    }

    /// <summary>"A", "A and B", "A, B and C".</summary>
    public static string Joined(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1];
    }
}
