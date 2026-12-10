using System;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>An option's own copy of a file of the mod: the game path, the option that gets it and the file it is copied from.</summary>
internal sealed record UniqueCopy(string GamePath, OptionRef Option, string Source);

/// <summary>What the selection does while an option's own copy of a file from elsewhere is on its way.</summary>
internal enum CopyFollow
{
    /// <summary>The copy is being made, or the graph does not list it yet.</summary>
    Wait,
    /// <summary>The graph lists the copy: it is the file picked now.</summary>
    Move,
    /// <summary>Something else was picked meanwhile, or nothing was copied.</summary>
    Drop,
}

/// <summary>
/// "Make unique" on a node of a mod window's file views: which option gets a copy of its own. A file the
/// viewed option only uses is copied into that option; a file it shares with another option keeps its
/// place and gets a file of its own. Whether the mod can take the copy is for
/// <see cref="ModFileReplace.UniqueTarget"/> to say. Dalamud-free.
/// </summary>
internal static class UniqueCopies
{
    /// <summary>The copy a node offers in <paramref name="scene"/>, or null when it offers none there.</summary>
    public static UniqueCopy? For(NodeCard card, NodeScene scene)
    {
        if (card.Tag is not ResourceNode { Origin: OriginKind.ModFile, DiskPath.Length: > 0 } node
            || NodeRules.Popup(card, scene) is not { MakeUnique: true })
            return null;
        var option = card.Origin == NodeOrigin.Elsewhere ? ResourceGraph.OptionOf(scene.Key) : node.Option;
        return option is { } into ? new UniqueCopy(node.GamePath, into, node.DiskPath) : null;
    }

    /// <summary>
    /// After a copy of a file from elsewhere was started with that file picked (<paramref name="from"/>):
    /// the selection goes to the option's own copy (<paramref name="to"/>) once the graph lists it.
    /// <paramref name="copying"/>: the copy still runs.
    /// </summary>
    public static CopyFollow Follow(Target? selection, Target from, Target to, ResourceGraph graph, PenumbraModMeta? meta, bool copying)
    {
        if (selection != from)
            return CopyFollow.Drop;
        var option = OptionRef.Parse(to.Option);
        if (graph.Find(to.Path, option) is { Origin: OriginKind.ModFile } own && own.Option == option)
            return CopyFollow.Move;
        return copying || meta?.TryGetFile(option, to.Path, out _) == true ? CopyFollow.Wait : CopyFollow.Drop;
    }
}

/// <summary>What the inspector's "Lives in" row says about a node's file. Dalamud-free.</summary>
internal static class NodeLives
{
    /// <summary>The place that has the file and whether the collection has it on, or where a file the mod does not have comes from.</summary>
    public static string Of(ResourceNode node, Func<OptionRef, NodePlace> place) => node.Origin switch
    {
        OriginKind.Vanilla => "The game",
        OriginKind.Shared  => "The body mod",
        OriginKind.Missing => "Nowhere",
        OriginKind.Swap    => Text(place(node.Option)) + ", as a file swap",
        _                  => Text(place(node.Option)),
    };

    private static string Text(NodePlace place) => place.On switch
    {
        true  => place.Label + " (in use)",
        false => place.Label + " (off)",
        _     => place.Label,
    };
}
