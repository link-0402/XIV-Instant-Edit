using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Resources;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>How a chip is drawn: a pill in a colour, or <see cref="Text"/>, plain words after the pills.</summary>
internal enum NodeChipTone { Plain, Accent, Good, Warn, Bad, Faint, Text }

/// <summary>What clicking a chip does.</summary>
internal enum NodeChipAction { None, GoTo, ToggleCopies, LetWin }

/// <summary>
/// One chip under a node's name. A place's chip has <see cref="Place"/> and a dot: on (true), off
/// (false) or not known (null).
/// </summary>
internal sealed record NodeChip(string Text, NodeChipTone Tone, string? Tooltip = null, NodeChipAction Action = NodeChipAction.None,
    NodePlace? Place = null, bool? Dot = null);

/// <summary>
/// The chips under a node's name in a mod window's file views: where a file from elsewhere lives and
/// whether that is the copy in use, how many other copies there are, the places a group's file is
/// in, and what is notable about the file (the badges its row had in the tree, with their words).
/// Then the node's sub line, or its kind when nothing else is said. Data only; the canvas draws them
/// and drops what does not fit. Dalamud-free.
/// </summary>
internal static class NodeChips
{
    /// <param name="conflict">Why the file waits for a choice (changed both here and elsewhere); null when it does not.</param>
    public static List<NodeChip> For(NodeCard card, NodeScene scene, NodeViewState? state = null, string? conflict = null)
    {
        var chips = new List<NodeChip>();
        var node = card.Tag as ResourceNode;
        if (card.Origin == NodeOrigin.Elsewhere && card.From is { } from)
        {
            int copies = card.CopiesKey is { } key ? scene.CopiesOf(key).Count : 1;
            bool winner = card.CopiesKey == null || NodeLayout.Winner(scene, card.CopiesKey) == card;
            chips.Add(PlaceChip(from, from.On == true && copies > 1 && !winner ? false : from.On));
            if (copies > 1 && winner)
            {
                bool open = state?.OpenCopies.Contains(NodeViewState.CopiesKey(scene, card.CopiesKey!)) == true;
                chips.Add(new NodeChip((open ? "-" : "+") + (copies - 1), NodeChipTone.Accent,
                    open ? "Show only the one in use" : "Show every option that has it", NodeChipAction.ToggleCopies));
            }
        }
        else
        {
            bool off = card.UsedInstead != null;
            foreach (var place in card.Places)
                chips.Add(PlaceChip(place, off ? false : place.On));
            bool files = !scene.Draft;
            switch (card.Origin)
            {
                case NodeOrigin.Game:
                    chips.Add(new NodeChip("game file", NodeChipTone.Faint,
                        files ? "The game's own file, which this mod uses without replacing. Drop a file here to replace it." : null));
                    break;
                case NodeOrigin.BodyMod:
                    chips.Add(new NodeChip("body mod", NodeChipTone.Faint,
                        files ? "A common body material (skin, pubes, piercings) that the player's body mod provides. Drop a file here to include one." : null));
                    break;
                case NodeOrigin.Swap:
                    chips.Add(new NodeChip("file swap", NodeChipTone.Accent, "A file swap: uses another game file at this path."));
                    break;
                case NodeOrigin.Missing:
                    chips.Add(new NodeChip("missing", NodeChipTone.Bad,
                        files ? "Referenced, but neither this mod nor the game has it. Drop a file here to provide it." : null));
                    break;
                case NodeOrigin.Here when card.Places.Count == 0:
                    if (card.UsedInstead is { } instead)
                        chips.Add(new NodeChip("off", NodeChipTone.Faint, "Used instead: " + instead.Label));
                    if (card.Replaces is { } replaces)
                        chips.Add(new NodeChip("own copy", NodeChipTone.Plain, replaces.Label + " has this file too"));
                    if (card.SharedCount > 1)
                        chips.Add(new NodeChip($"in {card.SharedCount} options", NodeChipTone.Plain, $"One file, used in {card.SharedCount} places"));
                    break;
            }
            if (node != null && files)
                chips.AddRange(TreeBadges(node));
        }

        if (conflict != null)
            chips.Add(new NodeChip("changed elsewhere", NodeChipTone.Warn, $"{conflict}.\n\nUse the menu to overwrite or keep the external change."));
        else if (node is { EditedElsewhere: true } && card.Origin is not (NodeOrigin.Elsewhere or NodeOrigin.Beneath))
            chips.Add(new NodeChip("edited elsewhere", NodeChipTone.Accent, EditedElsewhereHelp(node)));

        var sub = card.Sub.Length > 0 ? card.Sub : chips.Count == 0 ? KindLabel(card.Kind) : null;
        if (sub != null)
            chips.Add(new NodeChip(sub, NodeChipTone.Text));
        return chips;
    }

    public static string EditedElsewhereHelp(ResourceNode node)
        => node.Kind == ResourceKind.Material
            ? "Edited outside XIV Instant Edit (for example in Penumbra's material editor) and kept as-is."
            : "Edited outside XIV Instant Edit and kept as-is. Editing it here will ask which version to keep.";

    /// <summary>What the tree's row said about a file besides where it comes from, in the tree's words.</summary>
    private static IEnumerable<NodeChip> TreeBadges(ResourceNode node)
    {
        var replacement = node.Replacement;
        if (replacement?.Authored != null)
            yield return new NodeChip(node.Origin == OriginKind.ModFile ? "edited here" : "made here", NodeChipTone.Good,
                "Created here. Edit its shader and texture slots in the inspector.");
        else if (node.Origin == OriginKind.Added)
            yield return new NodeChip("added", NodeChipTone.Good, "Added to the mod: your own file, or one created or reassigned here.");
        else if (replacement != null && !string.IsNullOrWhiteSpace(replacement.SourcePath))
            yield return new NodeChip(node.Origin is OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared ? "provided" : "replaced",
                NodeChipTone.Good, "Changed here.");
        if (replacement is { ReassignsMaterials: true })
            yield return new NodeChip("materials reassigned", NodeChipTone.Good, Reassigned(replacement));
        if (node.Pinned)
            yield return new NodeChip("from the game", NodeChipTone.Accent, "Included with an added game item. Drop a file to replace it.");
        if (node.Error != null)
            yield return new NodeChip("unreadable", NodeChipTone.Warn, "Could not be read: " + node.Error);
    }

    /// <summary>Which mesh or slot of a model loads which material now, one per line.</summary>
    private static string Reassigned(Models.Project.ResourceReplacement replacement)
        => string.Join("\n", replacement.MaterialNames.Select((name, index) => (name, index))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.name))
            .Select(entry => replacement.MaterialNamesPerMesh ? $"Mesh {entry.index} → {entry.name}" : $"Slot {entry.index + 1} → {entry.name}"));

    private static NodeChip PlaceChip(NodePlace place, bool? on)
        => new(place.Short, NodeChipTone.Plain, "Go to " + place.Label, NodeChipAction.GoTo, place, on);

    private static string KindLabel(NodeKind kind) => kind switch
    {
        NodeKind.Effect => "VFX",
        NodeKind.Other  => "File",
        _               => kind.ToString(),
    };
}
