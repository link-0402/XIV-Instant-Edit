using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>The materials fitted to a model, and what the message says about them.</summary>
/// <param name="Materials">One per name in <paramref name="ModelNames"/>, in that order.</param>
/// <param name="ModelNames">The model's material each was made for, as the model names it.</param>
/// <param name="WithDiffuse">How many got a diffuse from the stash.</param>
/// <param name="WithTextures">How many got any texture from the stash.</param>
/// <param name="Candidates">The gear and weapon materials that got a diffuse from the stash, to be made dyeable once the user confirms.</param>
internal sealed record MaterialFitResult(IReadOnlyList<MaterialSetup> Materials, IReadOnlyList<string> ModelNames, int WithDiffuse, int WithTextures,
    IReadOnlyList<DyeableCandidate> Candidates);

/// <summary>
/// One material for each material a model names, for a Build item that has none yet: named as
/// + Material names them, with the stash's textures in their slots and placeholders in the rest. Left
/// on Auto, the model's meshes then land on them by position, as after Match vanilla materials.
/// </summary>
internal static class MaterialFit
{
    public const string GearPreset = "Gear";
    public const string GearWithDiffusePreset = "Gear with Diffuse";

    /// <summary>
    /// The materials a model's meshes need, once each in mesh order: <paramref name="meshMaterials"/> is
    /// each mesh's own material name (see <see cref="ModelFileFacts.Materials"/>). Names alike but for case,
    /// the slash or .mtrl are one; shared body groups (see <see cref="ModelMaterialLinks.IsSharedFeature"/>)
    /// are left out, so the positions are the ones Auto links pair by.
    /// </summary>
    public static IReadOnlyList<string> NeededNames(IReadOnlyList<string> meshMaterials)
    {
        var needed = new List<string>();
        foreach (var name in meshMaterials)
            if (!ModelMaterialLinks.IsSharedFeature(name) && ModelMaterialLinks.IndexOfName(needed, name) < 0)
                needed.Add(name);
        return needed;
    }

    /// <summary>
    /// The materials for a model of <paramref name="subject"/>. Gear and weapons get "Gear with Diffuse"
    /// where the stash has a diffuse on disk for the material, else "Gear"; other subjects get
    /// <paramref name="otherPreset"/> (the one the + Material menu suggests), or the gear rule without one.
    /// Each is named after its position and <paramref name="namingRace"/>, its slots are filled from
    /// <paramref name="texturesFor"/> (a model's material name to the stash's textures, see
    /// <see cref="ModelTextureLookup.Find"/>), and every slot left empty gets its role's
    /// placeholder: a flat normal, a cloth mask, a white index. A Unity material without a diffuse that is one plain
    /// colour gets "Gear with Diffuse" with that colour, and metal colour rows when it is metal. A material with several diffuses on disk
    /// (colour variants) gets them all in its diffuse slot as variants, the one found first first, and so do its normal, mask and
    /// index slots when several files fit them equally (see <see cref="FoundTextures.Looks"/>). The set's maps the
    /// game has no slot for come from the stash's picks, then the set's files in its diffuse's folder, then the maps its
    /// stash material uses elsewhere (see <see cref="SetMaps.Find"/>). A hair never
    /// takes the stash's normal: with a diffuse, its normal is made from it (see <see cref="DiffuseNormal"/>), with
    /// the hair's alpha map as its opacity: the set's opacity map found that way, else the stash material's own texture
    /// named as one, else the one <paramref name="hairAlphaFor"/> finds for the material's name (the diffuse's own alpha without one). A hair's mask the stash has
    /// nothing for is made at its diffuse's size (see <see cref="HairMask"/>). Gear and weapon materials with a diffuse are
    /// listed as candidates to be made dyeable from it, with the part masks the stash found for them (see <see cref="DyeableFit"/>);
    /// none is made dyeable here. Gear materials start Translucent and showing their backfaces (see <see cref="MaterialSetup.NewGearDefaults"/>).
    /// </summary>
    public static MaterialFitResult Fit(IReadOnlyList<string> meshMaterials, Func<string, FoundTextures> texturesFor,
        PortSubject subject, RaceGender? namingRace, MaterialPreset? otherPreset, Func<string, string?>? hairAlphaFor = null)
    {
        var names = NeededNames(meshMaterials);
        var materials = new List<MaterialSetup>();
        var candidates = new List<DyeableCandidate>();
        bool gear = subject.Kind is SubjectKind.Gear or SubjectKind.Weapon or SubjectKind.Minion or SubjectKind.Mount;
        int withDiffuse = 0, withTextures = 0;
        for (int i = 0; i < names.Count; i++)
        {
            // Only what is there counts, so the preset and the slots agree.
            var all = texturesFor(names[i]);
            var found = all.Textures.Where(t => File.Exists(t.Value) || Directory.Exists(t.Value)).ToDictionary(t => t.Key, t => t.Value);
            bool other = !gear && otherPreset != null;
            var color = other || found.ContainsKey(TexturePurpose.Diffuse) ? null : all.Color;
            bool metal = color != null && all.Metal;
            var preset = other ? otherPreset! : Preset(found.ContainsKey(TexturePurpose.Diffuse) || color != null ? GearWithDiffusePreset : GearPreset);
            var material = MaterialSetup.FromPreset(preset, subject.DefaultMaterialName(i + 1, namingRace));
            if (metal)
                material.Template = MaterialPresets.WhiteMetalTemplate;
            MaterialSetup.NewGearDefaults(material);

            // The preset's slots only: a hair has no use for the stash's diffuse, and its normal is made from that diffuse below.
            var slots = material.Textures.Select(t => t.Type).Where(t => material.ShaderType != ShaderType.Hair || t != TextureType.Normal).ToList();
            var applied = StashApply.Fill(material, StashApply.Plan(found, slots).Where(p => slots.Contains(p.Type)).ToList());
            var variants = all.Diffuses.Where(File.Exists).ToList();
            if (variants.Count > 1 && material.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse) is { UseVariants: false } diffuse
                && string.Equals(diffuse.SourcePath, variants[0], StringComparison.OrdinalIgnoreCase))
            {
                diffuse.UseVariants  = true;   // the source stays the first, for when the slot is set back to one file
                diffuse.VariantPaths = variants;
            }
            var maps = SetMaps.Find(found, all.Used, all.Opacity);
            if (material.ShaderType == ShaderType.Hair && maps.Opacity == null)
            {
                if (found.GetValueOrDefault(TexturePurpose.Other) is { } own && MapNames.KindOf(own) is MapKind.Opacity or MapKind.Alpha)
                    maps = maps with { Opacity = own };
                else if (hairAlphaFor?.Invoke(names[i]) is { } alpha)
                    maps = maps with { Opacity = alpha };
            }
            maps.ApplyTo(material);
            if (material.ShaderType == ShaderType.Hair && found.TryGetValue(TexturePurpose.Diffuse, out var hairDiffuse) && File.Exists(hairDiffuse))
            {
                if (material.Textures.FirstOrDefault(t => t.Type == TextureType.Mask) is { UseVariants: false, UseMadeMask: false } mask
                    && string.IsNullOrWhiteSpace(mask.SourcePath))
                {
                    mask.UseHairDiffuseMask = true;
                    mask.SourcePath         = hairDiffuse;
                }
                // The alpha map ApplyTo picked stays in AlphaSourcePath, where the made normal takes it.
                if (material.Textures.FirstOrDefault(t => t.Type == TextureType.Normal) is { UseVariants: false } normal
                    && string.IsNullOrWhiteSpace(normal.SourcePath))
                {
                    normal.UseDiffuseNormal = true;
                    normal.UseAlphaOverlay  = false;
                    normal.SourcePath       = hairDiffuse;
                }
            }
            // With a diffuse the material may be made dyeable, which makes its index.
            if (!found.ContainsKey(TexturePurpose.Diffuse) && all.Index is { } ownIndex && File.Exists(ownIndex)
                && material.Textures.FirstOrDefault(t => t.Type == TextureType.Index && string.IsNullOrWhiteSpace(t.SourcePath)) is { } index)
            {
                index.SourcePath    = ownIndex;
                index.UseWhiteDummy = false;
            }
            foreach (var (type, files) in all.Looks)
                if (material.Textures.FirstOrDefault(t => t.Type == type) is
                        { UseVariants: false, UseWhiteDummy: false, UseMadeMask: false, UseAlphaOverlay: false, UseDiffuseNormal: false, UseHairDiffuseMask: false } look
                    && string.Equals(look.SourcePath, files[0], StringComparison.OrdinalIgnoreCase))
                {
                    look.UseVariants  = true;
                    look.VariantPaths = files.Where(File.Exists).ToList();
                }
            foreach (var slot in material.Textures.Where(t => string.IsNullOrWhiteSpace(t.SourcePath) && !t.UseMadeMask))
            {
                slot.UseWhiteDummy = true;
                if (slot.Type == TextureType.Diffuse && color != null)
                    slot.DummyPreset = color;
                else if (slot.Type == TextureType.Mask && material.ShaderType == ShaderType.Character)
                    slot.DummyPreset = metal ? DummyTextureLibrary.MetalKey : DummyTextureLibrary.ClothKey;
            }

            if (material.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse && !t.UseWhiteDummy) is { } fitted)
            {
                withDiffuse++;
                if (gear)
                    candidates.Add(new DyeableCandidate(i, fitted.SourcePath, found.Count == 1, found.ContainsKey(TexturePurpose.Normal), fitted.UseVariants)
                    {
                        Diffuses = fitted.UseVariants ? fitted.VariantPaths.ToList() : [fitted.SourcePath],
                        Masks    = all.PartMasks.Where(File.Exists).ToList(),
                    });
            }
            if (applied.Count > 0)
                withTextures++;
            materials.Add(material);
        }
        return new MaterialFitResult(materials, names, withDiffuse, withTextures, candidates);
    }

    private static MaterialPreset Preset(string name) => MaterialPresets.All.First(p => p.Name == name);
}
