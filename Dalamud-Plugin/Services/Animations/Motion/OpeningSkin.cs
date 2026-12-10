using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A drawn mesh as the game skins it: positions in the skeleton's rest space (after the racial deformer), the bone table,
/// per-vertex bone-table indices and weights (Influences each), and the drawn triangles (three vertex indices each).
/// </summary>
internal sealed record SkinnedMesh(Vector3[] Positions, string[] Bones, byte[] BlendIndices, float[] BlendWeights, int Influences, int[] Triangles);

/// <summary>A body's two skin openings, null for one its drawn skin doesn't show.</summary>
internal sealed record BodyOpenings(SkinPoint? Vagina, SkinPoint? Anus)
{
    /// <summary>The skin opening of <paramref name="target"/>.</summary>
    public SkinPoint? For(PenetrationTarget target) => target == PenetrationTarget.Anus ? Anus : Vagina;
}

/// <summary>Where an opening bone opens the drawn skin: the skin it weighs most, as a point skinned across the bones that weigh it. Pure.</summary>
internal static class OpeningSkin
{
    /// <summary>A vertex is in the patch from this share of the bone's highest weight.</summary>
    public const float PatchShare = 0.75f;
    /// <summary>A bone that weighs no drawn vertex this much opens no skin.</summary>
    public const float LeastWeight = 0.1f;
    /// <summary>The fewest vertices a patch takes.</summary>
    public const int LeastVertices = 3;

    private const float Tiny = 1e-6f;

    /// <summary>
    /// The skin <paramref name="openingBone"/> opens in <paramref name="meshes"/>, on <paramref name="skeleton"/>: the drawn vertices it
    /// weighs from <see cref="PatchShare"/> of its highest weight on, as one point skinned as those vertices are, each bone that weighs
    /// them (and the skeleton has) carrying its mean weight over the patch and its weighted mean of their places in its own rest space.
    /// With <paramref name="shaped"/> (each bone's model-space place in the rest pose with Customize+ applied; a bone it lacks is as at
    /// rest) each part's point is where its shaped bone takes it, back in the bone's rest space. Null when the bone weighs no drawn
    /// vertex <see cref="LeastWeight"/> or the patch has fewer than <see cref="LeastVertices"/>.
    /// </summary>
    public static SkinPoint? Measure(IReadOnlyList<SkinnedMesh> meshes, string openingBone, SkeletonDescription skeleton,
        IReadOnlyDictionary<string, MotionTransform>? shaped = null)
    {
        var highest = 0f;
        foreach (var mesh in meshes)
        {
            var drawn = Drawn(mesh);
            for (var v = 0; v < drawn.Length; v++)
                if (drawn[v])
                    highest = Math.Max(highest, Weight(mesh, v, openingBone));
        }
        if (!(highest >= LeastWeight))
            return null;
        var patch = new List<(SkinnedMesh Mesh, int Vertex)>();
        foreach (var mesh in meshes)
        {
            var drawn = Drawn(mesh);
            for (var v = 0; v < drawn.Length; v++)
                if (drawn[v] && Weight(mesh, v, openingBone) >= PatchShare * highest)
                    patch.Add((mesh, v));
        }
        if (patch.Count < LeastVertices)
            return null;

        var index = MotionEvaluator.Index(skeleton);
        var rest = MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);
        return PointOf(patch, index, rest, shaped);
    }

    /// <summary>
    /// <paramref name="patch"/>'s vertices as one point skinned as they are, as <see cref="Measure(IReadOnlyList{SkinnedMesh}, string, SkeletonDescription, IReadOnlyDictionary{string, MotionTransform}?)"/>
    /// builds it: each bone that weighs them and <paramref name="index"/> has carries its mean weight over the patch and its weighted mean of
    /// their places in its rest space (<paramref name="rest"/>, the skeleton's rest pose in model space), shaped by <paramref name="shaped"/>.
    /// </summary>
    internal static SkinPoint? PointOf(IReadOnlyList<(SkinnedMesh Mesh, int Vertex)> patch, Dictionary<string, int> index, MotionTransform[] rest,
        IReadOnlyDictionary<string, MotionTransform>? shaped)
    {
        var sums = new Dictionary<string, (float Weight, Vector3 Point)>(StringComparer.Ordinal);
        foreach (var (mesh, v) in patch)
            for (var i = 0; i < mesh.Influences; i++)
            {
                var at = v * mesh.Influences + i;
                if (at >= mesh.BlendWeights.Length || at >= mesh.BlendIndices.Length || mesh.BlendIndices[at] >= mesh.Bones.Length)
                    continue;
                var w = mesh.BlendWeights[at];
                var bone = mesh.Bones[mesh.BlendIndices[at]];
                if (!(w > 0) || !index.TryGetValue(bone, out var b))
                    continue;
                var (weight, point) = sums.GetValueOrDefault(bone);
                sums[bone] = (weight + w, point + w * RestInverse(rest[b], mesh.Positions[v]));
            }
        var parts = new List<SkinPart>(sums.Count);
        foreach (var (bone, (weight, sum)) in sums)
        {
            var point = sum / weight;
            if (shaped != null && shaped.TryGetValue(bone, out var place))
                point = RestInverse(rest[index[bone]], place.Position + Vector3.Transform(point * place.Scale, Quaternion.Normalize(place.Rotation)));
            parts.Add(new SkinPart(bone, weight / patch.Count, point));
        }
        return SkinPoint.From(parts);
    }

    /// <summary>Both openings of <paramref name="meshes"/> on <paramref name="skeleton"/>: <c>iv_omanko</c>'s and <c>iv_koumon</c>'s (<see cref="MotionPenetrations.Opening"/>).</summary>
    public static BodyOpenings Measure(IReadOnlyList<SkinnedMesh> meshes, SkeletonDescription skeleton, IReadOnlyDictionary<string, MotionTransform>? shaped = null) =>
        new(Measure(meshes, MotionPenetrations.Opening(PenetrationTarget.Vagina), skeleton, shaped),
            Measure(meshes, MotionPenetrations.Opening(PenetrationTarget.Anus), skeleton, shaped));

    /// <summary>Which of <paramref name="mesh"/>'s vertices a drawn triangle uses.</summary>
    internal static bool[] Drawn(SkinnedMesh mesh)
    {
        var drawn = new bool[mesh.Positions.Length];
        for (var t = 0; t + 2 < mesh.Triangles.Length; t += 3)
            for (var k = 0; k < 3; k++)
                if (mesh.Triangles[t + k] is >= 0 and var v && v < drawn.Length)
                    drawn[v] = true;
        return drawn;
    }

    /// <summary>The weight vertex <paramref name="v"/> gives <paramref name="bone"/>, over every influence that names it.</summary>
    internal static float Weight(SkinnedMesh mesh, int v, string bone)
    {
        var weight = 0f;
        for (var i = 0; i < mesh.Influences; i++)
        {
            var at = v * mesh.Influences + i;
            if (at < mesh.BlendWeights.Length && at < mesh.BlendIndices.Length && mesh.BlendIndices[at] < mesh.Bones.Length &&
                mesh.Bones[mesh.BlendIndices[at]] == bone && mesh.BlendWeights[at] > 0)
                weight += mesh.BlendWeights[at];
        }
        return weight;
    }

    /// <summary>A model-space point in the space of a bone at <paramref name="place"/>: the exact inverse of <see cref="SkinPoint.At"/>'s placing.</summary>
    private static Vector3 RestInverse(MotionTransform place, Vector3 point)
    {
        var turned = Vector3.Transform(point - place.Position, Quaternion.Inverse(Quaternion.Normalize(place.Rotation)));
        return new Vector3(Divide(turned.X, place.Scale.X), Divide(turned.Y, place.Scale.Y), Divide(turned.Z, place.Scale.Z));
    }

    private static float Divide(float value, float by) => MathF.Abs(by) > Tiny ? value / by : value;
}
