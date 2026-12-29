using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>How a slot's source choices show Dyeable: not at all, or to pick.</summary>
internal enum DyeableOffer { Hidden, Offered }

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

    /// <summary>
    /// How a slot's source choices show Dyeable. <paramref name="builds"/> is false where the writers make nothing dyeable
    /// (a material made in Edit mode); a diffuse of colour variants offers it too (made from one of them), and a slot that is
    /// dyeable keeps it. A material read from a mod or the game, or replaced by a file, keeps its own material file.
    /// </summary>
    public static DyeableOffer OfferOf(MaterialSetup? mat, TextureSlot tex, bool builds)
        => builds && (tex is { Type: TextureType.Diffuse, UseDyeable: true } || OffersDiffuse(mat, tex)) ? DyeableOffer.Offered : DyeableOffer.Hidden;

    private static bool OffersDiffuse(MaterialSetup? mat, TextureSlot tex)
        => tex.Type == TextureType.Diffuse
           && mat is { ShaderType: ShaderType.Character, SourcePath: "", Provided: false }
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
        => MaterialCopy.WrittenPath(item.Subject, mat, tex);

    private static DyeableBuildSource? SourceFor(PortSubject subject, IReadOnlyList<RaceModelEntry> models, IReadOnlyList<MaterialSetup> materials,
        int materialIndex, Func<RaceGender, RaceGender> materialRace)
    {
        if (materialIndex < 0 || materialIndex >= materials.Count || DiffuseOf(materials[materialIndex]) is not { } diffuse)
            return null;
        return new DyeableBuildSource(diffuse.SourcePath, diffuse.DyeableGrouping, diffuse.DyeableKeepShading, materialIndex,
            DyeableDomain.ModelsOf(subject, models, materials, materialRace),
            diffuse.DyeableMasks.Count > 0 ? diffuse.DyeableMasks.Select(m => new DyeableMaskSource(m.Path, m.Dye)).ToList() : null, diffuse.DyeableEdits);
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
    /// A slot with variants about to be made dyeable takes one of them as its file (see <see cref="TextureSources.VariantImages"/>):
    /// the one it has when that is among them, else the first. A slot on File keeps a readable image file of its own. An older
    /// slot whose variants are a folder gets the folder's images as its list, as adding variants does, so going back to
    /// Variants keeps them.
    /// </summary>
    public static void PickVariantSource(TextureSlot tex)
    {
        var images = TextureSources.VariantImages(tex);
        if (images.Count == 0 || images.Contains(tex.SourcePath, StringComparer.OrdinalIgnoreCase)
            || !tex.UseVariants && IsImageFile(tex.SourcePath))
            return;
        if (tex.VariantPaths.Count == 0)
            tex.VariantPaths.AddRange(images);
        tex.SourcePath = images[0];
    }

    /// <summary>Which of the slot's variants its file is, or -1 when it is none of them (a file browsed on File mode).</summary>
    public static int VariantIndexOf(TextureSlot tex)
        => tex.VariantPaths.FindIndex(p => string.Equals(p, tex.SourcePath, StringComparison.OrdinalIgnoreCase));

    private static bool IsImageFile(string path)
        => !string.IsNullOrWhiteSpace(path) && TextureSources.ImageExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant()) && System.IO.File.Exists(path);

    /// <summary>Adds the image files to the diffuse's part masks, each on Auto, skipping ones it has; returns how many were added.</summary>
    public static int AddMasks(TextureSlot diffuse, IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || diffuse.DyeableMasks.Exists(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase)))
                continue;
            diffuse.DyeableMasks.Add(new DyeableMask { Path = path });
            added++;
        }
        return added;
    }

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
