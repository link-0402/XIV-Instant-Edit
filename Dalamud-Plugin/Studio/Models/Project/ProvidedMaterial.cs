using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models.Project;

/// <summary>One builder material provided elsewhere, as the sidecar keeps it: its set-up with no file of the user's in it.</summary>
[Serializable]
public sealed class ProvidedMaterial
{
    /// <summary>The key of the item it is set up on.</summary>
    public uint Item { get; set; }

    /// <summary>The option its textures are in (see <see cref="OptionRef.Serialize"/>).</summary>
    public string Option { get; set; } = string.Empty;

    public MaterialSetup Material { get; set; } = new();

    /// <summary>Its place in the item's material list, which saved model links count by.</summary>
    public int Index { get; set; }

    /// <summary>The record of <paramref name="material"/>: each texture's path written out, and no source file kept.</summary>
    internal static ProvidedMaterial Of(PortItem item, MaterialSetup material, OptionRef option)
    {
        var kept = material.Clone();
        kept.Option = null;
        kept.SourcePath = string.Empty;
        // Only what says where each texture goes: the files are read back from the mod, and no local path may travel with it.
        kept.Textures = kept.Textures.Select(slot => new TextureSlot
        {
            Type           = slot.Type,
            Postfix        = slot.Postfix,
            Compression    = slot.Compression,
            GamePath       = slot.IsShared ? slot.GamePath : MaterialCopy.WrittenPath(item.Subject, material, slot),
            SharedGamePath = slot.SharedGamePath,
            SharedFrom     = slot.SharedFrom,
        }).ToList();
        return new ProvidedMaterial { Item = item.Key, Option = option.Serialize(), Material = kept, Index = item.Materials.IndexOf(material) };
    }
}
