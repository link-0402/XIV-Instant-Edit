using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Materials;

/// <summary>One partial skeleton as read at a pick: its bones' names, parents and reference transforms (relative to the parent), and the live pose in model space.</summary>
internal sealed record PickSkeleton(string[] Names, short[] Parents, BoneTransform[] Reference, BoneTransform[] Pose);

/// <summary>
/// A model to trace: its mesh, the joint of each of its bones (from where the model has a vertex to the world,
/// see <see cref="PickMath.Joint"/>), its draw object's world for meshes without skin weights, and the
/// attributes and shapes the game has enabled on it.
/// </summary>
internal sealed record PickTarget(ModelMesh Mesh, Matrix4x4[] Joints, Matrix4x4 World, uint Attributes, uint Shapes);

/// <summary>The nearest triangle under the ray: which target and mesh it is on, how far along the ray, and the UV there.</summary>
internal readonly record struct PickHit(int Target, ModelMeshPart Part, float Distance, Vector2 Uv);

/// <summary>A material an open Material window shows on the character: the paths it is loaded under and its current document.</summary>
internal sealed record OpenMaterial(IReadOnlyCollection<string> Paths, MaterialDocument Document);

/// <summary>
/// The pick from the posed gear to the row, free of the game: the bones' joints, the posed vertices, the nearest
/// drawn triangle under the ray, whether its material has a row to copy, and the names the result shows.
/// </summary>
internal static class LookTrace
{
    private static readonly string[] GearSlots = ["Head", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "Right ring", "Left ring"];

    /// <summary>Each bone's bind place and live pose, by name; when skeletons share a bone (a face's j_kao), the first (the body) gives it.</summary>
    public static Dictionary<string, (Matrix4x4 Bind, Matrix4x4 Pose)> Bones(IReadOnlyList<PickSkeleton> skeletons)
    {
        var bones = new Dictionary<string, (Matrix4x4, Matrix4x4)>(StringComparer.Ordinal);
        foreach (var skeleton in skeletons)
        {
            var bind = PickMath.Bind(skeleton.Reference, skeleton.Parents);
            for (var i = 0; i < skeleton.Names.Length && i < skeleton.Pose.Length; i++)
                bones.TryAdd(skeleton.Names[i], (bind[i], CharacterSend.CharacterWeaponPlacer.Matrix(skeleton.Pose[i], rigid: false)));
        }
        return bones;
    }

    /// <summary>
    /// The joint of each of a model's bones, into the world: the racial deformer's matrix for the bone (<paramref name="reshape"/>,
    /// when the model is another race's), then the bone's <see cref="PickMath.Joint"/>, then the draw object's world. A bone
    /// the skeleton lacks stays at rest.
    /// </summary>
    public static Matrix4x4[] Joints(IReadOnlyList<string> modelBones, IReadOnlyDictionary<string, (Matrix4x4 Bind, Matrix4x4 Pose)> bones, Matrix4x4 world,
        Func<string, RacialDeformer.Affine>? reshape)
    {
        var joints = new Matrix4x4[modelBones.Count];
        for (var i = 0; i < joints.Length; i++)
        {
            var deform = reshape == null ? Matrix4x4.Identity : PickMath.Matrix(reshape(modelBones[i]));
            joints[i] = deform * (bones.TryGetValue(modelBones[i], out var bone) ? PickMath.Joint(bone.Bind, bone.Pose) : Matrix4x4.Identity) * world;
        }
        return joints;
    }

    /// <summary>A mesh's vertices where the pose puts them in the world (see <see cref="PickMath.Skin"/>); a mesh without skin weights moves with its draw object.</summary>
    public static Vector3[] Posed(ModelMeshPart part, Matrix4x4[] joints, Matrix4x4 world)
    {
        var posed = new Vector3[part.Positions.Length];
        if (part.Skin is not { } skin)
        {
            for (var v = 0; v < posed.Length; v++)
                posed[v] = Vector3.Transform(part.Positions[v], world);
            return posed;
        }
        var n = skin.Influences;
        for (var v = 0; v < posed.Length; v++)
            posed[v] = PickMath.Skin(part.Positions[v], skin.Bones.AsSpan(v * n, n), skin.Weights.AsSpan(v * n, n), joints);
        return posed;
    }

    /// <summary>
    /// The nearest triangle the ray hits on the parts the game draws: a part is drawn while all of its attributes
    /// are enabled, and an enabled shape draws its own vertices in place of the mesh's (later shapes win).
    /// </summary>
    public static PickHit? Nearest(IReadOnlyList<PickTarget> targets, Vector3 origin, Vector3 direction)
    {
        PickHit? nearest = null;
        for (var t = 0; t < targets.Count; t++)
        {
            var target = targets[t];
            var swaps = Swaps(target.Mesh, target.Shapes);
            foreach (var part in target.Mesh.Meshes)
            {
                var drawn = part.Submeshes.Where(submesh => (submesh.AttributeMask & ~target.Attributes) == 0).ToList();
                if (drawn.Count == 0)
                    continue;
                var posed = Posed(part, target.Joints, target.World);
                swaps.TryGetValue(part.MeshIndex, out var swap);
                foreach (var submesh in drawn)
                    for (var i = 0; i + 2 < submesh.Indices.Length; i += 3)
                    {
                        int Vertex(int corner) => swap != null && swap.TryGetValue(submesh.MeshIndexStart + i + corner, out var shaped) ? shaped : submesh.Indices[i + corner];
                        var (a, b, c) = (Vertex(0), Vertex(1), Vertex(2));
                        if (!PickMath.Hit(origin, direction, posed[a], posed[b], posed[c], out var distance, out var barycentric) || distance >= (nearest?.Distance ?? float.MaxValue))
                            continue;
                        nearest = new PickHit(t, part, distance, PickMath.Uv(part.Uvs[a], part.Uvs[b], part.Uvs[c], barycentric));
                    }
            }
        }
        return nearest;
    }

    // Per mesh, the indices (counted from the mesh's first) the enabled shapes draw other vertices at, as HeelsMeasure applies them.
    private static Dictionary<int, Dictionary<int, int>> Swaps(ModelMesh mesh, uint shapes)
    {
        var swaps = new Dictionary<int, Dictionary<int, int>>();
        for (var s = 0; s < mesh.Shapes.Count && s < 32; s++)
        {
            if ((shapes & (1u << s)) == 0)
                continue;
            foreach (var shapeMesh in mesh.Shapes[s].Meshes)
            {
                if (!swaps.TryGetValue(shapeMesh.MeshIndex, out var swap))
                    swaps[shapeMesh.MeshIndex] = swap = [];
                for (var i = 0; i < shapeMesh.Indices.Length; i++)
                    swap[shapeMesh.Indices[i]] = shapeMesh.Vertices[i];
            }
        }
        return swaps;
    }

    /// <summary>
    /// Whether a material has a row to pick: a Dawntrail table on a shader that reads one (as the Material window
    /// shows its rows), and not characterlegacy.shpk, whose rows mean other things.
    /// </summary>
    public static LookPickFailure Usable(string shaderPackage, bool editable, ColorTable? table)
    {
        if (LegacyConversion.IsLegacyShader(shaderPackage))
            return LookPickFailure.LegacyShader;
        if (!editable)
            return LookPickFailure.Unreadable;
        return table is { Kind: ColorTableKind.Dawntrail } && (ShaderPackages.Get(shaderPackage)?.SamplesColorTable ?? true)
            ? LookPickFailure.None
            : LookPickFailure.NoColourTable;
    }

    /// <summary>
    /// The game path a character loaded a model under, which names the race the model was made for: a game file's
    /// own name, else a path Penumbra lists for the file (the character's own race first, then the first that names
    /// a race), else the file's own name.
    /// </summary>
    public static string ModelGamePath(string handleFile, IReadOnlyDictionary<string, HashSet<string>>? resolved, int characterRace)
    {
        var file = MaterialPathMatch.Normalize(handleFile);
        if (!Path.IsPathRooted(file) || resolved == null)
            return file;
        var drawn = PainterVisibility.NormalizePath(file);
        var paths = resolved.Where(entry => PainterVisibility.NormalizePath(entry.Key) == drawn)
            .SelectMany(entry => entry.Value)
            .Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
        return paths.FirstOrDefault(path => ModelSkeletonPaths.Parse(path) is { Human: true } key && key.GenderRace == characterRace)
               ?? paths.FirstOrDefault(path => ModelSkeletonPaths.Parse(path) is { Human: true })
               ?? paths.FirstOrDefault()
               ?? file;
    }

    /// <summary>What the pick names a model by: a person's gear slot, the weapon's hand, or otherwise its number.</summary>
    public static string SlotName(DrawObjectKind kind, int slot, bool human) => kind switch
    {
        DrawObjectKind.MainHand => "Main hand",
        DrawObjectKind.OffHand => "Off hand",
        _ when human && slot >= 0 && slot < GearSlots.Length => GearSlots[slot],
        _ => $"Model {slot + 1}",
    };

    /// <summary>The row the index texture shows most at a UV (see <see cref="LookMath.SampleAt"/>).</summary>
    public static int RowAt(DecodedTexture index, Vector2 uv)
    {
        var (pair, topWeight) = LookMath.SampleAt(index, uv);
        return LookMath.DominantRow(pair, topWeight);
    }
}
