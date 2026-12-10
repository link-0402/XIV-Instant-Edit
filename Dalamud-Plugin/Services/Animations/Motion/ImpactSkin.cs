using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// Where an impact layer's areas are on the drawn skin: per area and side, the drawn vertices that weigh its bones, split into a few
/// patches, each one point skinned as its vertices are (<see cref="OpeningSkin.PointOf"/>) with the reach round it. Pure.
/// </summary>
internal static class ImpactSkin
{
    /// <summary>The most patches one side of an area splits into.</summary>
    public const int MaxPatches = 8;
    /// <summary>A vertex is in a side's skin from this share of the highest weight its bones give one vertex.</summary>
    public const float AreaShare = .5f;
    /// <summary>Patches no closer than this, in metres: a smaller area takes fewer.</summary>
    public const float LeastSpacing = .01f;
    /// <summary>A patch reaches this share of its vertices' spread (their root mean square distance from its middle). By eye.</summary>
    public const float ReachShare = .5f;

    /// <summary>
    /// The patches of every area of <see cref="MotionImpacts.AreaList"/> and side in <paramref name="meshes"/> on <paramref name="skeleton"/>,
    /// shaped by <paramref name="shaped"/> as <see cref="OpeningSkin.Measure(IReadOnlyList{SkinnedMesh}, string, SkeletonDescription, IReadOnlyDictionary{string, MotionTransform}?)"/>
    /// shapes an opening. A side's skin is its drawn vertices whose weight on the side's bones is <see cref="AreaShare"/> of the highest or
    /// more; none when no vertex weighs them <see cref="OpeningSkin.LeastWeight"/>. It splits round up to <see cref="MaxPatches"/> seeds,
    /// the most weighed vertex first, then each time the vertex furthest from every seed, while that is <see cref="LeastSpacing"/> away or
    /// more; each vertex joins its nearest seed, and a patch of fewer than <see cref="OpeningSkin.LeastVertices"/> is dropped.
    /// </summary>
    public static ImpactBody Measure(IReadOnlyList<SkinnedMesh> meshes, SkeletonDescription skeleton, IReadOnlyDictionary<string, MotionTransform>? shaped = null)
    {
        var index = MotionEvaluator.Index(skeleton);
        var rest = MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);
        var drawn = meshes.Select(OpeningSkin.Drawn).ToArray();
        var patches = ImmutableArray.CreateBuilder<ImpactPatch>();
        foreach (var area in MotionImpacts.AreaList)
            foreach (var side in BodyJiggleBones.Sides(area))
                patches.AddRange(Side(meshes, drawn, BodyJiggleBones.SkinBones(area, side), index, rest, shaped)
                    .Select(patch => new ImpactPatch(area, side, patch.Parts, patch.Radius)));
        return new ImpactBody(patches.ToImmutable());
    }

    /// <summary>One side's patches over <paramref name="bones"/>, as <see cref="Measure"/> splits them.</summary>
    private static IEnumerable<(ImmutableArray<ImpactPart> Parts, float Radius)> Side(IReadOnlyList<SkinnedMesh> meshes, bool[][] drawn, ImmutableArray<string> bones,
        Dictionary<string, int> index, MotionTransform[] rest, IReadOnlyDictionary<string, MotionTransform>? shaped)
    {
        if (bones.IsEmpty)
            yield break;
        float WeightOf(int m, int v) => bones.Sum(bone => OpeningSkin.Weight(meshes[m], v, bone));
        var highest = 0f;
        for (var m = 0; m < meshes.Count; m++)
            for (var v = 0; v < drawn[m].Length; v++)
                if (drawn[m][v])
                    highest = Math.Max(highest, WeightOf(m, v));
        if (!(highest >= OpeningSkin.LeastWeight))
            yield break;
        var skin = new List<(int Mesh, int Vertex, float Weight)>();
        for (var m = 0; m < meshes.Count; m++)
            for (var v = 0; v < drawn[m].Length; v++)
                if (drawn[m][v] && WeightOf(m, v) is var weight && weight >= AreaShare * highest)
                    skin.Add((m, v, weight));
        if (skin.Count < OpeningSkin.LeastVertices)
            yield break;

        Vector3 At(int k) => meshes[skin[k].Mesh].Positions[skin[k].Vertex];
        var seeds = new List<int>();
        var first = 0;
        for (var k = 1; k < skin.Count; k++)
            if (skin[k].Weight > skin[first].Weight)
                first = k;
        seeds.Add(first);
        var nearest = new float[skin.Count];
        for (var k = 0; k < skin.Count; k++)
            nearest[k] = Vector3.Distance(At(k), At(first));
        while (seeds.Count < MaxPatches)
        {
            var far = 0;
            for (var k = 1; k < skin.Count; k++)
                if (nearest[k] > nearest[far])
                    far = k;
            if (!(nearest[far] >= LeastSpacing))
                break;
            seeds.Add(far);
            for (var k = 0; k < skin.Count; k++)
                nearest[k] = Math.Min(nearest[k], Vector3.Distance(At(k), At(far)));
        }
        var groups = seeds.Select(_ => new List<int>()).ToArray();
        for (var k = 0; k < skin.Count; k++)
        {
            var best = 0;
            for (var s = 1; s < seeds.Count; s++)
                if (Vector3.DistanceSquared(At(k), At(seeds[s])) < Vector3.DistanceSquared(At(k), At(seeds[best])))
                    best = s;
            groups[best].Add(k);
        }
        foreach (var group in groups)
        {
            if (group.Count < OpeningSkin.LeastVertices)
                continue;
            var point = OpeningSkin.PointOf([.. group.Select(k => (meshes[skin[k].Mesh], skin[k].Vertex))], index, rest, shaped);
            if (point == null)
                continue;
            var middle = group.Aggregate(Vector3.Zero, (sum, k) => sum + At(k)) / group.Count;
            var spread = MathF.Sqrt(group.Sum(k => Vector3.DistanceSquared(At(k), middle)) / group.Count);
            yield return ([.. point.Parts.Select(part => new ImpactPart(part.Bone, part.Weight, part.Point))], ReachShare * spread);
        }
    }
}
