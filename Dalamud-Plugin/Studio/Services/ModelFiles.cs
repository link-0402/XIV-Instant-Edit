using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Services.Materials;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>A model as the builder writes it: its bytes (the input unchanged when nothing could be done), and whether that fell short of what was asked.</summary>
internal readonly record struct ModelMake(byte[] Bytes, bool Failed, string? Detail);

/// <summary>
/// How a build writes a model, on bytes, so a build and an edit of an open mod write the same file:
/// each mesh pointed at the material the item links it to, checked the way the game reads it, and
/// hair meshes given a second UV map for their opacity.
/// </summary>
internal static class ModelFiles
{
    /// <summary>Whether a model with these links and the item's material names has anything to point at.</summary>
    public static bool Assigns(IReadOnlyList<int>? links, IReadOnlyList<string> written)
        => written.Count > 0 && (links == null || links.Any(l => l != ModelMaterialLinks.Keep));

    /// <summary>Per material name, whether its material is hair, from the item's materials in order.</summary>
    public static List<bool> HairNames(IReadOnlyList<MaterialSetup> materials, int count)
        => Enumerable.Range(0, count).Select(i => i < materials.Count && materials[i].ShaderType == ShaderType.Hair).ToList();

    /// <summary>
    /// The model's meshes pointed at <paramref name="written"/> as <paramref name="links"/> say, then
    /// hair meshes given their second UV map. On any failure the bytes are the input unchanged and
    /// <see cref="ModelMake.Failed"/> says so, with why.
    /// </summary>
    public static ModelMake Make(byte[] data, IReadOnlyList<int>? links, IReadOnlyList<string> written, IReadOnlyList<bool> hair)
    {
        bool assigns = Assigns(links, written);

        IReadOnlyList<string> referenced;
        try
        {
            referenced = ModelMaterialRewriter.ReadMeshMaterials(data);
        }
        catch (Exception ex)
        {
            return assigns
                ? new ModelMake(data, true, $"copied unchanged — could not read its materials ({ex.Message})")
                : new ModelMake(data, false, null);
        }

        var plan = ModelMaterialLinks.Plan(referenced, links, written);
        int changes = ModelMaterialLinks.CountChanges(referenced, plan);
        if (changes == 0)
        {
            var kept = WithHairUv2(data, written, hair, out var uv2);
            return new ModelMake(kept, false, Join(assigns && referenced.Count > 0 ? "materials left unchanged" : null, uv2));
        }

        try
        {
            var rewritten = ModelMaterialRewriter.RewriteMeshes(data, plan);

            // Check the result the way the game reads it, not the way it was written: a material
            // name the string table cannot resolve looks fine in the bytes and loads as nothing.
            var resolved = ModelMaterialRewriter.ReadMeshMaterialsStrict(rewritten);
            if (resolved.Any(string.IsNullOrEmpty)
                || plan.Where((name, i) => name != null && (i >= resolved.Count || resolved[i] != name)).Any())
                return new ModelMake(data, true, "copied unchanged — the rewritten model could not resolve all material names");

            var made = WithHairUv2(rewritten, written, hair, out var uv2);
            return new ModelMake(made, false, Join($"{changes} of {referenced.Count} mesh(es) assigned to this mod's materials", uv2));
        }
        catch (Exception ex)
        {
            return new ModelMake(data, true, $"copied unchanged — could not reassign its materials ({ex.Message})");
        }
    }

    private static string? Join(string? a, string? b) => a == null ? b : b == null ? a : $"{a}; {b}";

    /// <summary>
    /// hair.shpk reads the normal's alpha, the hair's opacity, through the mesh's second UV map. A
    /// model exported with one map gives 0, 0 there, so every pixel reads the alpha map's corner and
    /// the whole hair is cut out. Meshes of the item's hair materials without a second map get a
    /// copy of the first; anything else, or a model that can't take one, is left as it is.
    /// </summary>
    private static byte[] WithHairUv2(byte[] data, IReadOnlyList<string> written, IReadOnlyList<bool> hair, out string? detail)
    {
        detail = null;
        int added = 0;
        string? blocked = null;
        for (int i = 0; i < written.Count && i < hair.Count; i++)
        {
            if (!hair[i])
                continue;
            var name = written[i].TrimStart('/');
            var check = ModelUv2.Check(data, name);
            if (check.WithoutUv2 == 0)
                continue;
            if (!check.CanAdd)
            {
                blocked ??= check.Blocked;
                continue;
            }
            data = ModelUv2.Add(data, name);
            added += check.WithoutUv2;
        }
        if (added > 0)
            detail = $"copied first UV map to second UV map on {added} hair mesh(es) for opacity";
        else if (blocked != null)
            detail = $"hair mesh(es) without a second UV map will be invisible ({blocked})";
        return data;
    }
}
