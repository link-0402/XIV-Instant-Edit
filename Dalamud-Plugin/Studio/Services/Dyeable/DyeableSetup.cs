using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>How a slot's source choices show Dyeable: not at all, greyed out (a diffuse of variants) or to pick.</summary>
internal enum DyeableOffer { Hidden, OneDiffuseOnly, Offered }

/// <summary>
/// When a builder material is made dyeable from its diffuse (Make dyeable at build time): only a character.shpk material
/// the builder writes itself, from one diffuse file. The dyeable diffuse then makes the material's index map and, with
/// Keep shading, its mask.
/// </summary>
internal static class DyeableSetup
{
    /// <summary>The material's diffuse slot that makes it dyeable, or null when none does.</summary>
    public static TextureSlot? DiffuseOf(MaterialSetup mat)
        => mat.ShaderType != ShaderType.Character
            ? null
            : mat.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse && t.UseDyeable && !t.UseVariants
                                               && !t.UseWhiteDummy && !t.IsShared && !string.IsNullOrWhiteSpace(t.SourcePath));

    /// <summary>Whether the slot offers Make dyeable. A material read from a mod or the game keeps its own material file.</summary>
    public static bool Offers(MaterialSetup? mat, TextureSlot tex) => !tex.UseVariants && OffersDiffuse(mat, tex);

    /// <summary>
    /// How a slot's source choices show Dyeable. <paramref name="builds"/> is false where the writers make nothing dyeable
    /// (a material made in Edit mode); a diffuse of variants shows it greyed out, and a slot that is dyeable keeps it.
    /// </summary>
    public static DyeableOffer OfferOf(MaterialSetup? mat, TextureSlot tex, bool builds)
        => !builds ? DyeableOffer.Hidden
         : tex is { Type: TextureType.Diffuse, UseDyeable: true } || Offers(mat, tex) ? DyeableOffer.Offered
         : tex.UseVariants && OffersDiffuse(mat, tex) ? DyeableOffer.OneDiffuseOnly
         : DyeableOffer.Hidden;

    private static bool OffersDiffuse(MaterialSetup? mat, TextureSlot tex)
        => tex.Type == TextureType.Diffuse
           && mat is { ShaderType: ShaderType.Character }
           && string.IsNullOrEmpty(mat.FromMod) && string.IsNullOrEmpty(mat.FromGame);

    /// <summary>Whether the build makes this Index slot from the material's dyeable diffuse.</summary>
    public static bool MakesIndex(MaterialSetup mat, TextureSlot tex)
        => tex.Type == TextureType.Index && DiffuseOf(mat) != null;

    /// <summary>Whether the build lays the dyeable diffuse's shading into this Mask slot.</summary>
    public static bool ShadesMask(MaterialSetup mat, TextureSlot tex)
        => tex.Type == TextureType.Mask && DiffuseOf(mat) is { DyeableKeepShading: true };

    /// <summary>
    /// Whether the build puts the dyeable diffuse's alpha into this Normal slot's blue: one with a file or on its
    /// placeholder. A normal made from the diffuse takes its alpha already, and one with an alpha map keeps that.
    /// </summary>
    public static bool TakesOpacity(MaterialSetup mat, TextureSlot tex)
        => tex is { Type: TextureType.Normal, UseDiffuseNormal: false, UseAlphaOverlay: false, UseVariants: false, IsShared: false }
           && (tex.UseWhiteDummy || !string.IsNullOrWhiteSpace(tex.SourcePath))
           && DiffuseOf(mat) != null;

    /// <summary>What the material at <paramref name="materialIndex"/> is made dyeable from, or null when it is not dyeable.</summary>
    public static DyeableBuildSource? SourceFor(PortItem item, int materialIndex, Func<RaceGender, RaceGender> materialRace)
        => SourceFor(item.Subject, item.Models, item.Materials, materialIndex, materialRace);

    /// <summary>
    /// <see cref="SourceFor(PortItem, int, Func{RaceGender, RaceGender})"/> for a build request, with the material races it
    /// carries. A copy of another item's dyeable material takes the original's source (<see cref="ItemBuildRequest.SharedDyeables"/>).
    /// </summary>
    public static DyeableBuildSource? SourceFor(ItemBuildRequest item, int materialIndex)
        => item.SharedDyeables.GetValueOrDefault(materialIndex)
           ?? SourceFor(item.Subject, item.Models, item.Materials, materialIndex,
               race => item.MaterialRaceByModel.TryGetValue(race.RaceCode, out var mapped) ? mapped : race);

    /// <summary>Whether a material made dyeable from <paramref name="source"/> makes this Index slot from it.</summary>
    public static bool MakesIndex(DyeableBuildSource? source, TextureSlot tex) => source != null && tex.Type == TextureType.Index;

    /// <summary>Whether a material made dyeable from <paramref name="source"/> lays its diffuse's shading into this Mask slot.</summary>
    public static bool ShadesMask(DyeableBuildSource? source, TextureSlot tex) => source is { KeepShading: true } && tex.Type == TextureType.Mask;

    /// <summary>Whether a material made dyeable drops this slot: a copy's diffuse pointing at the original's, which is never written.</summary>
    public static bool DropsSharedDiffuse(DyeableBuildSource? source, TextureSlot tex) => source != null && tex is { Type: TextureType.Diffuse, IsShared: true };

    /// <summary>
    /// The game path each dyeable material of <paramref name="items"/> would write its diffuse to (it writes none), by
    /// <see cref="PathNormalizer.GamePath"/>, with its item and position: a copy pasted with Keep texture paths points there.
    /// </summary>
    public static Dictionary<string, (PortItem Item, int Material)> DiffusePaths(IEnumerable<PortItem> items)
    {
        var paths = new Dictionary<string, (PortItem Item, int Material)>(StringComparer.Ordinal);
        foreach (var item in items)
            for (int m = 0; m < item.Materials.Count; m++)
                if (DiffuseOf(item.Materials[m]) is { } diffuse)
                    paths.TryAdd(PathNormalizer.GamePath(TexturePath(item, item.Materials[m], diffuse)), (item, m));
        return paths;
    }

    /// <summary>The dyeable material whose diffuse <paramref name="mat"/> points at (see <see cref="DiffusePaths"/>), or null.</summary>
    public static (PortItem Item, int Material)? PastedFrom(MaterialSetup mat, IReadOnlyDictionary<string, (PortItem Item, int Material)> paths)
    {
        if (mat.ShaderType != ShaderType.Character)
            return null;
        foreach (var tex in mat.Textures)
            if (tex is { Type: TextureType.Diffuse, IsShared: true } && paths.TryGetValue(PathNormalizer.GamePath(tex.SharedGamePath), out var from))
                return from;
        return null;
    }

    /// <summary>
    /// The materials of a build request that point at a dyeable material's diffuse, as a copy pasted with Keep texture paths does:
    /// that diffuse is never written, so each takes the original's source into <paramref name="shared"/> (by request index), like a
    /// mesh part's copy. One pasted before the original was made dyeable also gets an Index slot pointing at the original's index.
    /// <paramref name="materials"/> are the request's own copies.
    /// </summary>
    public static void TakePasted(IReadOnlyList<PortItem> items, List<MaterialSetup> materials, Dictionary<int, DyeableBuildSource> shared,
        Func<PortItem, Func<RaceGender, RaceGender>> materialRace)
    {
        var paths = DiffusePaths(items);
        if (paths.Count == 0)
            return;
        for (int m = 0; m < materials.Count; m++)
        {
            if (shared.ContainsKey(m) || PastedFrom(materials[m], paths) is not { } from
                || SourceFor(from.Item, from.Material, materialRace(from.Item)) is not { } source)
                continue;
            shared[m] = source;
            var original = from.Item.Materials[from.Material];
            if (materials[m].Textures.Any(t => t.Type == TextureType.Index) || original.Textures.FirstOrDefault(t => t.Type == TextureType.Index) is not { } index)
                continue;
            materials[m].Textures.Add(new TextureSlot
            {
                Type           = TextureType.Index,
                Postfix        = index.Postfix,
                Compression    = index.Compression,
                SharedGamePath = index.IsShared ? index.SharedGamePath : TexturePath(from.Item, original, index),
                Option         = materials[m].Option,
            });
        }
    }

    /// <summary>Where the build writes a slot of the item's material, as <see cref="MaterialCopy.For"/> points a copy at it.</summary>
    private static string TexturePath(PortItem item, MaterialSetup mat, TextureSlot tex)
        => item.Subject.TextureGamePath(MaterialNaming.ComposeTextureName(mat.Name, tex.Postfix));

    private static DyeableBuildSource? SourceFor(PortSubject subject, IReadOnlyList<RaceModelEntry> models, IReadOnlyList<MaterialSetup> materials,
        int materialIndex, Func<RaceGender, RaceGender> materialRace)
    {
        if (materialIndex < 0 || materialIndex >= materials.Count || DiffuseOf(materials[materialIndex]) is not { } diffuse)
            return null;
        return new DyeableBuildSource(diffuse.SourcePath, diffuse.DyeableGrouping, diffuse.DyeableKeepShading, materialIndex,
            DyeableDomain.ModelsOf(subject, models, materials, materialRace));
    }

    /// <summary>Makes the material dyeable from <paramref name="diffuse"/>; a material without an Index slot gets one on its placeholder.</summary>
    public static void Enable(MaterialSetup mat, TextureSlot diffuse)
    {
        diffuse.UseDyeable    = true;
        diffuse.UseVariants   = false;
        diffuse.UseWhiteDummy = false;
        if (mat.Textures.Any(t => t.Type == TextureType.Index))
            return;
        mat.Textures.Add(new TextureSlot
        {
            Type          = TextureType.Index,
            Postfix       = MaterialNaming.DefaultPostfix(TextureType.Index),
            Compression   = TextureCompression.Auto,
            UseWhiteDummy = true,
        });
    }

    public static void Disable(TextureSlot diffuse) => diffuse.UseDyeable = false;

    /// <summary>
    /// The Index slot the dyeable diffuse makes is taken from it (removed, given another role or a source of its own):
    /// Make dyeable ends, so the diffuse is written again. Call it before the change.
    /// </summary>
    public static void ReleaseIndex(MaterialSetup mat, TextureSlot tex)
    {
        if (MakesIndex(mat, tex) && DiffuseOf(mat) is { } diffuse)
            Disable(diffuse);
    }

    /// <summary>A material moved off character.shpk is made dyeable from nothing: every slot goes back to its own file.</summary>
    public static void FollowShader(MaterialSetup mat)
    {
        if (mat.ShaderType == ShaderType.Character)
            return;
        foreach (var slot in mat.Textures)
            Disable(slot);
    }
}
