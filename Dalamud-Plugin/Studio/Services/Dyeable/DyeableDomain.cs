using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary> One race model file the build writes: its mesh links and the material names it writes for that race. </summary>
internal sealed record DyeableModelRef(string Path, int[] Links, string[] Written);

/// <summary>
/// The texels a builder material's meshes draw, found through the item's own material links, so Make dyeable
/// ignores the empty space of the texture sheet.
/// </summary>
internal static class DyeableDomain
{
    /// <summary>
    /// Every race model that builds from a file; a model of variants counts its first file that is set.
    /// <paramref name="materialRace"/> takes a model's race to the race its materials are written under, as the build has it.
    /// </summary>
    public static IReadOnlyList<DyeableModelRef> ModelsOf(PortItem item, Func<RaceGender, RaceGender> materialRace)
        => ModelsOf(item.Subject, item.Models, item.Materials, materialRace);

    /// <summary> <see cref="ModelsOf(PortItem, Func{RaceGender, RaceGender})"/> for an item's parts, as a build request carries them. </summary>
    public static IReadOnlyList<DyeableModelRef> ModelsOf(PortSubject subject, IReadOnlyList<RaceModelEntry> models,
        IReadOnlyList<MaterialSetup> materials, Func<RaceGender, RaceGender> materialRace)
    {
        var result = new List<DyeableModelRef>();
        foreach (var model in models)
        {
            if (model.UseDummy)
                continue;
            var variant = model.UseVariants ? model.VariantPaths.FindIndex(p => !string.IsNullOrWhiteSpace(p)) : -1;
            var path = variant >= 0 ? model.VariantPaths[variant] : model.UseVariants ? null : model.SourcePath;
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var written = ModelMaterialLinks.WrittenNames(subject, materials, materialRace(model.RaceGender));
            result.Add(new DyeableModelRef(path, model.LinksOf(variant)?.ToArray() ?? [], written.ToArray()));
        }
        return result;
    }

    /// <summary>
    /// Every LOD-0 mesh the build puts on the material, with all its submeshes' indices joined. <paramref name="referenced"/>
    /// is the material name of every LOD-0 mesh, empty ones included (<see cref="ModelMaterialRewriter.ReadMeshMaterials"/>),
    /// which is what the links count; the reader leaves empty meshes out of <paramref name="model"/>.
    /// </summary>
    public static IReadOnlyList<(Vector2[] Uvs, int[] Indices)> Meshes(ModelMesh model, IReadOnlyList<string> referenced,
        DyeableModelRef reference, int materialIndex)
    {
        var result = new List<(Vector2[] Uvs, int[] Indices)>();
        foreach (var part in model.Meshes)
        {
            var slot = part.MeshIndex - model.Lod0MeshIndex;
            if (slot < 0 || slot >= referenced.Count
                || ModelMaterialLinks.Resolve(ModelMaterialLinks.Stored(reference.Links, slot), slot, referenced, reference.Written) != materialIndex)
                continue;
            result.Add((part.Uvs, part.Submeshes.SelectMany(s => s.Indices).ToArray()));
        }
        return result;
    }

    /// <summary>
    /// The island id of each texel, from the meshes of every model; null when no mesh of any model reads the material, so
    /// <see cref="DyeableParts.Find"/> falls back to the diffuse's alpha as Make dyeable does.
    /// </summary>
    public static int[]? Build(IReadOnlyList<DyeableModelRef> models, int materialIndex, int width, int height)
    {
        var meshes = new List<(Vector2[] Uvs, int[] Indices)>();
        foreach (var reference in models)
        {
            ModelMesh model;
            IReadOnlyList<string> referenced;
            try
            {
                var bytes = File.ReadAllBytes(reference.Path);
                model = ModelMeshReader.Read(bytes);
                referenced = ModelMaterialRewriter.ReadMeshMaterials(bytes);
            }
            catch (Exception)
            {
                continue;
            }
            meshes.AddRange(Meshes(model, referenced, reference, materialIndex));
        }
        return meshes.Count > 0 ? UvDomain.Build(meshes, width, height) : null;
    }
}
