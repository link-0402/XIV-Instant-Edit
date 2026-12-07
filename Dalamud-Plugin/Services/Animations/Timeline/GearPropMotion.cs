using System.Collections.Immutable;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>Where a prop hangs on its owner: the attach bone, and the attach table's offset, turn and scale on it.</summary>
internal readonly record struct PropAttach(string Bone, Vector3 Offset, Quaternion Rotation, Vector3 Scale);

/// <summary>
/// A bending prop's own motion as numbers: its base on the prop's skeleton (following its owner, still, or as saved), its layers
/// on top, and the result read <see cref="TimelineTemplates.AnimationDelay"/> frames ahead, as the prop's clip starts that late.
/// No Havok and no Dalamud; <see cref="GearPropHavok.ChainClip"/> decodes what goes in and compresses what comes out.
/// The owner's model space composes as that bake's does (a parent's scale stretches its child's offset), so Follows gives the
/// values a prop without motion of its own gets; the prop's own model space is the layer engine's (<see cref="MotionEvaluator.ModelSpace"/>).
/// </summary>
internal static class GearPropMotion
{
    /// <summary>A wrapped time this close to the clip's end is its start, as one exactly on the end is: float noise picks neither.</summary>
    private const float WrapNoise = 1e-4f;

    /// <summary>How far a slot bone may sit from its rest and still count as resting: a thousandth of a millimetre, and as much of a turn.</summary>
    private const float RestNoise = 1e-6f;

    /// <summary>
    /// The prop's skeleton from its <paramref name="layout"/> and each bone's rest: named <c>n_root</c>, its first bone the root.
    /// The fingerprint changes with any name, parent or rest.
    /// </summary>
    public static SkeletonDescription Skeleton(ImmutableArray<GearPropBone> layout, IReadOnlyList<BoneTransform> rests)
    {
        if (layout.IsDefaultOrEmpty || rests.Count != layout.Length)
            throw new InvalidDataException("Each bone in the prop skeleton needs a rest pose.");
        var bones = ImmutableArray.CreateBuilder<SkeletonBone>(layout.Length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < layout.Length; i++)
        {
            var bone = new SkeletonBone(layout[i].Name, i == 0 ? (short)-1 : layout[i].Parent, 0, rests[i]);
            bones.Add(bone);
            hash.AppendData(Encoding.UTF8.GetBytes(bone.Name));
            hash.AppendData(new byte[] { 0 });
            hash.AppendData(BitConverter.GetBytes(bone.Parent));
            var rest = bone.Reference;
            foreach (var value in (ReadOnlySpan<float>)[rest.Position.X, rest.Position.Y, rest.Position.Z, rest.Rotation.X, rest.Rotation.Y, rest.Rotation.Z,
                         rest.Rotation.W, rest.Scale.X, rest.Scale.Y, rest.Scale.Z])
                hash.AppendData(BitConverter.GetBytes(value));
        }
        return new SkeletonDescription("n_root", Convert.ToHexString(hash.GetHashAndReset()), bones.MoveToImmutable(), [], [], []);
    }

    /// <summary>
    /// The prop's motion before its layers, on <paramref name="prop"/> with <paramref name="body"/>'s length, samples and loop, in the
    /// owner's frames (no delay). Follows: a top-level item bone sits where the owner's bone of that name is from the attach point,
    /// every other item bone copies the owner's bone, and the slot's bones rest. Still: every bone rests, a top-level one where the
    /// owner's rest pose has it from the attach point (the prop's own rest when the owner lacks the bone), so it needs only the attach
    /// bone. As saved: <paramref name="saved"/>, read <see cref="TimelineTemplates.AnimationDelay"/> frames earlier with wraparound so
    /// <see cref="Shifted"/> puts it back, and by fraction of its length when that isn't the body's; Follows without one.
    /// </summary>
    /// <exception cref="InvalidDataException">The owner's skeleton lacks a bone the base needs, or the clips don't fit the prop.</exception>
    public static MotionClip Base(MotionClip body, SkeletonDescription prop, ImmutableArray<GearPropBone> layout, PropAttach attach, PropBase kind,
        MotionClip? saved)
    {
        var slot = SlotCount(layout);
        if (layout.Length != prop.Bones.Length)
            throw new InvalidDataException("The prop skeleton does not match its bone layout.");
        var clip = new MotionClip(prop, body.Duration, body.Samples) { Loops = body.Loops };
        if (kind == PropBase.AsSaved && saved != null)
        {
            if (saved.Bones != clip.Bones)
                throw new InvalidDataException("The prop's saved motion does not match its skeleton.");
            var lead = TimelineTemplates.AnimationDelay / (float)TimelineDocument.Fps;
            for (var i = 0; i < clip.Samples; i++)
            {
                var time = Wrapped(body.Time(i) - lead, body.Duration);
                if (saved.Duration != body.Duration)
                    time = body.Duration > 0 ? time / body.Duration * saved.Duration : 0;
                var pose = saved.Pose(time * TimelineDocument.Fps);
                for (var b = 0; b < pose.Length; b++)
                    clip.Set(i, b, pose[b]);
            }
            return clip;
        }

        var names = MotionEvaluator.Index(body.Skeleton);
        int Bone(string name) => names.TryGetValue(name, out var index) ? index : throw new InvalidDataException($"The character's skeleton is missing bone {name}.");
        var anchor = Bone(attach.Bone);
        var offset = new MotionTransform(attach.Offset, attach.Rotation, attach.Scale);
        var rest = new MotionTransform[prop.Bones.Length];
        for (var b = 0; b < rest.Length; b++)
            rest[b] = MotionTransform.From(prop.Bones[b].Reference);

        if (kind == PropBase.Still)
        {
            var model = Model(body.Skeleton, [.. body.Skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);
            var root = Then(model[anchor], offset);
            for (var b = slot; b < rest.Length; b++)
                if (layout[b].TopLevel)
                    rest[b] = Relative(root, names.TryGetValue(layout[b].Name, out var known) ? model[known] : rest[b]);
            for (var i = 0; i < clip.Samples; i++)
                for (var b = 0; b < rest.Length; b++)
                    clip.Set(i, b, rest[b]);
            return clip;
        }

        var bones = new int[rest.Length - slot];
        for (var b = slot; b < rest.Length; b++)
            bones[b - slot] = Bone(layout[b].Name);
        for (var i = 0; i < clip.Samples; i++)
        {
            var local = Row(body, i);
            var model = Model(body.Skeleton, local);
            var root = Then(model[anchor], offset);
            for (var b = 0; b < rest.Length; b++)
                clip.Set(i, b, b < slot ? rest[b] : layout[b].TopLevel ? Relative(root, model[bones[b - slot]]) : local[bones[b - slot]]);
        }
        return clip;
    }

    /// <summary>
    /// The track of <paramref name="layer"/>'s link to its owner's bone: that bone in the prop's space (from the attach point) at each of
    /// <paramref name="body"/>'s samples. With <see cref="MotionLink.KeepOffset"/> the prop bone moves as the followed bone moves from
    /// where it is on the layer's first frame; without, it goes from its own place in <paramref name="propBase"/> onto the followed bone.
    /// </summary>
    /// <exception cref="InvalidDataException">The layer has no such link, or a skeleton lacks a bone it names.</exception>
    public static LinkTrack OwnerTrack(MotionClip body, MotionClip propBase, PropAttach attach, MotionLayer layer)
    {
        if (layer.Link is not { Owner: true } link)
            throw new InvalidDataException("The layer does not follow a bone on its owner.");
        var names = MotionEvaluator.Index(body.Skeleton);
        var followed = names.TryGetValue(link.PartnerBone, out var found) ? found : throw MotionEvaluator.Missing(link.PartnerBone);
        var anchor = names.TryGetValue(attach.Bone, out var hung) ? hung : throw new InvalidDataException($"The character's skeleton does not have the bone {attach.Bone}.");
        var bone = MotionEvaluator.Index(propBase.Skeleton).TryGetValue(link.Bone, out var own) ? own : throw MotionEvaluator.Missing(link.Bone);
        var offset = new MotionTransform(attach.Offset, attach.Rotation, attach.Scale);
        MotionTransform Followed(MotionTransform[] local)
        {
            var model = Model(body.Skeleton, local);
            return Relative(Then(model[anchor], offset), model[followed]);
        }

        var after = ImmutableArray.CreateBuilder<MotionTransform>(body.Samples);
        for (var i = 0; i < body.Samples; i++)
            after.Add(Followed(Row(body, i)));
        var before = ImmutableArray.CreateBuilder<MotionTransform>(body.Samples);
        if (link.KeepOffset)
        {
            var held = Followed(body.Pose(layer.Start));
            for (var i = 0; i < body.Samples; i++)
                before.Add(held);
        }
        else
        {
            if (propBase.Samples != body.Samples)
                throw new InvalidDataException("The prop's motion does not match its owner's frame count.");
            for (var i = 0; i < body.Samples; i++)
                before.Add(MotionEvaluator.ModelSpace(propBase.Skeleton, Row(propBase, i))[bone]);
        }
        return new LinkTrack(before.MoveToImmutable(), after.MoveToImmutable(), body.Duration);
    }

    /// <summary>A track for each of <paramref name="layers"/> that is on and links to the owner's bone (<see cref="OwnerTrack"/>), by layer key.</summary>
    public static MotionLinkSet Links(MotionClip body, MotionClip propBase, PropAttach attach, IReadOnlyList<MotionLayer> layers)
    {
        var tracks = MotionLinkSet.Empty.Tracks;
        foreach (var layer in layers)
            if (layer is { Enabled: true, Kind: MotionLayerKind.Link, Link.Owner: true })
                tracks = tracks.SetItem(layer.Key, OwnerTrack(body, propBase, attach, layer));
        return tracks.IsEmpty ? MotionLinkSet.Empty : new MotionLinkSet(tracks);
    }

    /// <summary>
    /// <paramref name="clip"/> read <paramref name="frames"/> frames ahead at each sample, a time past the end wrapping to the start:
    /// a loop's next pass. The last sample reads <paramref name="frames"/> frames in, which a clip that plays once never shows.
    /// </summary>
    public static MotionClip Shifted(MotionClip clip, int frames)
    {
        var shifted = new MotionClip(clip.Skeleton, clip.Duration, clip.Samples) { Loops = clip.Loops };
        var lead = frames / (float)TimelineDocument.Fps;
        for (var i = 0; i < clip.Samples; i++)
        {
            var pose = clip.Pose(Wrapped(clip.Time(i) + lead, clip.Duration) * TimelineDocument.Fps);
            for (var b = 0; b < pose.Length; b++)
                shifted.Set(i, b, pose[b]);
        }
        return shifted;
    }

    /// <summary>
    /// The bones the prop's clip gets a track for, ascending: every item bone, and before them the slot's <c>n_root</c> and <c>n_hara</c>
    /// when <paramref name="applied"/> takes one off its rest at some sample, by more than float noise. The slot's other bones never get one.
    /// </summary>
    public static ImmutableArray<int> Tracks(ImmutableArray<GearPropBone> layout, MotionClip applied)
    {
        var slot = SlotCount(layout);
        if (layout.Length != applied.Bones)
            throw new InvalidDataException("The prop's motion does not match its bone layout.");
        var tracks = ImmutableArray.CreateBuilder<int>(layout.Length);
        for (var b = 0; b < slot; b++)
        {
            if (layout[b].Name is not ("n_root" or "n_hara"))
                continue;
            var rest = MotionTransform.From(applied.Skeleton.Bones[b].Reference);
            for (var i = 0; i < applied.Samples; i++)
                if (OffRest(applied.Get(i, b), rest))
                {
                    tracks.Add(b);
                    break;
                }
        }
        for (var b = slot; b < layout.Length; b++)
            tracks.Add(b);
        return tracks.ToImmutable();
    }

    /// <summary>
    /// The prop's clip for one race: <see cref="Base"/>, <paramref name="motion"/>'s layers on it with their owner links, then
    /// <see cref="Shifted"/> by <see cref="TimelineTemplates.AnimationDelay"/>; and the bones it gets tracks for (<see cref="Tracks"/>).
    /// </summary>
    public static (MotionClip Clip, ImmutableArray<int> Tracks) Build(MotionClip body, SkeletonDescription prop, ImmutableArray<GearPropBone> layout,
        PropAttach attach, PropMotion motion, MotionClip? saved, CancellationToken token)
    {
        var clip = Base(body, prop, layout, attach, motion.Base, saved);
        MotionEvaluator.CheckBones(motion.Layers, prop);
        var links = Links(body, clip, attach, motion.Layers);
        MotionEvaluator.Apply(clip, motion.Layers, token, links);
        return (Shifted(clip, TimelineTemplates.AnimationDelay), Tracks(layout, clip));
    }

    /// <summary>
    /// Whether <paramref name="value"/> is off <paramref name="rest"/> by more than the noise a read between samples or a layer over every
    /// bone leaves on a bone nobody moved (a turn renormalized, an average of equal values).
    /// </summary>
    private static bool OffRest(MotionTransform value, MotionTransform rest) => value != rest &&
        (Vector3.DistanceSquared(value.Position, rest.Position) > RestNoise * RestNoise || Vector3.DistanceSquared(value.Scale, rest.Scale) > RestNoise * RestNoise ||
         (Quaternion.Normalize(value.Rotation) - MotionEvaluator.Align(Quaternion.Normalize(rest.Rotation), value.Rotation)).LengthSquared() > RestNoise * RestNoise);

    /// <summary>Where the layout's item bones start: its first top-level bone, after the slot's own.</summary>
    private static int SlotCount(ImmutableArray<GearPropBone> layout)
    {
        var slot = -1;
        for (var b = 0; !layout.IsDefault && b < layout.Length && slot < 0; b++)
            if (layout[b].TopLevel)
                slot = b;
        return slot > 0 ? slot : throw new InvalidDataException("A gear prop layout must list the slot's bones before the item's bones.");
    }

    /// <summary><paramref name="time"/> on a clip <paramref name="duration"/> seconds long that plays round: from 0 up to, not on, its end.</summary>
    private static float Wrapped(float time, float duration)
    {
        if (!(duration > 0) || !float.IsFinite(time))
            return 0;
        var wrapped = time % duration;
        if (wrapped < 0)
            wrapped += duration;
        return duration - wrapped < WrapNoise ? 0 : wrapped;
    }

    private static MotionTransform[] Row(MotionClip clip, int sample)
    {
        var local = new MotionTransform[clip.Bones];
        for (var b = 0; b < local.Length; b++)
            local[b] = clip.Get(sample, b);
        return local;
    }

    /// <summary>Every bone of the owner in model space, composed as <see cref="Then"/> does.</summary>
    private static MotionTransform[] Model(SkeletonDescription skeleton, MotionTransform[] local)
    {
        var model = new MotionTransform[local.Length];
        for (var b = 0; b < local.Length; b++)
        {
            var parent = skeleton.Bones[b].Parent;
            model[b] = parent < 0 ? local[b] : Then(model[parent], local[b]);
        }
        return model;
    }

    /// <summary><paramref name="child"/>, given in <paramref name="parent"/>'s space, in the space <paramref name="parent"/> is given in.</summary>
    private static MotionTransform Then(MotionTransform parent, MotionTransform child) =>
        new(parent.Position + Vector3.Transform(child.Position * parent.Scale, parent.Rotation), Quaternion.Normalize(parent.Rotation * child.Rotation),
            parent.Scale * child.Scale);

    /// <summary><paramref name="other"/>, given in the space <paramref name="parent"/> is given in, in <paramref name="parent"/>'s space.</summary>
    private static MotionTransform Relative(MotionTransform parent, MotionTransform other)
    {
        var inverse = Quaternion.Inverse(parent.Rotation);
        return new(Vector3.Transform(other.Position - parent.Position, inverse) / parent.Scale, Quaternion.Normalize(inverse * other.Rotation),
            other.Scale / parent.Scale);
    }
}
