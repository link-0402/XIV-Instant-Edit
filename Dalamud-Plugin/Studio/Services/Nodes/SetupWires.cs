using System;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// What a wire dragged in an item's set-up changes, in both windows. A model's socket dropped on a
/// material sets every mesh of the socket's name to it, in each file of the model: one of the item's own
/// materials, or another item's as a shared link. A material's socket dropped on a texture makes the
/// slot read the file that texture's slot writes. The inspector's mesh table and "Separate" take either
/// back. A slot whose file other slots read keeps writing it: no wire takes it elsewhere. Dalamud-free.
/// </summary>
internal static class SetupWires
{
    /// <summary>Whether dropping the wire would change <paramref name="item"/>'s set-up; asked after <see cref="NodeRules.CanDrop"/>.</summary>
    public static bool CanWire(PortItem item, PortSession session, NodeCard card, NodeSocket socket, NodeCard target)
        => Material(item, session, card, socket, target) != null || Texture(item, session, card, socket, target) != null;

    /// <summary>
    /// Why a wire from <paramref name="socket"/> can't be dropped on <paramref name="target"/>, as one short sentence
    /// shown over the node; null when it can, and for a node that is no target of that socket at all (another kind or
    /// column, the node itself, or one the socket points at already).
    /// </summary>
    public static string? WhyNot(PortItem item, PortSession session, NodeCard card, NodeSocket socket, NodeCard target)
    {
        if (socket.Takes == null || socket.Takes != target.Kind || target.Column != card.Column + 1 || target.Id == card.Id || socket.To.Contains(target.Id))
            return null;
        if (NodeRules.CanDrop(card, socket, target) && CanWire(item, session, card, socket, target))
            return null;
        if (card.Origin != NodeOrigin.Here || card.Tag is not Target own || own.Item != item.Key)
            return "Change this in its own item.";
        if (target.Tag is SetupPart { Kind: SetupPartKind.KeptMaterial })
            return "A kept material is set in the mesh table.";
        if (target.Origin == NodeOrigin.Empty)
            return "This slot has no image yet.";
        if (target.Origin == NodeOrigin.Missing)
            return "This file is missing.";
        if (socket.Takes == NodeKind.Texture)
        {
            if (target.Tag is Target { Kind: TargetKind.Texture } to && session.FindItem(to.Item) is { } owner && Slot(owner, to) is { } theirs
                && ReferenceEquals(theirs.Slot, DyeableSetup.DiffuseOf(theirs.Material)))
                return "A dyeable diffuse writes no file.";
            if (target.RefusesWire)
                return "Nothing in the mod writes this file.";
            if (SetupSceneBuilder.SlotOf(card, card.Sockets.IndexOf(socket)) is { } named && Slot(item, named) is { } mine && Strands(session, item, mine.Material, mine.Slot))
                return "Other slots read this slot's file.";
        }
        return "This slot can't take it.";
    }

    /// <summary>
    /// Whether setting every mesh of <paramref name="model"/> back to Automatic would change what any of them uses: a
    /// mesh set to another material than the automatic one, or to another item's. Files whose links are still kept per
    /// material slot, and files that can't be read, are left out.
    /// </summary>
    public static bool MeshLinksChanged(PortItem item, RaceModelEntry model, SetupSource source)
    {
        var written = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials, source.MaterialRace(item.Subject, model.RaceGender));
        foreach (var (path, variant) in SetupSceneBuilder.FilesOf(model))
        {
            if (model.SlotLinkFiles?.Contains(path, StringComparer.OrdinalIgnoreCase) == true || source.ModelFacts(path) is not { Ok: true } facts)
                continue;
            var links = model.LinksOf(variant);
            for (int mesh = 0; mesh < facts.Materials.Count; mesh++)
            {
                int stored = ModelMaterialLinks.Stored(links, mesh);
                if (stored == ModelMaterialLinks.Shared
                    || ModelMaterialLinks.Resolve(stored, mesh, facts.Materials, written) != ModelMaterialLinks.Resolve(ModelMaterialLinks.Auto, mesh, facts.Materials, written))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Sets every mesh of <paramref name="model"/>, in each of its files, back to Automatic. The caller marks the session dirty.</summary>
    public static void ResetMeshLinks(RaceModelEntry model)
    {
        model.MaterialLinks.Clear();
        model.VariantMaterialLinks.Clear();
        model.SharedLinks.Clear();
        model.SlotLinkFiles = null;   // nothing is kept per slot any more
    }

    /// <summary>
    /// Whether a slot writes a file that another slot of the pack reads: pointing the slot at another file would stop
    /// writing it, and leave those readers without it.
    /// </summary>
    private static bool Strands(PortSession session, PortItem item, MaterialSetup material, TextureSlot slot)
    {
        if (!SetupSceneBuilder.Writes(material, slot))
            return false;
        var path = SetupSceneBuilder.WrittenPath(item, material, slot);
        return session.Items.Any(other => other.Materials.Any(m => m.Textures.Any(t =>
            !ReferenceEquals(t, slot) && t.IsShared && PathNormalizer.GamePath(t.SharedGamePath) == path)));
    }

    /// <summary>Makes the change; false when nothing was set. The caller marks the session dirty.</summary>
    public static bool Apply(PortItem item, PortSession session, SetupSource source, NodeCard card, NodeSocket socket, NodeCard target)
    {
        if (Material(item, session, card, socket, target) is { } link)
        {
            bool changed = false;
            foreach (var (path, variant) in SetupSceneBuilder.FilesOf(link.Model))
            {
                var facts = source.ModelFacts(path);
                if (!facts.Ok)
                    continue;
                for (int mesh = 0; mesh < facts.Materials.Count; mesh++)
                {
                    if (SetupSceneBuilder.PlainName(facts.Materials[mesh]) != socket.Slot)
                        continue;
                    if (link.Owner == item)
                        link.Model.SetLink(variant, mesh, link.Index);
                    else
                        link.Model.SetSharedLink(variant, mesh, link.Owner.Key, link.Owner.Materials[link.Index].Id);
                    changed = true;
                }
            }
            return changed;
        }

        if (Texture(item, session, card, socket, target) is { } read)
        {
            read.Slot.SharedGamePath = SetupSceneBuilder.WrittenPath(read.Owner, read.Writer, read.Written);
            // A slot of the same role follows its original when that is renamed; any other reads the path as it is now.
            // Set either way: "Separate" leaves the old value in place.
            read.Slot.SharedFrom = read.Written.Type == read.Slot.Type && !ReferenceEquals(read.Writer, read.Material) ? read.Writer.Id : null;
            return true;
        }
        return false;
    }

    private readonly record struct MaterialLink(RaceModelEntry Model, PortItem Owner, int Index);

    /// <summary>A socket of one of the item's models that reads its files, dropped on a material of the pack.</summary>
    private static MaterialLink? Material(PortItem item, PortSession session, NodeCard card, NodeSocket socket, NodeCard target)
    {
        if (socket.Slot.Length == 0 || card.Tag is not Target { Kind: TargetKind.Model } from || from.Item != item.Key
            || from.Index < 0 || from.Index >= item.Models.Count || item.Models[from.Index] is not { UseDummy: false } model
            || target.Tag is not Target { Kind: TargetKind.Material } to || session.FindItem(to.Item) is not { } owner
            || to.Index < 0 || to.Index >= owner.Materials.Count)
            return null;
        return new MaterialLink(model, owner, to.Index);
    }

    private readonly record struct TextureRead(MaterialSetup Material, TextureSlot Slot, PortItem Owner, MaterialSetup Writer, TextureSlot Written);

    /// <summary>A texture socket of one of the item's materials, dropped on the texture of another slot that Build writes a file for.</summary>
    private static TextureRead? Texture(PortItem item, PortSession session, NodeCard card, NodeSocket socket, NodeCard target)
    {
        if (card.Origin != NodeOrigin.Here || target.RefusesWire || target.Origin is NodeOrigin.Empty or NodeOrigin.Missing
            || SetupSceneBuilder.SlotOf(card, card.Sockets.IndexOf(socket)) is not { } named || named.Item != item.Key
            || Slot(item, named) is not { } mine
            || target.Tag is not Target { Kind: TargetKind.Texture } to || session.FindItem(to.Item) is not { } owner || Slot(owner, to) is not { } theirs
            || !SetupSceneBuilder.Writes(theirs.Material, theirs.Slot) || ReferenceEquals(theirs.Slot, mine.Slot)
            || Strands(session, item, mine.Material, mine.Slot))
            return null;
        return new TextureRead(mine.Material, mine.Slot, owner, theirs.Material, theirs.Slot);
    }

    private static (MaterialSetup Material, TextureSlot Slot)? Slot(PortItem item, Target target)
        => target.Index >= 0 && target.Index < item.Materials.Count && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
            ? (item.Materials[target.Index], item.Materials[target.Index].Textures[target.SubIndex])
            : null;
}
