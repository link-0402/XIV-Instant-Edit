using System;
using System.Collections.Generic;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Live;

/// <summary>
/// The mod's own file behind a tile of an open mod's item set-up, so the tile can offer the file's
/// hand-off (Blender, the image editor, the Material editor). Only files under the item's own entries
/// count, and a file several options share is the one of the tile's own option.
/// </summary>
internal static class ItemFileNodes
{
    /// <summary>
    /// The place a tile's part is saved in, as the reader set it: unlike <c>PortSession.PlaceOf</c>, a
    /// Combining group's combination (which the session's groups don't list) is kept.
    /// </summary>
    public static string Place(PortItem item, RaceModelEntry? model = null, MaterialSetup? material = null, TextureSlot? texture = null)
        => texture?.Option ?? material?.Option ?? model?.Option ?? item.Meta.Option ?? PackPlace.Default;

    /// <param name="path">The file's disk path (a model's or a texture's source), or its game path (a material read from the mod).</param>
    /// <param name="option">The option the tile goes into; its file wins over another option's.</param>
    public static ResourceNode? Find(ResourceGraph graph, IReadOnlyList<string> itemRoots, string path, OptionRef? option)
    {
        if (path.Length == 0)
            return null;
        var disk = path.Replace('/', '\\');

        ResourceNode? first = null;
        var seen  = new HashSet<ResourceNode>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<ResourceNode>();
        foreach (var id in itemRoots)
            if (graph.FindRoot(id) is { } root)
                foreach (var node in root.Nodes)
                    stack.Push(node);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node))
                continue;
            foreach (var child in node.Children)
                stack.Push(child.Node);
            if (node.Origin != OriginKind.ModFile
                || !string.Equals(node.DiskPath.Replace('/', '\\'), disk, StringComparison.OrdinalIgnoreCase)
                   && !string.Equals(node.GamePath, path, StringComparison.OrdinalIgnoreCase))
                continue;
            if (option is { } own && node.Option == own)
                return node;
            first ??= node;
        }
        return first;
    }
}
