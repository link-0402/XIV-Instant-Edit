using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Exact-name retargeting: rest-relative, or for a rebuild for another race (<c>convertsRace</c>) as the game converts a clip
/// borrowed from another race, local rotations copied and translations mapped by the rests' lengths (<see cref="Convert"/>), then
/// the feet planted (<see cref="RaceFeet"/>). Missing animated bones are errors, never discarded
/// tracks, unless the caller chose a target that leaves them out: a missing bone between two
/// kept ones still moves its kept descendants, since their motion is collapsed through it.
/// </summary>
internal sealed class AnimationRetarget
{
    private readonly SkeletonDescription source, target;
    private readonly bool dropMissing, convertsRace;
    private readonly RaceFeet? feet;
    private readonly bool[] tracked;
    public int[] BoneMap { get; }
    public short[] FloatMap { get; }
    public short[] PartitionMap { get; }
    private readonly int[] sourceAncestors, targetAncestors;
    private readonly BoneTransform[] sourceRest, targetRest, sourceReferences, targetReferences;
    private readonly Matrix4x4[] targetHelpers;
    // How far each bone's move from rest is stretched: the bones that place the body (the hips under n_root) by the ratio
    // of the two rests' heights, every other bone 1. Kept 1:1, a lying or sitting pose of a taller race sank by the whole
    // difference (7.8 cm, Hyur male onto Miqo'te female, seen in game 2026-10-27).
    private readonly float[] placementScales;
    public AnimationRetarget(SkeletonDescription source, SkeletonDescription target, AnimationChannels channels, bool dropMissing = false, bool convertsRace = false)
    {
        AnimationSkeleton.Validate(source); AnimationSkeleton.Validate(target);
        this.source = source; this.target = target; this.dropMissing = dropMissing; this.convertsRace = convertsRace;
        // The rests of two races differ 6-9 degrees at the hips and legs: a rest-relative rebuild floated a standing clip's feet
        // 5-8 cm and tilted them up to 15 degrees, the game's own conversion 1-2 cm (measured in game 2026-11-25).
        feet = convertsRace ? RaceFeet.For(source, target) : null;
        // The game copies a tracked bone's rotation even where it is the source's rest, which is not the target's; only an untracked
        // bone sits at the target's rest. A binding that lists no tracks binds every bone.
        tracked = new bool[source.Bones.Length];
        foreach (var bone in channels.Bones.Where(b => b >= 0 && b < tracked.Length)) tracked[bone] = true;
        if (channels.Bones.IsDefaultOrEmpty) Array.Fill(tracked, true);
        var targetNames = target.Bones.Select((b, i) => (b.Name, i)).ToDictionary(b => b.Name, b => b.i, StringComparer.Ordinal);
        BoneMap = source.Bones.Select(b => targetNames.GetValueOrDefault(b.Name, -1)).ToArray();
        FloatMap = channels.Floats.Select(i => Unique(target.FloatNames, source.FloatNames[i], "float channel")).ToArray();
        PartitionMap = channels.Partitions.Select(i => Unique(target.Partitions.Select(p => p.Name).ToImmutableArray(), source.Partitions[i].Name, "partition")).ToArray();
        sourceAncestors = new int[source.Bones.Length]; targetAncestors = new int[source.Bones.Length];
        sourceRest = new BoneTransform[source.Bones.Length]; targetRest = new BoneTransform[source.Bones.Length];
        targetHelpers = new Matrix4x4[source.Bones.Length];
        placementScales = new float[source.Bones.Length];
        var sharedTargets = BoneMap.Where(i => i >= 0).ToHashSet();
        sourceReferences = source.Bones.Select(x => x.Reference).ToArray();
        targetReferences = target.Bones.Select(x => x.Reference).ToArray();
        for (var i = 0; i < source.Bones.Length; i++)
        {
            if (BoneMap[i] < 0) continue;
            var a = source.Bones[i].Parent;
            while (a >= 0 && BoneMap[a] < 0) a = source.Bones[a].Parent;
            var b = target.Bones[BoneMap[i]].Parent;
            while (b >= 0 && !sharedTargets.Contains(b)) b = target.Bones[b].Parent;
            sourceAncestors[i] = a; targetAncestors[i] = b;
            sourceRest[i] = Collapse(source, sourceReferences, i, a);
            targetRest[i] = Collapse(target, targetReferences, BoneMap[i], b);
            placementScales[i] = PlacementScale(a < 0 || source.Bones[a].Parent < 0, sourceRest[i], targetRest[i]);
            var helper = Matrix4x4.Identity;
            for (var p = target.Bones[BoneMap[i]].Parent; p != b; p = target.Bones[p].Parent) helper *= Matrix(target.Bones[p].Reference);
            if (!Matrix4x4.Invert(helper, out targetHelpers[i])) throw new InvalidDataException("A bone in the target skeleton has zero scale.");
        }
        for (var p = 0; p < channels.Partitions.Length; p++)
        {
            var a = source.Partitions[channels.Partitions[p]]; var b = target.Partitions[PartitionMap[p]];
            for (var i = a.Start; i < a.Start + a.Count; i++)
                if (BoneMap[i] >= 0 && (BoneMap[i] < b.Start || BoneMap[i] >= b.Start + b.Count))
                    throw new InvalidDataException($"Partition '{a.Name}' doesn't match the target skeleton's bones.");
        }
    }
    public short[] MapTracks(IEnumerable<short> tracks)
    {
        var result = new List<short>();
        foreach (var sourceBone in tracks)
        {
            if (sourceBone < 0 || sourceBone >= BoneMap.Length)
                throw new InvalidDataException("An animation track points outside the source skeleton.");
            var targetBone = BoneMap[sourceBone];
            // Missing reference-only source helpers may be omitted. Map()
            // separately rejects any missing helper that actually moves.
            if (targetBone >= 0 && !result.Contains((short)targetBone)) result.Add(checked((short)targetBone));
        }
        return result.ToArray();
    }
    private static short Unique(ImmutableArray<string> names, string name, string kind)
    {
        var matches = names.Select((n, i) => (n, i)).Where(v => v.n == name && name.Length > 0).ToArray();
        if (matches.Length != 1) throw new InvalidDataException($"Missing or duplicate target {kind}: {name}.");
        return checked((short)matches[0].i);
    }
    public static bool Meaningful(BoneTransform value, BoneTransform reference) =>
        !AnimationNative.Near(AnimationSkeleton.Transform(value), AnimationSkeleton.Transform(reference), 0.000001f);
    public BoneTransform[] Map(IReadOnlyList<BoneTransform> values)
    {
        if (values.Count != source.Bones.Length) throw new InvalidDataException("Source pose bone count doesn't match the skeleton.");
        var missing = dropMissing ? [] : Enumerable.Range(0, values.Count).Where(i => BoneMap[i] < 0 && Meaningful(values[i], source.Bones[i].Reference)).Select(i => source.Bones[i].Name).ToArray();
        if (missing.Length > 0) throw new InvalidDataException("Target skeleton is missing animated bones: " + string.Join(", ", missing));
        var result = target.Bones.Select(b => b.Reference).ToArray();
        var sourceForTarget = Enumerable.Repeat(-1, target.Bones.Length).ToArray();
        for (var i = 0; i < BoneMap.Length; i++) if (BoneMap[i] >= 0) sourceForTarget[BoneMap[i]] = i;
        // Destination order guarantees that a reparented bone's target parent
        // has already been mapped before its global transform is made local.
        for (var dest = 0; dest < sourceForTarget.Length; dest++)
        {
            var i = sourceForTarget[dest]; if (i < 0) continue;
            var sample = Collapse(source, values, i, sourceAncestors[i]);
            if (!Meaningful(sample, sourceRest[i]) && !(convertsRace && tracked[i])) continue;
            if ((sourceAncestors[i] < 0 ? -1 : BoneMap[sourceAncestors[i]]) != targetAncestors[i])
            {
                var sourceGlobal = Collapse(source, values, i, -1);
                var sourceGlobalRest = Collapse(source, sourceReferences, i, -1);
                var targetGlobalRest = Collapse(target, targetReferences, dest, -1);
                var targetGlobal = Transfer(sourceGlobal, sourceGlobalRest, targetGlobalRest);
                var parent = target.Bones[dest].Parent;
                if (parent < 0) { result[dest] = targetGlobal; continue; }
                var parentGlobal = Collapse(target, result, parent, -1);
                if (!Matrix4x4.Invert(Matrix(parentGlobal), out var inverseParent))
                    throw new InvalidDataException($"Can't retarget bone '{source.Bones[i].Name}' because a parent bone has zero scale.");
                result[dest] = Decompose(Matrix(targetGlobal) * inverseParent);
                continue;
            }
            var retargeted = convertsRace ? Convert(sample, sourceRest[i], targetRest[i]) : Transfer(sample, sourceRest[i], targetRest[i], placementScales[i]);
            result[dest] = Decompose(Matrix(retargeted) * targetHelpers[i]);
        }
        feet?.Plant(values, result);
        return result;
    }
    /// <summary>
    /// The value the game plays on <paramref name="targetRest"/> for <paramref name="value"/>, a track of a clip made on
    /// <paramref name="sourceRest"/>'s race (measured in game 2026-11-02 and, on the legs, 2026-11-25): the rotation copied, the
    /// translation the target's rest plus the move off the source's rest, times the target's rest length over the source's
    /// (unscaled when either is about 0 long). <see cref="Preview.LiveConversion"/> undoes it.
    /// </summary>
    internal static BoneTransform Convert(BoneTransform value, BoneTransform sourceRest, BoneTransform targetRest)
    {
        if (Math.Abs(sourceRest.Scale.X * sourceRest.Scale.Y * sourceRest.Scale.Z) < 1e-12f)
            throw new InvalidDataException("Can't retarget from a reference pose with zero scale.");
        var (from, to) = (sourceRest.Position.Length(), targetRest.Position.Length());
        var ratio = from < 1e-5f || to < 1e-5f ? 1 : to / from;
        return new(targetRest.Position + (value.Position - sourceRest.Position) * ratio, value.Rotation, targetRest.Scale * (value.Scale / sourceRest.Scale));
    }
    /// <summary>
    /// For a bone at the top of the skeleton (<paramref name="placement"/>) that stands above the root at rest, the ratio of
    /// the target's rest height to the source's; otherwise 1. Bones at the root itself (n_throw) have no height to compare.
    /// </summary>
    internal static float PlacementScale(bool placement, BoneTransform sourceRest, BoneTransform targetRest) =>
        placement && sourceRest.Position.Y > .01f && targetRest.Position.Y > .01f ? targetRest.Position.Y / sourceRest.Position.Y : 1;
    /// <summary>
    /// The value that moves <paramref name="targetRest"/> as <paramref name="value"/> moves <paramref name="sourceRest"/>, the
    /// move from rest stretched by <paramref name="placementScale"/> (<see cref="PlacementScale"/>).
    /// </summary>
    internal static BoneTransform Transfer(BoneTransform value, BoneTransform sourceRest, BoneTransform targetRest, float placementScale = 1)
    {
        if (Math.Abs(sourceRest.Scale.X * sourceRest.Scale.Y * sourceRest.Scale.Z) < 1e-12f)
            throw new InvalidDataException("Can't retarget from a reference pose with zero scale.");
        var alignment = Quaternion.Normalize(targetRest.Rotation * Quaternion.Inverse(sourceRest.Rotation));
        return new(targetRest.Position + Vector3.Transform(value.Position - sourceRest.Position, alignment) * placementScale,
            Quaternion.Normalize(targetRest.Rotation * Quaternion.Inverse(sourceRest.Rotation) * value.Rotation),
            targetRest.Scale * (value.Scale / sourceRest.Scale));
    }
    /// <summary>
    /// The track value that gives <paramref name="pose"/> on <paramref name="reference"/> under blend hint <paramref name="hint"/>.
    /// The game applies a deprecated-additive track (1) as delta * reference, a QS product: position delta.t +
    /// delta.r * reference.t, rotation delta.r * reference.r, scale delta.s * reference.s (fitted in game on Smile's
    /// face, 2026-10-10). An additive track (2) adds its position and turns after the reference.
    /// </summary>
    internal static BoneTransform Encode(BoneTransform pose, BoneTransform reference, sbyte hint)
    {
        if (hint == 0) return pose;
        if (hint is not (1 or 2)) throw new InvalidDataException("Unsupported animation blend mode.");
        if (Math.Abs(reference.Scale.X * reference.Scale.Y * reference.Scale.Z) < 1e-12f)
            throw new InvalidDataException("Can't encode this additive animation because the reference pose has zero scale.");
        var inverse = Quaternion.Inverse(reference.Rotation);
        if (hint == 2)
            return new(pose.Position - reference.Position, Quaternion.Normalize(inverse * pose.Rotation), pose.Scale / reference.Scale);
        var rotation = Quaternion.Normalize(pose.Rotation * inverse);
        return new(pose.Position - Vector3.Transform(reference.Position, rotation), rotation, pose.Scale / reference.Scale);
    }
    /// <summary><see cref="Encode(BoneTransform, BoneTransform, sbyte)"/> on values, for loops over every sample of a clip.</summary>
    internal static Motion.MotionTransform Encode(Motion.MotionTransform pose, Motion.MotionTransform reference, sbyte hint)
    {
        if (hint == 0) return pose;
        if (hint is not (1 or 2)) throw new InvalidDataException("Unsupported animation blend mode.");
        if (Math.Abs(reference.Scale.X * reference.Scale.Y * reference.Scale.Z) < 1e-12f)
            throw new InvalidDataException("Can't encode this additive animation because the reference pose has zero scale.");
        var inverse = Quaternion.Inverse(reference.Rotation);
        if (hint == 2)
            return new(pose.Position - reference.Position, Quaternion.Normalize(inverse * pose.Rotation), pose.Scale / reference.Scale);
        var rotation = Quaternion.Normalize(pose.Rotation * inverse);
        return new(pose.Position - Vector3.Transform(reference.Position, rotation), rotation, pose.Scale / reference.Scale);
    }
    internal static float MapFloat(float value, float sourceReference, float targetReference, sbyte hint) =>
        hint == 0 ? value : value - sourceReference + targetReference;
    private static BoneTransform Collapse(SkeletonDescription skeleton, IReadOnlyList<BoneTransform> values, int bone, int ancestor)
    {
        var matrix = Matrix(values[bone]);
        for (var p = skeleton.Bones[bone].Parent; p != ancestor; p = skeleton.Bones[p].Parent) matrix *= Matrix(values[p]);
        return Decompose(matrix);
    }
    private static Matrix4x4 Matrix(BoneTransform t) => Matrix4x4.CreateScale(t.Scale) * Matrix4x4.CreateFromQuaternion(t.Rotation) * Matrix4x4.CreateTranslation(t.Position);
    private static BoneTransform Decompose(Matrix4x4 m)
    {
        if (!Matrix4x4.Decompose(m, out var scale, out var rotation, out var position)) throw new InvalidDataException("Retargeting produced an invalid bone pose.");
        var value = new BoneTransform(position, Quaternion.Normalize(rotation), scale);
        var reconstructed = Matrix(value);
        var error = Math.Abs(m.M11 - reconstructed.M11) + Math.Abs(m.M12 - reconstructed.M12) + Math.Abs(m.M13 - reconstructed.M13) +
            Math.Abs(m.M21 - reconstructed.M21) + Math.Abs(m.M22 - reconstructed.M22) + Math.Abs(m.M23 - reconstructed.M23) +
            Math.Abs(m.M31 - reconstructed.M31) + Math.Abs(m.M32 - reconstructed.M32) + Math.Abs(m.M33 - reconstructed.M33);
        if (error > 0.0001f) throw new InvalidDataException("Retargeting requires bone shear, which the game can't store.");
        return value;
    }
}
