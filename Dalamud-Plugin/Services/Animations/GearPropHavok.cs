using System.Collections.Immutable;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Types;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Animations;

/// <summary>
/// A bending prop's own motion for <see cref="GearPropHavok.ChainClip"/>: its base and layers, the prop's skeleton (the layout with
/// its rests), whether the owner's clip loops, and for As saved the Havok container and binding of that race's saved clip.
/// </summary>
internal sealed record GearPropBake(PropMotion Motion, SkeletonDescription Skeleton, bool Loops, byte[]? SavedHavok = null, int SavedBinding = 0);

/// <summary>
/// The Havok files of a bending gear prop on a game prop slot: the slot's skeleton with the item's bones appended, the item's
/// clip baked from a body clip, and the slot's weapon.pap with those clips appended. Framework thread only.
/// </summary>
internal static unsafe class GearPropHavok
{
    /// <summary> The most <see cref="Check"/> lets the slot's own clips move between the vanilla and superset files. </summary>
    public const float CheckTolerance = 1e-4f;

    /// <summary> How far a baked track may sample from what it was baked from: a bake's check. </summary>
    private const float BakeCheck = 0.002f;

    /// <summary>
    /// The skeleton name a prop clip's binding carries: <see cref="PlainName"/> for a copy of the owner's motion,
    /// <see cref="AnimatedName"/> for a clip baked with motion of its own, which a reopen reads back (<see cref="Animated"/>).
    /// </summary>
    public const string PlainName = "n_root", AnimatedName = "n_root_ie";

    /// <summary>
    /// The superset sklb: <paramref name="slotSklb"/> with its bones unchanged, then the layout's item bones. A top-level bone
    /// rests at <paramref name="topLevelRest"/> (a model-space rest), the others at <paramref name="localRest"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The template's bones aren't the layout's slot part.</exception>
    public static byte[] Skeleton(byte[] slotSklb, ImmutableArray<GearPropBone> layout, Func<string, BoneTransform> topLevelRest,
        Func<string, BoneTransform> localRest)
    {
        var slot = SlotCount(layout);
        var template = AnimationSkeleton.Inspect(slotSklb).Bones;
        if (template.Length != slot || template.Where((b, i) => b.Name != layout[i].Name || b.Parent != layout[i].Parent).Any())
            throw new InvalidDataException($"The slot skeleton's bones ({string.Join(", ", template.Select(b => b.Name))}) do not match the first {slot} bones in the layout.");
        var bones = ImmutableArray.CreateBuilder<SkeletonBone>(layout.Length);
        bones.AddRange(template);
        for (var i = slot; i < layout.Length; i++)
            bones.Add(new SkeletonBone(layout[i].Name, layout[i].Parent, 0, layout[i].TopLevel ? topLevelRest(layout[i].Name) : localRest(layout[i].Name)));
        return HairSkeletonWriter.Write(slotSklb, bones.MoveToImmutable());
    }

    /// <summary>
    /// A Havok container holding one spline clip with a track for each item bone of <paramref name="layout"/>, at its
    /// superset index, baked from binding <paramref name="binding"/> of <paramref name="bodyPap"/> sampled on
    /// <paramref name="actor"/> <see cref="TimelineTemplates.AnimationDelay"/> frames ahead, as the prop's clip starts that late. A top-level bone's track is its model-space transform relative to the attach bone's
    /// model-space transform times <paramref name="attach"/>'s offset, rotation and scale; the others are their sampled
    /// locals. No float or annotation tracks; the skeleton name is <c>n_root</c>.
    /// With <paramref name="bake"/> the prop has motion of its own: the clip is <see cref="GearPropMotion.Build"/>'s, from the body
    /// sampled on its own frames, with a track for each bone that gives, and the skeleton name is <see cref="AnimatedName"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The actor lacks a bone, the binding doesn't exist, or the clip doesn't sample back.</exception>
    public static byte[] ChainClip(AnimationNative native, hkaSkeleton* actor, byte[] bodyPap, int binding, ImmutableArray<GearPropBone> layout,
        AtchEntry attach, string attachBone, GearPropBake? bake = null)
    {
        if (bake != null)
            return MotionClipOf(native, actor, bodyPap, binding, layout, attach, attachBone, bake);
        var slot = SlotCount(layout);
        var count = layout.Length - slot;
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < actor->Bones.Length; i++)
            names.TryAdd(actor->Bones[i].Name.String ?? "", i);
        int Bone(string name) => names.TryGetValue(name, out var index) ? index
            : throw new InvalidDataException($"The character's skeleton is missing bone {name}.");
        var bones = Enumerable.Range(slot, count).Select(i => Bone(layout[i].Name)).ToArray();
        var anchor = Bone(attachBone);
        var offset = new Xf(attach.Offset, Rotation(attach.Rotation), new Vector3(attach.Scale));

        using var doc = new AnimationNative.Document(new AnimationPap(bodyPap).Havok);
        if (binding < 0 || binding >= doc.Container->Bindings.Length)
            throw new InvalidDataException($"The body clip has no animation binding {binding}.");
        var source = doc.Container->Bindings[binding].ptr;
        var sourceAnimation = source->Animation.ptr;
        var duration = sourceAnimation->Duration;
        var frames = AnimationPoseRules.SampleCount(duration, AnimationNative.SourceFrameCount(sourceAnimation));
        float Time(int f) => f == frames - 1 ? duration : duration * f / (frames - 1);
        // The prop's clip starts with its C031, AnimationDelay frames after the body's (Bridge 794, 2026-11-22: the prop matched the body
        // 5 frames late), so each sample is the body's pose that much later, wrapping past the end: a loop's next pass; a one-shot never
        // shows those frames.
        var lead = TimelineTemplates.AnimationDelay / 30f;
        float BodyTime(int f) => duration > 0 ? (Time(f) + lead) % duration : 0;

        var samples = new hkQsTransformf[checked(frames * count)];
        var model = new Xf[actor->Bones.Length];
        using (var sampler = new AnimationNative.Sampler(actor, source))
            for (var f = 0; f < frames; f++)
            {
                sampler.Sample(BodyTime(f));
                for (var b = 0; b < model.Length; b++)
                {
                    var local = Xf.Of(sampler.Transforms[b]);
                    var parent = actor->ParentIndices[b];
                    model[b] = parent < 0 ? local : model[parent].Then(local);
                }
                var root = model[anchor].Then(offset);
                for (var t = 0; t < count; t++)
                {
                    var value = layout[slot + t].TopLevel ? root.Relative(model[bones[t]]).Havok() : sampler.Transforms[bones[t]];
                    AnimationNative.CheckTransform(value);
                    // As the bake does: each rotation on its previous sample's hemisphere, so compression takes the short way.
                    if (f > 0 && Quaternion.Dot(AnimationNative.Rotation(samples[(f - 1) * count + t]), AnimationNative.Rotation(value)) < 0)
                        AnimationNative.SetRotation(&value, -AnimationNative.Rotation(value));
                    samples[f * count + t] = value;
                }
            }

        var result = Write(native, doc, source, duration, samples, Enumerable.Range(slot, count).Select(i => (short)i).ToArray(), PlainName);
        SampleBack(result, layout, Enumerable.Range(slot, count).ToArray(), samples, frames, Time);
        return result;
    }

    /// <summary>
    /// The clip of a prop with motion of its own (<see cref="ChainClip"/> with a bake): the body on its own frames and, for As saved,
    /// the saved clip on the prop's skeleton go through <see cref="GearPropMotion.Build"/>, and its tracks are written. The actor
    /// needs the attach bone and what the motion's base looks up, so Starts still bakes on a race without the item's bones.
    /// </summary>
    private static byte[] MotionClipOf(AnimationNative native, hkaSkeleton* actor, byte[] bodyPap, int binding, ImmutableArray<GearPropBone> layout,
        AtchEntry attach, string attachBone, GearPropBake bake)
    {
        using var doc = new AnimationNative.Document(new AnimationPap(bodyPap).Havok);
        if (binding < 0 || binding >= doc.Container->Bindings.Length)
            throw new InvalidDataException($"The body clip has no animation binding {binding}.");
        var source = doc.Container->Bindings[binding].ptr;
        var body = Sampled(AnimationSkeleton.Describe(actor), actor, source, bake.Loops);
        var saved = bake.SavedHavok == null ? null : SavedClip(bake.Skeleton, bake.SavedHavok, bake.SavedBinding, bake.Loops);
        var (clip, tracks) = GearPropMotion.Build(body, bake.Skeleton, layout, Attach(attach, attachBone), bake.Motion, saved, default);

        var frames = clip.Samples;
        var count = tracks.Length;
        var samples = new hkQsTransformf[checked(frames * count)];
        for (var f = 0; f < frames; f++)
            for (var t = 0; t < count; t++)
            {
                var value = AnimationSkeleton.Transform(clip.Get(f, tracks[t]).ToBone());
                AnimationNative.CheckTransform(value);
                // As the bake does: each rotation on its previous sample's hemisphere, so compression takes the short way.
                if (f > 0 && Quaternion.Dot(AnimationNative.Rotation(samples[(f - 1) * count + t]), AnimationNative.Rotation(value)) < 0)
                    AnimationNative.SetRotation(&value, -AnimationNative.Rotation(value));
                samples[f * count + t] = value;
            }
        var result = Write(native, doc, source, clip.Duration, samples, [.. tracks.Select(bone => (short)bone)], AnimatedName);
        SampleBack(result, layout, tracks, samples, frames, clip.Time);
        return result;
    }

    /// <summary>
    /// A prop's saved clip, binding <paramref name="binding"/> of <paramref name="havok"/>, decoded on the prop's own
    /// <paramref name="skeleton"/> at each of its frames: a bone it has no track for reads as that skeleton's rest.
    /// </summary>
    /// <exception cref="InvalidDataException">The container has no such binding, or it doesn't fit the skeleton.</exception>
    public static MotionClip SavedClip(SkeletonDescription skeleton, byte[] havok, int binding, bool loops)
    {
        using var doc = new AnimationNative.Document(havok);
        if (binding < 0 || binding >= doc.Container->Bindings.Length)
            throw new InvalidDataException($"The prop clip has no animation binding {binding}.");
        using var arena = new AnimationNative.Arena();
        return Sampled(skeleton, AnimationSkeleton.Materialize(skeleton, arena), doc.Container->Bindings[binding].ptr, loops);
    }

    /// <summary>Where a prop hangs by <paramref name="attach"/>, on <paramref name="bone"/>, for <see cref="GearPropMotion"/>.</summary>
    public static PropAttach Attach(AtchEntry attach, string bone) => new(bone, attach.Offset, Rotation(attach.Rotation), new Vector3(attach.Scale));

    /// <summary>A binding sampled on <paramref name="skeleton"/> (described by <paramref name="description"/>) at each of its frames: every bone's local transform.</summary>
    private static MotionClip Sampled(SkeletonDescription description, hkaSkeleton* skeleton, hkaAnimationBinding* binding, bool loops)
    {
        using var sampler = new AnimationNative.Sampler(skeleton, binding);
        var duration = binding->Animation.ptr->Duration;
        var clip = new MotionClip(description, duration, AnimationPoseRules.SampleCount(duration, AnimationNative.SourceFrameCount(binding->Animation.ptr))) { Loops = loops };
        for (var f = 0; f < clip.Samples; f++)
        {
            sampler.Sample(clip.Time(f));
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(f, b, MotionTransform.From(AnimationSkeleton.Transform(sampler.Transforms[b])));
        }
        return clip;
    }

    /// <summary>
    /// Whether each of <paramref name="bindings"/> of a prop's Havok container was baked with motion of its own: its skeleton name
    /// is <see cref="AnimatedName"/>. False for a binding the container lacks.
    /// </summary>
    public static ImmutableArray<bool> Animated(byte[] havok, IReadOnlyList<int> bindings)
    {
        using var doc = new AnimationNative.Document(havok);
        var animated = ImmutableArray.CreateBuilder<bool>(bindings.Count);
        foreach (var binding in bindings)
            animated.Add(binding >= 0 && binding < doc.Container->Bindings.Length && doc.Container->Bindings[binding].ptr != null &&
                         doc.Container->Bindings[binding].ptr->OriginalSkeletonName.String == AnimatedName);
        return animated.MoveToImmutable();
    }

    /// <summary>
    /// A Havok container holding one spline clip: <paramref name="samples"/> (a transform per track, frame after frame) compressed over
    /// <paramref name="duration"/>, track <c>t</c> driving bone <paramref name="tracks"/>[t], bound to a skeleton named
    /// <paramref name="name"/>. Built in <paramref name="doc"/>, whose own clips are put back.
    /// </summary>
    private static byte[] Write(AnimationNative native, AnimationNative.Document doc, hkaAnimationBinding* source, float duration, hkQsTransformf[] samples,
        short[] tracks, string name)
    {
        using var arena = new AnimationNative.Arena();
        var animation = arena.Alloc<AnimationNative.Interleaved>();
        native.Initialize(animation, source->Animation.ptr);
        animation->Animation.Duration = duration;
        animation->Animation.NumberOfTransformTracks = tracks.Length;
        animation->Animation.NumberOfFloatTracks = 0;
        animation->Animation.ExtractedMotion = default;
        animation->Animation.AnnotationTracks = default;
        animation->Transforms = arena.Copy<hkQsTransformf>(samples);
        animation->Floats = arena.Array<float>(0);
        var built = arena.BorrowBinding(source);
        built->TransformTrackToBoneIndices = arena.Copy<short>(tracks);
        built->FloatTrackToFloatSlotIndices = arena.Array<short>(0);
        built->PartitionIndices = arena.Array<short>(0);
        built->OriginalSkeletonName = AnimationSkeleton.String(name, arena);
        built->BlendHint.Storage = 0;
        var final = native.Compress(arena, animation);
        final->ExtractedMotion = default;
        final->AnnotationTracks = default;
        built->Animation = new hkRefPtr<hkaAnimation> { ptr = final };

        // The container holds this one clip only: its arrays are swapped for the save and put back after it.
        var (oldAnimations, oldBindings) = (doc.Container->Animations, doc.Container->Bindings);
        var path = Path.Combine(Path.GetTempPath(), $"gear_prop_{Guid.NewGuid():N}.hkx");
        byte[] result;
        try
        {
            var animations = arena.Array<hkRefPtr<hkaAnimation>>(1);
            animations.Data[0] = new hkRefPtr<hkaAnimation> { ptr = final };
            var bindings = arena.Array<hkRefPtr<hkaAnimationBinding>>(1);
            bindings.Data[0] = new hkRefPtr<hkaAnimationBinding> { ptr = built };
            doc.Container->Animations = animations;
            doc.Container->Bindings = bindings;
            doc.Save(path);
            result = File.ReadAllBytes(path);
        }
        finally
        {
            doc.Container->Animations = oldAnimations;
            doc.Container->Bindings = oldBindings;
            // The arena holds the clip itself; the buffers Havok's compressor made for it are Havok's to free.
            final->VirtDtor(0);
            if (File.Exists(path)) File.Delete(path);
        }
        return result;
    }

    /// <summary>
    /// <paramref name="slotPap"/> with its entries unchanged, each with its own binding, then one entry per clip whose TMLB is
    /// <paramref name="templateTmlb"/> naming it. Model id and type are the slot pap's. <paramref name="kept"/> are clips carried over
    /// from an earlier file (its Havok container and the binding in it), appended after <paramref name="clips"/> the same way.
    /// </summary>
    public static byte[] Pap(byte[] slotPap, IReadOnlyList<(string Clip, byte[] Havok)> clips, byte[] templateTmlb,
        IReadOnlyList<(string Clip, byte[] Havok, int Binding)>? kept = null)
    {
        var slot = new AnimationPap(slotPap);
        if (slot.Entries.IsEmpty) throw new InvalidDataException("The slot's weapon.pap has no entries.");
        var havok = slot.Havok;
        var all = clips.Select(c => (c.Clip, c.Havok, Binding: 0)).Concat(kept ?? []).ToList();
        var sources = slot.Entries.Select(e => (havok, (int)e.Binding)).Concat(all.Select(c => (c.Havok, c.Binding))).ToList();
        var work = Path.Combine(Path.GetTempPath(), $"gear_prop_{Guid.NewGuid():N}");
        byte[] merged;
        try { merged = AnimationNative.MergeBindings(sources, work); }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
        // Each clip's timeline lasts the clip, as vanilla prop clips' do; the template is the slot's own 5-frame entry.
        var entries = slot.Entries.Select((e, i) => new FacePapLayout.Entry(e.Name, e.Type, e.Face, slot.TimelineBytes(i)))
            .Concat(all.Select(c => new FacePapLayout.Entry(c.Clip, slot.Entries[0].Type, 0,
                PropTmlb.Named(templateTmlb, c.Clip, PropTmlb.Frames(Duration(c.Havok, c.Binding))))))
            .ToList();
        return FacePapLayout.Build(slot.ModelId, slot.ModelType, entries, merged);
    }

    /// <summary>
    /// Whether a prop's saved clip (binding <paramref name="savedBinding"/> of <paramref name="savedHavok"/>) lasts as long as the body
    /// clip it plays with (binding <paramref name="bodyBinding"/> of <paramref name="bodyPap"/>), to within half a frame: a cut or a
    /// new length moves the body's by a frame or more, a save that keeps the length doesn't.
    /// </summary>
    public static bool SameLength(byte[] savedHavok, int savedBinding, byte[] bodyPap, int bodyBinding) =>
        Math.Abs(Duration(savedHavok, savedBinding) - Duration(new AnimationPap(bodyPap).Havok, bodyBinding)) < .5f / TimelineDocument.Fps;

    /// <summary> How long binding <paramref name="binding"/> of a Havok container plays, in seconds. </summary>
    private static float Duration(byte[] havok, int binding)
    {
        using var doc = new AnimationNative.Document(havok);
        if (binding < 0 || binding >= doc.Container->Bindings.Length)
            throw new InvalidDataException($"The prop clip has no animation binding {binding}.");
        return doc.Container->Bindings[binding].ptr->Animation.ptr->Duration;
    }

    /// <summary>
    /// The worst difference (position distance plus rotation 1 - |dot| plus scale distance) of the slot's own entries and bones
    /// between the vanilla files and the superset ones; 0 when they sample the same.
    /// </summary>
    /// <exception cref="InvalidDataException">An entry or bone moved, or the superset doesn't start with the slot's entries.</exception>
    public static float Check(byte[] pap, byte[] sklb, byte[] slotPap, byte[] slotSklb)
    {
        var vanilla = new AnimationPap(slotPap);
        var superset = new AnimationPap(pap);
        if (superset.Entries.Length < vanilla.Entries.Length ||
            vanilla.Entries.Where((e, i) => e.Name != superset.Entries[i].Name || e.Type != superset.Entries[i].Type).Any())
            throw new InvalidDataException("The combined weapon.pap does not start with the slot's entries.");
        using var vanillaSkeleton = new AnimationNative.Document(AnimationPap.SkeletonHavok(slotSklb));
        using var supersetSkeleton = new AnimationNative.Document(AnimationPap.SkeletonHavok(sklb));
        using var vanillaDoc = new AnimationNative.Document(vanilla.Havok);
        using var supersetDoc = new AnimationNative.Document(superset.Havok);
        var vSkel = vanillaSkeleton.Container->Skeletons[0].ptr;
        var sSkel = supersetSkeleton.Container->Skeletons[0].ptr;
        var slotBones = vSkel->Bones.Length;
        if (sSkel->Bones.Length < slotBones || Enumerable.Range(0, slotBones).Any(i => sSkel->Bones[i].Name.String != vSkel->Bones[i].Name.String))
            throw new InvalidDataException("The combined skeleton does not start with the slot's bones.");
        float worst = 0;
        for (var e = 0; e < vanilla.Entries.Length; e++)
        {
            var vb = vanillaDoc.Container->Bindings[vanilla.Entries[e].Binding].ptr;
            var sb = supersetDoc.Container->Bindings[superset.Entries[e].Binding].ptr;
            using var vs = new AnimationNative.Sampler(vSkel, vb);
            using var ss = new AnimationNative.Sampler(sSkel, sb);
            var duration = vb->Animation.ptr->Duration;
            for (var k = 0; k <= 10; k++)
            {
                vs.Sample(duration * k / 10);
                ss.Sample(duration * k / 10);
                for (var i = 0; i < slotBones; i++)
                {
                    var a = vs.Transforms[i];
                    var b = ss.Transforms[i];
                    worst = Math.Max(worst, Vector3.Distance(AnimationNative.Translation(a), AnimationNative.Translation(b)) +
                        (1 - Math.Abs(Quaternion.Dot(AnimationNative.Rotation(a), AnimationNative.Rotation(b)))) +
                        Vector3.Distance(AnimationNative.Scale(a), AnimationNative.Scale(b)));
                }
            }
        }
        if (worst > CheckTolerance)
            throw new InvalidDataException($"The slot's existing clips shifted in the combined files (max {worst:E1}).");
        return worst;
    }

    /// <summary> Where the layout's item bones start: its first top-level bone (the first item bone always is one). </summary>
    private static int SlotCount(ImmutableArray<GearPropBone> layout)
    {
        var slot = layout.IsDefault ? -1 : Array.FindIndex([.. layout], b => b.TopLevel);
        return slot > 0 ? slot : throw new InvalidDataException("A gear prop layout must list the slot's bones before the item's bones.");
    }

    /// <summary>
    /// Samples the built clip back on a skeleton of the layout's bones and throws when a track is off. Track <c>t</c> of
    /// <paramref name="samples"/> is bone <paramref name="tracks"/>[t].
    /// </summary>
    private static void SampleBack(byte[] havok, ImmutableArray<GearPropBone> layout, IReadOnlyList<int> tracks, hkQsTransformf[] samples, int frames,
        Func<int, float> time)
    {
        var rest = new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        var description = new SkeletonDescription("n_root", "", [.. layout.Select((b, i) => new SkeletonBone(b.Name, i == 0 ? (short)-1 : b.Parent, 0, rest))],
            [], [], []);
        using var arena = new AnimationNative.Arena();
        var skeleton = AnimationSkeleton.Materialize(description, arena);
        using var doc = new AnimationNative.Document(havok);
        var count = tracks.Count;
        using var sampler = new AnimationNative.Sampler(skeleton, doc.Container->Bindings[0].ptr);
        for (var f = 0; f < frames; f++)
        {
            sampler.Sample(time(f));
            for (var t = 0; t < count; t++)
                if (!AnimationNative.Near(sampler.Transforms[tracks[t]], samples[f * count + t], BakeCheck))
                    throw new InvalidDataException($"The baked animation for {layout[tracks[t]].Name} did not match at frame {f}.");
        }
        // Between two samples the clip turns the short way: a long-way turn would be over 120 degrees from the halfway slerp.
        for (var f = 0; f + 1 < frames; f++)
        {
            sampler.Sample((time(f) + time(f + 1)) / 2);
            for (var t = 0; t < count; t++)
            {
                var halfway = Quaternion.Slerp(AnimationNative.Rotation(samples[f * count + t]), AnimationNative.Rotation(samples[(f + 1) * count + t]), 0.5f);
                if (!(Math.Abs(Quaternion.Dot(Quaternion.Normalize(AnimationNative.Rotation(sampler.Transforms[tracks[t]])), Quaternion.Normalize(halfway))) >= MidFrameDot))
                    throw new InvalidDataException($"The baked rotation for {layout[tracks[t]].Name} turns the long way after frame {f}.");
            }
        }
    }

    /// <summary>
    /// cos(60 deg) on |dot|: a halfway rotation more than 120 degrees off the slerp of its neighbours (a long-way turn, near
    /// 180) fails, as does one that isn't a number. The slerp is only a chord, so fast correct motion stays well inside it.
    /// </summary>
    private const float MidFrameDot = 0.5f;

    /// <summary>
    /// An attach rotation (radians) as a quaternion, turned about X, then Y, then Z as <c>MotionAngles</c> composes them.
    /// The game's own order is unmeasured: the shipped slot's state is unrotated.
    /// </summary>
    private static Quaternion Rotation(Vector3 radians) => Quaternion.Normalize(
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, radians.X) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, radians.Y) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, radians.Z));

    /// <summary> A Havok-style transform (scale, then rotation, then translation) with its composition. </summary>
    private readonly record struct Xf(Vector3 T, Quaternion R, Vector3 S)
    {
        public static Xf Of(hkQsTransformf t) => new(AnimationNative.Translation(t), AnimationNative.Rotation(t), AnimationNative.Scale(t));

        /// <summary> <paramref name="child"/>, given in this transform's space, in this transform's parent space. </summary>
        public Xf Then(Xf child) => new(T + Vector3.Transform(child.T * S, R), Quaternion.Normalize(R * child.R), S * child.S);

        /// <summary> <paramref name="other"/>, given in this transform's parent space, in this transform's space. </summary>
        public Xf Relative(Xf other)
        {
            var inverse = Quaternion.Inverse(R);
            return new(Vector3.Transform(other.T - T, inverse) / S, Quaternion.Normalize(inverse * other.R), other.S / S);
        }

        public hkQsTransformf Havok() => AnimationSkeleton.Transform(new BoneTransform(T, R, S));
    }
}
