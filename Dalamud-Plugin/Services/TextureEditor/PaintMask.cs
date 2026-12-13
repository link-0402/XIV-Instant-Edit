using System.Numerics;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.TextureEditor;

/// <summary>
/// The "Only paint on" masks as a weight per texel at the texture's size, 0 to 255. Masks that are on intersect:
/// their weights multiply.
/// </summary>
internal static class PaintMask
{
    /// <summary>
    /// The share of <paramref name="rows"/> (Dawntrail rows 0 to 31) at each texel, read from the index texture at the
    /// nearest texel, as the Material window's mask painting reads it (ramps between pairs included).
    /// </summary>
    public static byte[] Rows(DecodedTexture index, IReadOnlyCollection<int> rows, int width, int height)
    {
        var shares = MaskPainting.Shares(index, rows);
        var (iw, ih) = (index.Width, index.Height);
        var weights = new byte[width * height];
        Parallel.For(0, height, y =>
        {
            var iy = Math.Min(ih - 1, (int)((y + 0.5f) * ih / height));
            for (var x = 0; x < width; x++)
            {
                var share = shares[iy * iw + Math.Min(iw - 1, (int)((x + 0.5f) * iw / width))];
                weights[y * width + x] = (byte)MathF.Round(MathF.Min(share, 1f) * 255f);
            }
        });
        return weights;
    }

    /// <summary> 255 where a triangle of the meshes covers the texel's centre, 0 elsewhere. UVs wrap. </summary>
    public static byte[] Uvs(IReadOnlyList<(Vector2[] Uvs, int[] Indices)> meshes, int width, int height)
    {
        var covered = UvDomain.Covered(meshes, width, height);
        var weights = new byte[covered.Length];
        for (var i = 0; i < covered.Length; i++)
            weights[i] = covered[i] ? (byte)255 : (byte)0;
        return weights;
    }

    /// <summary> Both masks' weights multiplied; one mask alone as it is; null when neither is on. </summary>
    public static byte[]? Combine(byte[]? a, byte[]? b)
    {
        if (a is null || b is null)
            return a ?? b;
        if (a.Length != b.Length)
            throw new ArgumentException("The masks differ in size.", nameof(b));
        var weights = new byte[a.Length];
        for (var i = 0; i < a.Length; i++)
            weights[i] = (byte)((a[i] * b[i] + 127) / 255);
        return weights;
    }
}

/// <summary> Where the masks' inputs come from: the meshes that draw a material, and whether its rows can be masked. </summary>
internal static class PaintMaskSource
{
    /// <summary> The rows mask reads a Dawntrail index map. </summary>
    public static bool RowsAvailable(ColorTableKind kind, bool indexFound) => kind == ColorTableKind.Dawntrail && indexFound;

    /// <summary>
    /// The LOD-0 meshes of <paramref name="model"/> that draw <paramref name="materialGamePath"/>, with the triangles of the
    /// submeshes the character draws (<paramref name="attributeMasks"/>, null for all). A mesh's material name is matched
    /// against the materials the character loaded with the model the way the material preview does, so a body model's
    /// Hyur skin name finds the race's own copy.
    /// </summary>
    public static IReadOnlyList<(Vector2[] Uvs, int[] Indices)> MeshesFor(ModelMesh model, string modelGamePath,
        IReadOnlyCollection<string> loadedMaterials, string materialGamePath, IReadOnlyList<uint>? attributeMasks)
        => PositionedMeshesFor(model, modelGamePath, loadedMaterials, materialGamePath, attributeMasks).Select(mesh => (mesh.Uvs, mesh.Indices)).ToList();

    /// <summary> The meshes <see cref="MeshesFor"/> finds, with their vertex positions: what <see cref="MirrorLayout.Detect"/> reads. </summary>
    public static IReadOnlyList<(Vector3[] Positions, Vector2[] Uvs, int[] Indices)> PositionedMeshesFor(ModelMesh model, string modelGamePath,
        IReadOnlyCollection<string> loadedMaterials, string materialGamePath, IReadOnlyList<uint>? attributeMasks)
    {
        var resources = loadedMaterials.Select(PainterVisibility.NormalizePath).Distinct()
            .ToDictionary(path => path, path => new List<string> { path }, StringComparer.OrdinalIgnoreCase);
        var wanted = PainterVisibility.NormalizePath(materialGamePath);
        var result = new List<(Vector3[] Positions, Vector2[] Uvs, int[] Indices)>();
        foreach (var part in model.Meshes)
        {
            if (part.MaterialIndex < 0 || part.MaterialIndex >= model.Materials.Count)
                continue;
            var resolved = MaterialPreviewBundleBuilder.ResolveMaterialPath(modelGamePath, model.Materials[part.MaterialIndex], resources, new List<string>());
            if (!string.Equals(resolved, wanted, StringComparison.OrdinalIgnoreCase))
                continue;
            var indices = part.Submeshes.Where(submesh => PainterVisibility.Draws(attributeMasks, submesh)).SelectMany(submesh => submesh.Indices).ToArray();
            if (indices.Length > 0)
                result.Add((part.Positions, part.Uvs, indices));
        }
        return result;
    }
}
