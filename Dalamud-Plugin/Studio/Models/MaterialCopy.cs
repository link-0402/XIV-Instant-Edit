using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models;

/// <summary>
/// Copies of a material made for another item: one pasted from the clipboard, and the ones the build
/// writes for mesh parts set to another item's material (see <see cref="SharedMaterialLink"/>).
/// </summary>
internal static class MaterialCopy
{
    /// <summary>
    /// A copy of <paramref name="source"/> for <paramref name="to"/>, renamed to its naming stem
    /// (mt_c0201e0039_top_b → mt_c0201e0039_dwn_b) and unique among <paramref name="taken"/>. With
    /// <paramref name="shareTextures"/>, every texture points at the game path the original writes, so
    /// both share one set of texture files; otherwise they are written again from the same sources,
    /// under the copy's own name.
    /// </summary>
    public static MaterialSetup For(MaterialSetup source, PortSubject from, PortSubject to, IEnumerable<string> taken, bool shareTextures)
    {
        var copy = source.Clone();
        copy.Id   = Guid.NewGuid();
        copy.Name = UniqueName(taken.ToList(), RetargetName(source.Name, from, to));
        copy.IsOptionCopy = false;
        copy.CopiedFrom = null;
        // A copy under another name or on another item is a material nobody provides, so it is written.
        copy.Provided &= from.Key == to.Key && copy.Name == source.Name;
        // The paths an open mod has the original at say which folder its item's models look in: a copy on
        // that item is written beside them under its new name, one on another item in that item's own folder.
        if (from.Key != to.Key)
        {
            copy.ModPaths.Clear();
            copy.Origins.Clear();
        }
        foreach (var tex in copy.Textures)
        {
            tex.SharedFrom = !shareTextures ? null : tex.IsShared ? tex.SharedFrom : source.Id;
            tex.SharedGamePath = !shareTextures ? string.Empty
                : tex.IsShared ? tex.SharedGamePath   // already shared: keep pointing at the original
                : WrittenPath(from, source, tex);
            // The path an open mod has the original's texture at is the original's: a texture of the copy's own goes under the copy's name.
            tex.GamePath = string.Empty;
            // What the original writes in options stays with the original's item.
            if (from.Key != to.Key)
                tex.Changes.Clear();
        }
        return copy;
    }

    /// <summary>The game path a slot's own texture is written at: the slot's own (typed, or the one an open mod has it at), else <see cref="DefaultPath"/>.</summary>
    internal static string WrittenPath(PortSubject subject, MaterialSetup material, TextureSlot slot)
        => string.IsNullOrWhiteSpace(slot.GamePath) ? DefaultPath(subject, material, slot) : PathNormalizer.GamePath(slot.GamePath);

    /// <summary>A body mod's own path for its skin material, else the one composed from the material's name.</summary>
    internal static string DefaultPath(PortSubject subject, MaterialSetup material, TextureSlot slot)
        => SkinMaterials.TexturePath(subject, material, slot.Type)
           ?? subject.TextureGamePath(MaterialNaming.ComposeTextureName(material.Name, slot.Postfix));

    /// <summary>
    /// A copy of <paramref name="source"/> under the same name, going into <paramref name="place"/>:
    /// the same .mtrl, written again for that option, copied from place <paramref name="from"/>. A slot
    /// <paramref name="readsSlot"/> says yes to (all without it: one written in the default files) reads
    /// what the original writes; any other (one written in an option, which isn't there while only the
    /// copy's option is on) is written again in its place. A slot already reading another material's
    /// texture, or one of variants (which reads what its group's options write), keeps reading. It fills
    /// no group with variants and changes none in an option.
    /// </summary>
    public static MaterialSetup IntoPlace(MaterialSetup source, PortSubject subject, string place, Func<TextureSlot, bool>? readsSlot = null, string? from = null)
    {
        var copy = For(source, subject, subject, [], shareTextures: true);
        copy.Option = place;
        copy.IsOptionCopy = true;
        copy.CopiedFrom = from;
        foreach (var (tex, original) in copy.Textures.Zip(source.Textures))
        {
            if (readsSlot != null && !readsSlot(original) && !original.IsShared && !(original.UseVariants && !original.UseWhiteDummy))
            {
                tex.SharedFrom     = null;
                tex.SharedGamePath = string.Empty;
            }
            tex.UseVariants  = false;
            tex.VariantGroup = null;
            tex.Option       = null;
            tex.Changes.Clear();
        }
        return copy;
    }

    /// <summary>
    /// Points every slot pasted with "keep texture paths" at what its original material writes now, so renaming the
    /// original (or its texture's postfix) carries over to the copies. A slot whose original is gone keeps its path.
    /// </summary>
    public static void FollowOriginals(IReadOnlyList<(PortSubject Subject, MaterialSetup Material)> materials)
    {
        var byId = new Dictionary<Guid, (PortSubject Subject, MaterialSetup Material)>();
        foreach (var entry in materials)
            byId.TryAdd(entry.Material.Id, entry);

        string? Written(Guid id, TextureType type, int depth)
        {
            if (depth > 8 || !byId.TryGetValue(id, out var original)
                || original.Material.Textures.Find(t => t.Type == type) is not { } slot)
                return null;
            if (!slot.IsShared)
                return WrittenPath(original.Subject, original.Material, slot);
            return slot.SharedFrom is { } further ? Written(further, type, depth + 1) ?? slot.SharedGamePath : slot.SharedGamePath;
        }

        foreach (var (_, material) in materials)
        foreach (var tex in material.Textures)
            if (tex.IsShared && tex.SharedFrom is { } from && from != material.Id && Written(from, tex.Type, 0) is { } path)
                tex.SharedGamePath = path;
    }

    /// <summary>A material the build added to an item for its shared links, and what it was copied from.</summary>
    public sealed record SharedCopy(MaterialSetup Copy, PortSubject From, MaterialSetup Source);

    /// <summary>
    /// Turns the shared links of an item's models into materials of its own, for the build: one copy
    /// per material linked to (however many mesh parts use it), appended to <paramref name="materials"/>
    /// and going into <paramref name="place"/>, with each link set to its copy's index. A link whose
    /// material is gone (its item left the pack, or it was removed) keeps the file's own name.
    /// <paramref name="models"/> and <paramref name="materials"/> are the build's own copies: both change.
    /// A texture the original writes into an option other than <paramref name="place"/> (by
    /// <paramref name="texturePlace"/>: item key, material, texture) isn't loaded while only the copy's
    /// place is on, so the copy writes that texture again, into its own place.
    /// </summary>
    public static List<SharedCopy> AddShared(PortSubject subject, List<MaterialSetup> materials, IEnumerable<RaceModelEntry> models,
        Func<uint, Guid, (PortSubject Subject, MaterialSetup Material)?> find, string? place,
        Func<uint, MaterialSetup, TextureSlot, string>? texturePlace = null)
    {
        var copies  = new List<SharedCopy>();
        var indexOf = new Dictionary<(uint Item, Guid Material), int>();
        foreach (var model in models)
        {
            foreach (var link in model.SharedLinks)
            {
                var links = link.Variant < 0 ? model.MaterialLinks : model.EditVariantLinks(link.Variant);
                if (ModelMaterialLinks.Stored(links, link.Slot) != ModelMaterialLinks.Shared)
                    continue;   // the slot was set to something else since

                var key = (link.Item, link.Material);
                if (!indexOf.TryGetValue(key, out var index))
                {
                    index = ModelMaterialLinks.Keep;
                    if (find(link.Item, link.Material) is { } found)
                    {
                        var copy = For(found.Material, found.Subject, subject, materials.Select(m => m.Name), shareTextures: true);
                        copy.Option = place;
                        foreach (var (tex, original) in copy.Textures.Zip(found.Material.Textures))
                        {
                            if (original.IsShared || texturePlace?.Invoke(link.Item, found.Material, original) is not { Length: > 0 } where ||
                                string.Equals(where, place, StringComparison.Ordinal))
                                continue;
                            tex.SharedGamePath = string.Empty;
                            tex.Option = null;
                        }
                        materials.Add(copy);
                        index = materials.Count - 1;
                        copies.Add(new SharedCopy(copy, found.Subject, found.Material));
                    }
                    indexOf[key] = index;
                }
                ModelMaterialLinks.Store(links, link.Slot, index);
            }
            model.SharedLinks.Clear();
        }
        return copies;
    }

    /// <summary>Swaps the source subject's naming stem for the target's, when the name follows it.</summary>
    public static string RetargetName(string name, PortSubject from, PortSubject to)
    {
        static string Stem(PortSubject s, RaceGender? race)
        {
            var n = s.DefaultMaterialName(1, race);   // "mt_c0201h0005_hir_a"
            int cut = n.LastIndexOf('_');
            return cut > 0 ? n[..cut] : n;            // "mt_c0201h0005_hir"
        }

        // Gear is named per gender, so a copied name can follow either of the two stems.
        foreach (var race in new RaceGender?[] { null, RaceInfo.BaseFor(PlayerGender.Female) })
        {
            var fromStem = Stem(from, race);
            if (name.StartsWith(fromStem, StringComparison.OrdinalIgnoreCase))
                return Stem(to, race) + name[fromStem.Length..];
        }
        return name;
    }

    /// <summary>Makes a name unique among <paramref name="taken"/>, by bumping a trailing "_a" letter (or adding one).</summary>
    public static string UniqueName(IReadOnlyCollection<string> taken, string name)
    {
        bool Taken(string n) => taken.Any(t => string.Equals(t, n, StringComparison.OrdinalIgnoreCase));
        if (!Taken(name)) return name;

        bool lettered = name.Length > 2 && name[^2] == '_' && char.IsAsciiLetterLower(name[^1]);
        var stem = lettered ? name[..^2] : name;
        for (char c = lettered ? (char)(name[^1] + 1) : 'b'; c <= 'z'; c++)
            if (!Taken($"{stem}_{c}"))
                return $"{stem}_{c}";
        for (int i = 2; ; i++)
            if (!Taken($"{name}_{i}"))
                return $"{name}_{i}";
    }
}
