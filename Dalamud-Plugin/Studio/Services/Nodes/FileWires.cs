using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// What a wire dragged in a mod's file view changes, worked out from the two nodes alone. A model's
/// socket dropped on a material re-points every mesh that loads the socket's material; a material's
/// socket dropped on a texture makes the slot of that role read the texture's file; a gear model's
/// Effect socket dropped on an effect file gives the item that effect. Null where the names written
/// would not load the node dropped on, or would change nothing, so the canvas offers a drop only
/// where it does something. Dalamud-free.
/// </summary>
internal static class FileWires
{
    /// <summary>The name each mesh behind a model's socket gets (<c>ModSession.WireMaterial</c>).</summary>
    public sealed record MaterialWire(ResourceNode Model, IReadOnlyList<(int Mesh, string Reference)> Meshes);

    /// <summary>The slot of one role of a material, and the texture it reads from now on (<c>ModSession.WireTexture</c>).</summary>
    public sealed record TextureWire(ResourceNode Material, TextureType Type, string Path);

    /// <summary>The gear item a model's Effect socket is of, and the effect file it is given (<see cref="EffectSave"/>).</summary>
    public sealed record EffectWire(ResourceNode Model, ItemEffectTarget Item, ResourceNode Effect);

    public static bool CanWire(NodeCard card, NodeSocket socket, NodeCard target)
        => ForMaterial(card, socket, target) != null || ForTexture(card, socket, target) != null || ForEffect(card, socket, target) != null;

    /// <summary>
    /// Why a drop the canvas would offer (<see cref="NodeRules.CanDrop"/>) makes no wire, in a few words; null
    /// where it makes one, and where the canvas refuses it itself (<see cref="NodeRules.WhyNotDrop"/> says why then).
    /// </summary>
    public static string? WhyNot(NodeCard card, NodeSocket socket, NodeCard target)
    {
        if (!NodeRules.CanDrop(card, socket, target) || CanWire(card, socket, target))
            return null;
        if (socket.Blocked is { } blocked)
            return blocked;
        string? why = null;
        _ = socket.Takes switch
        {
            NodeKind.Material => Material(card, socket, target, out why) != null,
            NodeKind.Texture  => Texture(card, socket, target, out why) != null,
            NodeKind.Effect   => Effect(card, socket, target, out why) != null,
            _                 => false,
        };
        return why ?? "Can't be used here";
    }

    /// <summary>
    /// The nodes an effect file dropped from disk sets an item's effect through, by id: each gear model with an
    /// Effect row, and each effect file such a row leads to (through the first model that loads it).
    /// </summary>
    public static Dictionary<string, (NodeCard Model, NodeSocket Row)> EffectRows(NodeScene scene)
    {
        var rows = new Dictionary<string, (NodeCard Model, NodeSocket Row)>(StringComparer.Ordinal);
        foreach (var card in scene.Cards)
        {
            if (card.Tag is not ResourceNode { Kind: ResourceKind.Model } model || ItemEffectTarget.FromModel(model.GamePath) == null
                || card.Sockets.FirstOrDefault(socket => socket.Takes == NodeKind.Effect && !socket.Placeholder) is not { } row)
                continue;
            rows.TryAdd(card.Id, (card, row));
            foreach (var effect in row.To)
                rows.TryAdd(effect, (card, row));
        }
        return rows;
    }

    /// <summary>
    /// Why an effect file dropped from disk can't be given to the item of <paramref name="model"/> through its Effect
    /// row, as a wire from the row would be refused: the row's own reason, or where the model lives; null when it can.
    /// </summary>
    public static string? EffectDropRefusal(NodeCard model, NodeSocket row, NodeScene scene)
    {
        if (row.Blocked is { } blocked)
            return blocked;
        if (NodeRules.Mode(model, row, scene) == NodeSocketMode.Drag)
            return null;
        return NodeRules.LockedHint(model, row, scene) is { Length: > 0 } hint ? hint : "Set the effect in the model's own option";
    }

    /// <summary>
    /// What a node an item's effect can be set through says to a drop: an effect file goes by the Effect row's
    /// rule (<paramref name="effect"/>), any other drop by the node's own (<paramref name="own"/>; null = taken).
    /// A node with no rule of its own takes only the effect.
    /// </summary>
    public static string? EffectDropReject(bool effectFile, Func<string?> effect, Func<string?>? own)
        => effectFile ? effect() : own != null ? own() : "Drop an .avfx file";

    /// <summary>
    /// A gear model's Effect socket dropped on an effect file of the mod or the game. The item's IMC rows
    /// can only name its own effect path, so the save copies the file there.
    /// </summary>
    public static EffectWire? ForEffect(NodeCard card, NodeSocket socket, NodeCard target) => Effect(card, socket, target, out _);

    private static EffectWire? Effect(NodeCard card, NodeSocket socket, NodeCard target, out string? why)
    {
        why = null;
        if (socket.Takes != NodeKind.Effect || socket.Blocked != null || card.Tag is not ResourceNode { Kind: ResourceKind.Model } model)
            return null;
        if (ItemEffectTarget.FromModel(model.GamePath) is not { } item)
            why = "Only a gear item takes an effect";
        else if (target.Tag is not ResourceNode { Kind: ResourceKind.Vfx } effect)
            why = "Not an effect file";
        else if (effect.Origin is not (OriginKind.ModFile or OriginKind.Vanilla))
            why = UnusableOrigin(effect) ?? "Not saved to the mod yet";
        else if (!effect.GamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
            why = "Only an .avfx file";
        else
            return new EffectWire(model, item, effect);
        return null;
    }

    /// <summary>Why a file of this origin can't be wired to; null when it can.</summary>
    private static string? UnusableOrigin(ResourceNode node) => node.Origin switch
    {
        OriginKind.Missing => "The file is missing",
        OriginKind.Shared  => "A body mod's file",
        OriginKind.Swap    => "A file swap has no file of its own",
        _                  => null,
    };

    /// <summary>
    /// The save an Effect wire makes into <paramref name="option"/>, as the effect window saves a new effect:
    /// <paramref name="effect"/> under the item's own effect number, every row of the item naming it. The rows
    /// are the ones the option gives the item over <paramref name="gameImc"/>. Null, with
    /// <paramref name="error"/> saying why, when a file can't be read or the set has no number left.
    /// </summary>
    public static ItemEffectSave? EffectSave(PenumbraModMeta meta, OptionRef option, ItemEffectTarget item, byte[]? effect, byte[]? gameImc, out string error)
    {
        error = string.Empty;
        if (effect == null)
        {
            error = "The effect file can't be read.";
            return null;
        }
        if (gameImc == null || ItemEffectRows.From(item, gameImc, ItemEffectModWrite.Overrides(meta, option)) is not { } rows)
        {
            error = "The item's IMC file can't be read.";
            return null;
        }
        try
        {
            ItemEffectPlan.Id(rows);
        }
        catch (InvalidDataException e)
        {
            error = e.Message;
            return null;
        }
        return new ItemEffectSave(rows, new ItemEffectChange(effect, false, new Dictionary<string, byte[]>(), null), gameImc);
    }

    /// <summary>The role a texture socket names (<see cref="NodeSocket.Slot"/>), or null when it is none a material made here has a slot for.</summary>
    public static TextureType? RoleOf(string? role)
    {
        int index = role == null ? -1 : Array.IndexOf(TextureTypeInfo.Labels, role);
        return index >= 0 ? (TextureType)index : null;
    }

    public static MaterialWire? ForMaterial(NodeCard card, NodeSocket socket, NodeCard target) => Material(card, socket, target, out _);

    private static MaterialWire? Material(NodeCard card, NodeSocket socket, NodeCard target, out string? why)
    {
        why = null;
        if (socket.Slot.Length == 0 || card.Tag is not ResourceNode { Kind: ResourceKind.Model } model)
            return null;
        if (target.Tag is not ResourceNode { Kind: ResourceKind.Material } material || UnusableOrigin(material) != null)
        {
            why = (target.Tag as ResourceNode is { Kind: ResourceKind.Material } node ? UnusableOrigin(node) : null) ?? "Not a material file";
            return null;
        }

        var meshes = new List<(int Mesh, string Reference)>();
        bool changes = false;
        for (int mesh = 0; mesh < model.MeshSlots.Count; mesh++)
        {
            var current = model.EffectiveMaterial(mesh);
            if (!string.Equals(current, socket.Slot, StringComparison.OrdinalIgnoreCase))
                continue;
            if (Reference(model, mesh, material, out why) is not { } reference)
                return null;
            changes |= !string.Equals(reference, current, StringComparison.OrdinalIgnoreCase);
            meshes.Add((mesh, reference));
        }
        if (!changes)
            why = meshes.Count == 0 ? "No mesh loads this slot" : "Already used for this slot";
        return changes ? new MaterialWire(model, meshes) : null;
    }

    /// <summary>
    /// The name a mesh gets to load <paramref name="material"/>, as the inspector's mesh table writes it:
    /// the full path where the file names its own material by path, else the bare file name. Null when
    /// the game would look that name up somewhere else than where the material is, with <paramref name="why"/>.
    /// </summary>
    private static string? Reference(ResourceNode model, int mesh, ResourceNode material, out string? why)
    {
        why = null;
        if (model.OwnMaterial(mesh).Replace('\\', '/').TrimStart('/').Contains('/'))
            return material.GamePath;

        var file = Path.GetFileName(material.GamePath);
        var requested = ResourceNaming.RelativeMaterialPath(model.GamePath, file);
        int cut = requested.LastIndexOf('/');
        if (cut < 0 || !string.Equals(requested[(cut + 1)..], file, StringComparison.OrdinalIgnoreCase))
            why = "The game would not look this name up here";
        else if (!material.GamePath.StartsWith(ResourceNaming.MaterialFolderStem(requested[..cut]), StringComparison.Ordinal))
            why = "In another set's folder";
        else
            return "/" + file;
        return null;
    }

    public static TextureWire? ForTexture(NodeCard card, NodeSocket socket, NodeCard target) => Texture(card, socket, target, out _);

    private static TextureWire? Texture(NodeCard card, NodeSocket socket, NodeCard target, out string? why)
    {
        why = null;
        if (card.Tag is not ResourceNode { Kind: ResourceKind.Material } material)
            return null;
        if (RoleOf(socket.Slot) is not { } type)
        {
            why = "This slot's role is not known";
            return null;
        }
        if (target.Tag is not ResourceNode texture || FileSceneBuilder.KindOf(texture.Kind, texture.GamePath) != NodeKind.Texture)
        {
            why = "Not a texture file";
            return null;
        }
        if (UnusableOrigin(texture) is { } origin)
        {
            why = origin;
            return null;
        }
        if (!texture.GamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
        {
            why = "Only a .tex file";
            return null;
        }

        string? current;
        if (material.Replacement is { } replacement)
        {
            // A file of the user's own waiting to take the material's place would be lost with the edit.
            if (replacement.Authored?.Textures.FirstOrDefault(slot => slot.Type == type) is not { } slot)
            {
                why = replacement.Authored == null ? "A file of yours waits to replace this material" : "The material made here has no slot of this role";
                return null;
            }
            current = slot.IsShared ? slot.SharedGamePath : ResourceNaming.SlotTexturePath(material.GamePath, slot);
        }
        else
        {
            current = material.Children.FirstOrDefault(link => link.Role == socket.Slot)?.Node.GamePath;
        }
        if (current == null)
            why = "This slot reads no texture";
        else if (PathNormalizer.SameGamePath(current, texture.GamePath))
            why = "Already used for this slot";
        else
            return new TextureWire(material, type, texture.GamePath);
        return null;
    }
}
