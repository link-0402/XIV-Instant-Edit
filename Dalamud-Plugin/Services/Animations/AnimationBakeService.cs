using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Types;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

internal sealed class AnimationBakeService(AnimationNative native, IFramework framework) : IDisposable
{
    private readonly HashSet<IDisposable> active = [];
    private bool disposed;
    private void Check(CancellationToken token)
    { token.ThrowIfCancellationRequested(); if (disposed) throw new OperationCanceledException(); }
    private static unsafe hkQsTransformf Encode(hkQsTransformf pose, hkQsTransformf reference, sbyte hint)
        => AnimationSkeleton.Transform(AnimationRetarget.Encode(AnimationSkeleton.Transform(pose),
            AnimationSkeleton.Transform(reference), hint));
    /// <summary>The game's transitions for a clip's race on the skeleton its motion is written on, which natural blends follow; without it they blend directly between postures.</summary>
    public Func<AnimationBakeRequest, AnimationClip, SkeletonDescription, CancellationToken, Task<TransitionGuides?>>? Guides { get; init; }

    public void Dispose() => framework.RunOnFrameworkThread(() =>
    {
        disposed = true;
        foreach (var session in active) session.Dispose();
        active.Clear();
    }).GetAwaiter().GetResult();
    /// <summary>
    /// Bakes <paramref name="request"/>'s edit of <paramref name="clip"/> into <paramref name="source"/> and verifies it. With
    /// <paramref name="races"/> the written motion's body is measured, and its header set to the race it is built for, or the bake
    /// refused when it would deform the body (see <see cref="AnimationBakeRules.Named"/>).
    /// </summary>
    public async Task<BakedPap> BakeAsync(byte[] source, byte[] skeleton, AnimationClip clip,
        AnimationBakeRequest request, string outputDirectory, Action<string> status, CancellationToken token, Action validateRuntime,
        RaceRests? races = null)
    {
        native.EnsureAvailable();
        Session? session = null;
        var path = Path.Combine(outputDirectory, Guid.NewGuid().ToString("N") + ".hkx");
        try
        {
            session = await framework.RunOnFrameworkThread(() =>
            {
                Check(token);
                validateRuntime();
                var created = new Session(native, source, skeleton, clip, request, path + ".motion", keepReferenceChannels: true);
                active.Add(created); return created;
            });
            status("Checking original animation");
            await framework.RunOnFrameworkThread(() => { Check(token); session.Save(path); });
            var unchanged = await File.ReadAllBytesAsync(path, token);
            await framework.RunOnFrameworkThread(() => { Check(token); session.ValidateUnchanged(unchanged); });
            var completed = false;
            while (!completed)
            {
                token.ThrowIfCancellationRequested();
                completed = await framework.RunOnTick(() => { Check(token); validateRuntime(); return session.SampleBatch(token); }, delayTicks: 1);
                status($"Baking {clip.Name}: {session.Progress:P0}");
            }
            token.ThrowIfCancellationRequested();
            if (session.Cuts || session.EditsMotion)
            {
                // Managed work over every sample: off the framework thread, so the game keeps its frame rate.
                status(session.Cuts ? $"Cutting {clip.Name}" : $"Applying bone layers to {clip.Name}");
                var guides = session.BlendsNaturally && Guides != null ? await Guides(request, clip, session.Skeleton, token) : null;
                await Task.Run(() =>
                {
                    session.ApplyCuts(guides, token);
                    session.ApplyMotion(token);
                }, token);
            }
            await Task.Run(() => session.ApplyBodyTurn(token), token);
            await framework.RunOnFrameworkThread(() => { Check(token); validateRuntime(); session.Build(); session.Save(path); });
            var baked = await File.ReadAllBytesAsync(path, token);
            await framework.RunOnFrameworkThread(() => { Check(token); session.BeginValidation(baked); });
            completed = false;
            while (!completed)
            {
                token.ThrowIfCancellationRequested();
                completed = await framework.RunOnTick(() => { Check(token); validateRuntime(); return session.ValidateBatch(token); }, delayTicks: 1);
                status($"Verifying {clip.Name}: {session.ValidationProgress:P0}");
            }
            var original = new AnimationPap(source);
            // A repair onto another race's standard names that race, or the game converts it again; so does a motion built for another race.
            return AnimationBakeRules.Named(original.ReplaceHavok(baked), original, request, clip, session.OutputLengths(), session.SourceLengths(), races);
        }
        finally
        {
            if (session != null && !disposed) await framework.RunOnFrameworkThread(() => { session.Dispose(); active.Remove(session); });
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// Samples the clip's motion on its source skeleton into owned memory, on the grid a bake of it
    /// samples, with its float tracks: the unedited motion the bone panels and the live GPose display
    /// apply layers to. With <paramref name="rebuild"/>, on that race's standard instead, retargeted as a save
    /// rebuilds it. Nothing is written.
    /// </summary>
    public async Task<MotionClip> DecodeAsync(byte[] source, byte[] skeleton, AnimationClip clip, AnimationCapture capture,
        string workDirectory, Action<string> status, CancellationToken token, Action validateRuntime, RaceRebuild? rebuild = null)
    {
        native.EnsureAvailable();
        Session? session = null;
        var motionPath = Path.Combine(workDirectory, Guid.NewGuid().ToString("N") + ".motion");
        // A timeline edit with nothing to change: the source's own length on the source's own skeleton, or the rebuild's.
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "", false,
            AnimationOperation.EditTimeline, RepairTarget: rebuild?.Target.Standard, RepairModel: rebuild?.Model,
            RepairSkeleton: rebuild?.Target.Skeleton);
        try
        {
            session = await framework.RunOnFrameworkThread(() =>
            {
                Check(token);
                validateRuntime();
                // Live drops the tracks a save drops, so it needs the same reference channels.
                var created = new Session(native, source, skeleton, clip, request, motionPath, keepReferenceChannels: true);
                active.Add(created); return created;
            });
            var completed = false;
            while (!completed)
            {
                token.ThrowIfCancellationRequested();
                completed = await framework.RunOnTick(() => { Check(token); validateRuntime(); return session.SampleBatch(token); }, delayTicks: 1);
                status($"Reading {clip.Name}: {session.Progress:P0}");
            }
            token.ThrowIfCancellationRequested();
            return await Task.Run(session.Decode, token);
        }
        finally
        {
            if (session != null && !disposed) await framework.RunOnFrameworkThread(() => { session.Dispose(); active.Remove(session); });
            if (File.Exists(motionPath)) File.Delete(motionPath);
        }
    }

    /// <summary>How many times <see cref="MeasureAsync"/> samples a clip.</summary>
    private const int MeasuredSamples = 16;

    /// <summary>
    /// The body bone lengths of the clip's motion as stored (see <see cref="RaceFit"/>), sampled at a few times on its source
    /// skeleton. Nothing is written.
    /// </summary>
    public async Task<ImmutableDictionary<string, float>> MeasureAsync(byte[] source, byte[] skeleton, AnimationClip clip, AnimationCapture capture,
        string workDirectory, CancellationToken token)
    {
        native.EnsureAvailable();
        Session? session = null;
        var motionPath = Path.Combine(workDirectory, Guid.NewGuid().ToString("N") + ".motion");
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "", false, AnimationOperation.EditTimeline);
        try
        {
            return await framework.RunOnFrameworkThread(() =>
            {
                Check(token);
                // Channels that follow the skeleton's reference store no length: they are found and left out.
                session = new Session(native, source, skeleton, clip, request, motionPath, keepReferenceChannels: true);
                active.Add(session);
                return session.Measure(MeasuredSamples);
            });
        }
        finally
        {
            if (session != null && !disposed) await framework.RunOnFrameworkThread(() => { session.Dispose(); active.Remove(session); });
            if (File.Exists(motionPath)) File.Delete(motionPath);
        }
    }

    /// <summary>How many times <see cref="TurnsBodyAsync"/> samples a clip.</summary>
    private const int TurnSamples = 16;

    /// <summary>
    /// Whether a bake of the clip as it is would move a whole-body turn onto n_hara (see <see cref="BodyTurn"/>), from a few samples
    /// on its source skeleton: a save that changes nothing else bakes then too. Nothing is written.
    /// </summary>
    public async Task<bool> TurnsBodyAsync(byte[] source, byte[] skeleton, AnimationClip clip, AnimationCapture capture, string workDirectory,
        CancellationToken token)
    {
        native.EnsureAvailable();
        Session? session = null;
        var motionPath = Path.Combine(workDirectory, Guid.NewGuid().ToString("N") + ".motion");
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "", false, AnimationOperation.EditTimeline);
        try
        {
            return await framework.RunOnFrameworkThread(() =>
            {
                Check(token);
                session = new Session(native, source, skeleton, clip, request, motionPath);
                active.Add(session);
                return session.TurnsBody(TurnSamples);
            });
        }
        finally
        {
            if (session != null && !disposed) await framework.RunOnFrameworkThread(() => { session.Dispose(); active.Remove(session); });
            if (File.Exists(motionPath)) File.Delete(motionPath);
        }
    }

    /// <summary>
    /// Writes <paramref name="motion"/>, a motion from Blender on the clip's source skeleton, in place of the
    /// clip's motion in <paramref name="template"/>: compressed as the clip was, every other binding untouched,
    /// and verified by sampling it back. Returns the whole PAP. Nothing in game changes. With <paramref name="rebuild"/>
    /// the motion is on that rebuild's standard skeleton instead: it is written for it as a rebuilding save writes a clip,
    /// and the header names its race. With <paramref name="races"/> the motion's body is measured as a bake's is, against
    /// <paramref name="sourceLengths"/>, the body bone lengths of the motion it replaces (null when none was read).
    /// </summary>
    public async Task<BakedPap> ReplaceAsync(byte[] template, byte[] skeleton, AnimationClip clip, AnimationCapture capture, MotionClip motion,
        string workDirectory, Action<string> status, CancellationToken token, RaceRebuild? rebuild = null, RaceRests? races = null,
        IReadOnlyDictionary<string, float>? sourceLengths = null)
    {
        native.EnsureAvailable();
        Session? session = null;
        var path = Path.Combine(workDirectory, Guid.NewGuid().ToString("N") + ".hkx");
        // A timeline edit with nothing to change: the template's own skeleton (or the rebuild's), no layers, no cuts.
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "", false,
            AnimationOperation.EditTimeline, RepairTarget: rebuild?.Target.Standard, RepairModel: rebuild?.Model,
            RepairSkeleton: rebuild?.Target.Skeleton);
        try
        {
            session = await framework.RunOnFrameworkThread(() =>
            {
                Check(token);
                var created = new Session(native, template, skeleton, clip, request, path + ".motion");
                active.Add(created); return created;
            });
            status("Checking original animation");
            await framework.RunOnFrameworkThread(() => { Check(token); session.Save(path); });
            var unchanged = await File.ReadAllBytesAsync(path, token);
            await framework.RunOnFrameworkThread(() => { Check(token); session.ValidateUnchanged(unchanged); session.PrepareMotion(motion); });
            status($"Building {clip.Name}");
            // Managed work over every sample: off the framework thread, so the game keeps its frame rate.
            await Task.Run(() => session.FillMotion(motion, token), token);
            await framework.RunOnFrameworkThread(() => { Check(token); session.Build(); session.Save(path); });
            var built = await File.ReadAllBytesAsync(path, token);
            await framework.RunOnFrameworkThread(() => { Check(token); session.BeginValidation(built); });
            var completed = false;
            while (!completed)
            {
                token.ThrowIfCancellationRequested();
                completed = await framework.RunOnTick(() => { Check(token); return session.ValidateBatch(token); }, delayTicks: 1);
                status($"Verifying {clip.Name}: {session.ValidationProgress:P0}");
            }
            var original = new AnimationPap(template);
            return AnimationBakeRules.Named(original.ReplaceHavok(built), original, request, clip, session.OutputLengths(), sourceLengths, races);
        }
        finally
        {
            if (session != null && !disposed) await framework.RunOnFrameworkThread(() => { session.Dispose(); active.Remove(session); });
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private unsafe sealed class Session : IDisposable
    {
        private readonly AnimationNative native;
        private readonly AnimationNative.Arena arena = new();
        private AnimationNative.Document? doc, skeletonDoc, verification;
        private AnimationNative.Sampler? sampler, rawSampler, verifySampler;
        private AnimationNative.Sampler? targetSampler;
        // The source sampled again on a copy of its skeleton with a perturbed reference pose, and which bones'
        // channels follow the reference (see AnimationReferenceChannels): a bake only, of a quantized or
        // predictive clip.
        private AnimationNative.Sampler? referenceSampler;
        private readonly AnimationReferenceChannels? referenceChannels;
        // Source bones stored with no usable motion, read at rest (see AnimationBrokenTracks).
        private readonly AnimationBrokenTracks brokenTracks = null!;
        private hkaAnimationBinding* outputMetadata;
        private readonly AnimationRetarget? retarget;
        private readonly SkeletonDescription sourceDescription = null!, targetDescription = null!;
        private readonly AnimationClip clip;
        private readonly AnimationBakeRequest request;
        private hkaAnimationBinding* originalBinding;
        private hkaAnimation* originalAnimation;
        private hkaAnimation* compressed;
        private hkaSkeleton* skeleton;
        private readonly List<hkQsTransformf[]> expected = [];
        private readonly List<float[]> expectedFloats = [];
        private readonly List<float[]> rawFloats = [];
        private readonly HashSet<int> affected = [];
        private readonly HashSet<int> excluded = [];
        private readonly string[] originalPrints;
        private readonly string[] originalMotionPrints;
        private readonly string motionPath;
        // The edit's bone layers (a timeline edit only), and the source skeleton float slot each
        // float track drives, kept managed so a decode can be read off the framework thread.
        private readonly ImmutableArray<MotionLayer> motion = [];
        // The partner tracks the edit's link layers follow; null leaves every link out.
        private readonly MotionLinkSet? links;
        private readonly short[] floatSlots = [];
        private readonly short[] sourceTracks = [];
        // The source's tracked body bone lengths, sample by sample (see RaceFit), and the bones the build wrote tracks for.
        private readonly RaceFitSamples sourceBody = null!;
        private short[] builtTracks = [];
        // With a retarget, a motion's float tracks: the slot of the output skeleton each drives, and that skeleton's reference floats.
        private short[] floatTargets = [];
        private float[] targetFloats = [];
        private readonly sbyte blendHint;
        // Whether the build moves a whole-body turn onto n_hara (see BodyTurn): a character's whole-body clip, none of those bones left out.
        private readonly bool turnsBody;
        // How many samples there are: the source's grid while a cut edit samples, the output's after it cuts.
        private int frames;
        // The output's length, and the source's: they differ when a timeline edit changes the
        // clip's length, which samples the source at the scaled time, or cuts it (see ApplyCuts).
        private float duration;
        private readonly float sourceDuration;
        // A timeline edit's cuts: the source is sampled on its own grid, then cut to the output.
        private readonly MotionCuts? cuts;
        private int frame, validationFrame;
        private bool replaced;
        public float Progress => (float)frame / frames;
        public float ValidationProgress => (float)validationFrame / frames;

        /// <param name="keepReferenceChannels">
        /// Whether the build leaves channels that follow the skeleton's reference pose trackless; a bake sets it,
        /// and a decode, which hands them on for Live. A motion from Blender has no use for the second sampling it takes.
        /// </param>
        public Session(AnimationNative native, byte[] papBytes, byte[] sklb, AnimationClip clip, AnimationBakeRequest request, string motionPath,
            bool keepReferenceChannels = false)
        {
            this.native = native; this.clip = clip; this.request = request;
            originalPrints = []; originalMotionPrints = []; this.motionPath = motionPath;
            try
            {
                var pap = new AnimationPap(papBytes);
                if (!pap.Entries.Any(e => e.Name == clip.Name && e.Binding == clip.BindingIndex))
                    throw new InvalidDataException("The captured PAP clip changed.");
                doc = new AnimationNative.Document(pap.Havok);
                skeletonDoc = new AnimationNative.Document(AnimationPap.SkeletonHavok(sklb));
                if (clip.BindingIndex >= doc.Container->Bindings.Length ||
                    clip.BindingIndex >= doc.Container->Animations.Length)
                    throw new InvalidDataException("The animation or skeleton selection is ambiguous.");
                var expectedSource = clip.Resolution?.Selected?.Skeleton.Fingerprint ?? clip.SkeletonFingerprint;
                sourceDescription = AnimationSkeleton.SelectSource(skeletonDoc.Container, expectedSource,
                    clip.Resolution?.Selected?.Source.LeadingBones ?? 0);
                var sourceSkeleton = AnimationSkeleton.Materialize(sourceDescription, arena);
                originalBinding = doc.Container->Bindings[clip.BindingIndex].ptr;
                originalAnimation = originalBinding->Animation.ptr;
                if (clip.BindingFingerprint.Length > 0 && AnimationNative.Fingerprint(originalBinding) != clip.BindingFingerprint)
                    throw new InvalidDataException("The selected animation changed. Refresh the capture.");
                if (doc.Container->Animations[clip.BindingIndex].ptr != originalAnimation)
                    throw new InvalidDataException("The PAP file's animations and bindings do not match.");
                // Repair maps source bone names onto a standard skeleton (the game's
                // own, IVCS or IVCS + YAS), never the live rig: skeleton mods that
                // pile every group into one rig move bones to indices far beyond what
                // other players' skeletons have, and sync plugins refuse such files.
                // Bones the chosen standard lacks are left out by that choice. A timeline
                // save repairs too when it names a standard.
                var repairing = AnimationBakeRules.Repairs(request);
                targetDescription = repairing
                    ? (request.RepairSkeleton ?? (request.RepairTarget is { } standard ? AnimationBones.Standard(clip, standard, request.RepairModel)?.Skeleton : null))
                        ?? throw new InvalidDataException("The target skeleton for repair was not found. Refresh the capture.")
                    : sourceDescription;
                AnimationSkeleton.Validate(targetDescription);
                // Unticked bones are named, so they resolve on whichever skeleton the
                // output is written against - the source's own, or the standard on repair.
                // n_hara_noanim_trans goes too: its index is a finger on other rigs. A character's n_root goes as well, as in the game's files.
                excluded = AnimationBones.LeftOut(targetDescription, request.ExcludedBones,
                    clip.GamePath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase));
                retarget = sourceDescription.Fingerprint == targetDescription.Fingerprint ? null :
                    new AnimationRetarget(sourceDescription, targetDescription, AnimationSkeleton.Channels(originalBinding),
                        dropMissing: repairing, convertsRace: AnimationBakeRules.ConvertsRace(request, clip),
                        blendHint: originalBinding->BlendHint.Storage);
                skeleton = retarget == null ? sourceSkeleton : AnimationSkeleton.Materialize(targetDescription, arena);
                sampler = new AnimationNative.Sampler(sourceSkeleton, originalBinding);
                brokenTracks = new AnimationBrokenTracks(sampler.BoneCount);
                var rawBinding = arena.BorrowBinding(originalBinding);
                rawBinding->BlendHint.Storage = 0;
                rawSampler = new AnimationNative.Sampler(sourceSkeleton, rawBinding);
                if (keepReferenceChannels && AnimationReferenceChannels.Applies(originalAnimation->Type))
                {
                    var perturbed = AnimationSkeleton.Materialize(AnimationReferenceChannels.Perturbed(sourceDescription), arena);
                    referenceSampler = new AnimationNative.Sampler(perturbed, arena.BorrowBinding(originalBinding));
                    referenceChannels = new AnimationReferenceChannels(sourceDescription.Bones.Length);
                }
                outputMetadata = arena.BorrowBinding(originalBinding);
                if (retarget != null)
                {
                    outputMetadata->OriginalSkeletonName = AnimationSkeleton.String(targetDescription.Name, arena);
                    outputMetadata->FloatTrackToFloatSlotIndices = arena.Copy<short>(retarget.FloatMap);
                    outputMetadata->PartitionIndices = arena.Copy<short>(retarget.PartitionMap);
                }
                // Own a normal, one-frame destination pose/control the mapped values are set on.
                var poseAnimation = arena.Alloc<AnimationNative.Interleaved>(); native.Initialize(poseAnimation, originalAnimation);
                poseAnimation->Animation.NumberOfTransformTracks = skeleton->Bones.Length; poseAnimation->Animation.NumberOfFloatTracks = 0;
                poseAnimation->Transforms = arena.Copy<hkQsTransformf>(new ReadOnlySpan<hkQsTransformf>(skeleton->ReferencePose.Data, skeleton->Bones.Length));
                var poseBinding = arena.BorrowBinding(originalBinding); poseBinding->BlendHint.Storage = 0; poseBinding->Animation.ptr = &poseAnimation->Animation;
                poseBinding->TransformTrackToBoneIndices = arena.Copy<short>(Enumerable.Range(0, skeleton->Bones.Length).Select(i => (short)i).ToArray());
                poseBinding->FloatTrackToFloatSlotIndices = default; poseBinding->PartitionIndices = default;
                targetSampler = new AnimationNative.Sampler(skeleton, poseBinding);
                sourceDuration = originalAnimation->Duration;
                duration = request.Operation == AnimationOperation.EditTimeline && request.Timeline?.DurationSeconds is { } length
                    ? length : sourceDuration;
                cuts = request.Operation == AnimationOperation.EditTimeline && request.Timeline?.Cuts is { Whole: false } cut ? cut : null;
                if (cuts != null)
                {
                    cuts.Validate();
                    // Cuts are made in the clip's own frames; a list made on another clip would cut the wrong motion.
                    if (Math.Abs(cuts.Source - Math.Round(sourceDuration * TimelineDocument.Fps)) > 1)
                        throw new InvalidDataException("The cuts don't fit the animation.");
                }
                if (duration != sourceDuration || cuts != null)
                {
                    if (!AnimationPoseRules.ValidDuration(duration)) throw new InvalidDataException("The new length must be between 1 frame and 10 minutes.");
                    if (sourceDuration <= 0) throw new InvalidDataException("This animation has no length to change.");
                    // Root motion and annotations are timed in seconds and have no writer here,
                    // so they would keep the old timing while the motion changes.
                    if (originalAnimation->ExtractedMotion.ptr != null)
                        throw new InvalidDataException("This animation moves your character, so you can't cut it or change its length.");
                    for (var i = 0; i < originalAnimation->AnnotationTracks.Length; i++)
                        if (originalAnimation->AnnotationTracks[i].Annotations.Length > 0)
                            throw new InvalidDataException("This animation has Havok annotations, so you can't cut it or change its length.");
                    // Validation compares against this copy of the source's metadata, so it
                    // must carry the new length too.
                    var metadataAnimation = arena.Alloc<AnimationNative.Interleaved>();
                    native.Initialize(metadataAnimation, originalAnimation);
                    metadataAnimation->Animation.Duration = duration;
                    outputMetadata->Animation = new hkRefPtr<hkaAnimation> { ptr = &metadataAnimation->Animation };
                }
                var sourceFrames = AnimationNative.SourceFrameCount(originalAnimation);
                // A cut samples the source on its own grid; the cutter makes the output's samples from those.
                frames = AnimationPoseRules.SampleCount(cuts != null ? sourceDuration : duration, sourceFrames);
                var outputFrames = cuts != null
                    ? MotionCutter.OutputSamples(frames, sourceDuration, (int)Math.Round(duration * TimelineDocument.Fps))
                    : 0;
                if ((long)(frames + outputFrames) * (skeleton->Bones.Length * sizeof(hkQsTransformf) + (skeleton->FloatSlots.Length + sourceSkeleton->FloatSlots.Length) * 4) > AnimationPap.MaxFileSize)
                    throw new InvalidDataException("This animation is too large to bake.");
                if (cuts != null && (long)(frames + outputFrames) * targetDescription.Bones.Length * MotionClip.Stride * sizeof(float) > MotionClip.MaxBytes)
                    throw new InvalidDataException("This animation is too long to cut.");
                floatSlots = new ReadOnlySpan<short>(originalBinding->FloatTrackToFloatSlotIndices.Data,
                    originalBinding->FloatTrackToFloatSlotIndices.Length).ToArray();
                motion = request.Operation == AnimationOperation.EditTimeline && request.Timeline is { } edit ? AnimationBakeRules.Layers(edit) : [];
                links = request.Operation == AnimationOperation.EditTimeline ? request.Timeline?.Links : null;
                if (MotionEvaluator.Changes(motion, links))
                {
                    // Refuse before sampling: a layer naming a bone this skeleton lacks would fail only at the end.
                    MotionEvaluator.Validate(motion);
                    MotionEvaluator.CheckBones(motion, targetDescription);
                    if ((long)frames * targetDescription.Bones.Length * MotionClip.Stride * sizeof(float) > MotionClip.MaxBytes)
                        throw new InvalidDataException("This animation is too long to edit.");
                }
                originalPrints = Enumerable.Range(0, doc.Container->Bindings.Length).Select(i => AnimationNative.Fingerprint(doc.Container->Bindings[i].ptr)).ToArray();
                originalMotionPrints = Enumerable.Range(0, doc.Container->Bindings.Length).Select(i => AnimationNative.ExtractedMotionFingerprint(doc.Container->Bindings[i].ptr, motionPath)).ToArray();
                sourceTracks = new ReadOnlySpan<short>(originalBinding->TransformTrackToBoneIndices.Data,
                    originalBinding->TransformTrackToBoneIndices.Length).ToArray();
                blendHint = originalBinding->BlendHint.Storage;
                sourceBody = new RaceFitSamples(sourceDescription, sourceTracks);
                foreach (var bone in retarget?.MapTracks(sourceTracks) ?? sourceTracks) affected.Add(bone);
                // Not an additive clip, a face's or hair's partial skeleton, or a binding with partitions n_hara may lie outside of.
                var turned = BodyTurn.Bones(targetDescription);
                turnsBody = turned.Length > 0 && !turned.Any(excluded.Contains) && blendHint == 0 && clip.Partial == 0 &&
                    outputMetadata->PartitionIndices.Length == 0 && clip.GamePath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase);
            }
            catch { Dispose(); throw; }
        }
        private float Time(int index) => index == frames - 1 ? duration : duration * index / (frames - 1);
        private float SourceTime(int index) => index == frames - 1 ? sourceDuration : sourceDuration * index / (frames - 1);
        public void Save(string path) => doc!.Save(path);
        public void ValidateUnchanged(byte[] bytes)
        {
            using var check = new AnimationNative.Document(bytes);
            if (check.Container->Bindings.Length != originalPrints.Length) throw new InvalidDataException("Re-saving the original animation changed its binding count.");
            for (var i = 0; i < originalPrints.Length; i++)
                if (AnimationNative.Fingerprint(check.Container->Bindings[i].ptr) != originalPrints[i] ||
                    AnimationNative.ExtractedMotionFingerprint(check.Container->Bindings[i].ptr, motionPath) != originalMotionPrints[i])
                    throw new InvalidDataException("Re-saving the original animation altered its data.");
        }
        public bool SampleBatch(CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                token.ThrowIfCancellationRequested();
                sampler!.Sample(SourceTime(frame)); rawSampler!.Sample(SourceTime(frame));
                var sourceValues = new ReadOnlySpan<hkQsTransformf>(sampler.Transforms, sampler.BoneCount).ToArray();
                brokenTracks.Fill(sourceValues, new(sampler.Skeleton->ReferencePose.Data, sampler.BoneCount));
                sourceBody.Add(b => AnimationNative.Translation(sourceValues[b]));
                if (referenceChannels != null)
                {
                    referenceSampler!.Sample(SourceTime(frame));
                    referenceChannels.Observe(sourceValues, new(sampler.Skeleton->ReferencePose.Data, sampler.BoneCount),
                        new(referenceSampler.Transforms, referenceSampler.BoneCount),
                        new(referenceSampler.Skeleton->ReferencePose.Data, referenceSampler.BoneCount));
                }
                var mappedValues = retarget == null ? sourceValues : retarget.Map(sourceValues.Select(AnimationSkeleton.Transform).ToArray())
                    .Select(AnimationSkeleton.Transform).ToArray();
                targetSampler!.SetPose(mappedValues);
                var targetValues = new hkQsTransformf[targetSampler.BoneCount];
                for (var i = 0; i < targetValues.Length; i++)
                {
                    targetValues[i] = targetSampler.Pose->LocalPose[i];
                    AnimationNative.CheckTransform(targetValues[i]);
                }
                var values = targetValues;
                for (var i = 0; i < values.Length; i++)
                {
                    AnimationNative.CheckTransform(values[i]);
                    if (!AnimationNative.Near(values[i], mappedValues[i], 0.000001f)) affected.Add(i);
                    // A kept bone the source never tracked still moves when a moving bone
                    // the target lacks sat above it; only a track keeps that motion.
                    if (retarget != null && !AnimationNative.Near(mappedValues[i], skeleton->ReferencePose[i], 0.000001f)) affected.Add(i);
                    if (frame > 0 && Quaternion.Dot(AnimationNative.Rotation(expected[^1][i]), AnimationNative.Rotation(values[i])) < 0)
                    { var q = AnimationNative.Rotation(values[i]); fixed (hkQsTransformf* p = &values[i]) AnimationNative.SetRotation(p, new Quaternion(-q.X, -q.Y, -q.Z, -q.W)); }
                }
                expected.Add(values);
                var floats = new ReadOnlySpan<float>(skeleton->ReferenceFloats.Data, skeleton->FloatSlots.Length).ToArray();
                for (var i = 0; i < originalBinding->FloatTrackToFloatSlotIndices.Length; i++)
                {
                    var src = originalBinding->FloatTrackToFloatSlotIndices[i]; var dst = outputMetadata->FloatTrackToFloatSlotIndices[i];
                    floats[dst] = retarget == null ? sampler.Floats[src] : AnimationRetarget.MapFloat(sampler.Floats[src],
                        sourceDescription.ReferenceFloats[src], targetDescription.ReferenceFloats[dst], originalBinding->BlendHint.Storage);
                }
                var sourceFloats = new ReadOnlySpan<float>(rawSampler.Floats, sourceDescription.FloatNames.Length).ToArray();
                expectedFloats.Add(floats);
                rawFloats.Add(sourceFloats);
                frame++;
            } while (frame < frames && watch.ElapsedMilliseconds < 3);
            if (frame == frames)
                brokenTracks.Check();
            return frame == frames;
        }
        /// <summary>Whether the edit's bone layers change the motion, so <see cref="ApplyMotion"/> must run before the build.</summary>
        public bool EditsMotion => MotionEvaluator.Changes(motion, links);

        /// <summary>Whether the edit cuts the motion, so <see cref="ApplyCuts"/> must run before the layers and the build.</summary>
        public bool Cuts => cuts != null;

        /// <summary>Whether a cut blends as a person would move, which may follow the game's transitions (see <see cref="NaturalFill"/>).</summary>
        public bool BlendsNaturally => cuts?.BlendsNaturally == true;

        /// <summary>The skeleton the motion is sampled and written on.</summary>
        public SkeletonDescription Skeleton => targetDescription;

        /// <summary>
        /// Cuts the motion sampled on the source's grid into the output's (see <see cref="MotionCutter"/>),
        /// float tracks included, before the bone layers apply. From then on the samples are the
        /// output's. Touches managed state only, so it may run off the framework thread.
        /// </summary>
        public void ApplyCuts(TransitionGuides? guides, CancellationToken token)
        {
            if (cuts == null) return;
            if (expected.Count != frames) throw new InvalidOperationException("Sample the animation before cutting it.");
            // The source's float slots and the output skeleton's go through the cut side by side.
            var sourceSlots = rawFloats.Count > 0 ? rawFloats[0].Length : 0;
            var targetSlots = expectedFloats.Count > 0 ? expectedFloats[0].Length : 0;
            var slots = sourceSlots + targetSlots;
            float[]? floats = null;
            if (slots > 0)
            {
                floats = new float[(long)frames * slots];
                for (var f = 0; f < frames; f++)
                {
                    rawFloats[f].CopyTo(floats, f * slots);
                    expectedFloats[f].CopyTo(floats, f * slots + sourceSlots);
                }
            }
            var source = new MotionClip(targetDescription, sourceDuration, frames, floats, slots) { BlendHint = blendHint, Loops = clip.IsLoop };
            for (var f = 0; f < frames; f++)
                for (var b = 0; b < expected[f].Length; b++)
                    source.Set(f, b, FromHavok(expected[f][b]));
            var cut = MotionCutter.Apply(source, cuts, (int)Math.Round(duration * TimelineDocument.Fps), token, guides);
            expected.Clear();
            rawFloats.Clear();
            expectedFloats.Clear();
            for (var f = 0; f < cut.Samples; f++)
            {
                token.ThrowIfCancellationRequested();
                var values = new hkQsTransformf[cut.Bones];
                for (var b = 0; b < values.Length; b++)
                {
                    values[b] = ToHavok(cut.Get(f, b));
                    AnimationNative.CheckTransform(values[b]);
                }
                expected.Add(values);
                rawFloats.Add(slots > 0 ? cut.TrackFloats.AsSpan(f * slots, sourceSlots).ToArray() : []);
                expectedFloats.Add(slots > 0 ? cut.TrackFloats.AsSpan(f * slots + sourceSlots, targetSlots).ToArray() : []);
            }
            frames = cut.Samples;
            duration = cut.Duration;
        }

        /// <summary>
        /// Applies the edit's bone layers to every sampled pose, between sampling and the build: the
        /// layers see the motion at the output's times, and every bone they change gets a track. Touches
        /// managed state only, so it may run off the framework thread.
        /// </summary>
        public void ApplyMotion(CancellationToken token)
        {
            if (!EditsMotion) return;
            if (expected.Count != frames) throw new InvalidOperationException("Sample the animation before applying bone layers.");
            var clip = AnimationBakeRules.LayerClip(targetDescription, duration, frames, this.clip.IsLoop,
                retarget == null ? sourceTracks : retarget.MapTracks(sourceTracks), HipsOnHara);
            for (var f = 0; f < frames; f++)
                for (var b = 0; b < expected[f].Length; b++)
                    clip.Set(f, b, FromHavok(expected[f][b]));
            AnimationBakeRules.ApplyLayers(clip, motion, token, links);
            // A race copy's penetration bones as the edited file has them, rebuilt for this race.
            if (request.Operation == AnimationOperation.EditTimeline && request.Timeline?.Kept is { } kept)
                RaceCopies.Keep(clip, kept);
            for (var f = 0; f < frames; f++)
            {
                token.ThrowIfCancellationRequested();
                for (var b = 0; b < expected[f].Length; b++)
                {
                    var layered = clip.Get(f, b);
                    var value = ToHavok(layered);
                    AnimationNative.CheckTransform(value);
                    if (!AnimationBakeRules.Changed(FromHavok(expected[f][b]), layered)) continue;
                    affected.Add(b);
                    expected[f][b] = value;
                }
            }
            // As sampling does: each rotation on its previous sample's hemisphere, so compression takes the short way.
            for (var f = 1; f < frames; f++)
                for (var b = 0; b < expected[f].Length; b++)
                    if (Quaternion.Dot(AnimationNative.Rotation(expected[f - 1][b]), AnimationNative.Rotation(expected[f][b])) < 0)
                        fixed (hkQsTransformf* p = &expected[f][b]) AnimationNative.SetRotation(p, -AnimationNative.Rotation(*p));
        }

        /// <summary>
        /// Whether the clip has a whole-body turn a bake would move (<see cref="BodyTurn.Turns"/>), from <paramref name="count"/> samples
        /// spread over it on its source skeleton. Runs on the framework thread.
        /// </summary>
        public bool TurnsBody(int count)
        {
            if (!turnsBody || retarget != null) return false;
            var samples = Math.Max(2, count);
            var motion = new MotionClip(sourceDescription, Math.Max(sourceDuration, 1e-3f), samples);
            for (var i = 0; i < samples; i++)
            {
                sampler!.Sample(sourceDuration * i / (samples - 1));
                for (var b = 0; b < sampler.BoneCount; b++)
                    motion.Set(i, b, FromHavok(sampler.Transforms[b]));
            }
            return BodyTurn.Turns(motion);
        }

        /// <summary>
        /// Moves a whole-body turn the hips carry onto n_hara (<see cref="BodyTurn"/>), after the cuts and layers: every bone keeps
        /// its place, n_hara and the bones under it get tracks. Touches managed state only, so it may run off the framework thread.
        /// </summary>
        public void ApplyBodyTurn(CancellationToken token)
        {
            if (!turnsBody) return;
            if (expected.Count != frames) throw new InvalidOperationException("Sample the animation before moving its turn.");
            var clip = new MotionClip(targetDescription, duration, frames);
            for (var f = 0; f < frames; f++)
                for (var b = 0; b < expected[f].Length; b++)
                    clip.Set(f, b, FromHavok(expected[f][b]));
            if (!BodyTurn.Move(clip)) return;
            var bones = BodyTurn.Bones(targetDescription);
            for (var f = 0; f < frames; f++)
            {
                token.ThrowIfCancellationRequested();
                foreach (var b in bones)
                {
                    var value = ToHavok(clip.Get(f, b));
                    AnimationNative.CheckTransform(value);
                    expected[f][b] = value;
                    // As sampling does: each rotation on its previous sample's hemisphere, so compression takes the short way.
                    if (f > 0 && Quaternion.Dot(AnimationNative.Rotation(expected[f - 1][b]), AnimationNative.Rotation(expected[f][b])) < 0)
                        fixed (hkQsTransformf* p = &expected[f][b]) AnimationNative.SetRotation(p, -AnimationNative.Rotation(*p));
                }
            }
            foreach (var b in bones) affected.Add(b);
        }

        /// <summary>
        /// Readies the session to write <paramref name="motion"/> instead of sampling the source (see
        /// <see cref="ReplaceAsync"/>): the motion must be on the source skeleton, or on the standard the request rebuilds for,
        /// and a new length is refused where a cut or stretch would be. Runs on the framework thread; <see cref="FillMotion"/> follows.
        /// </summary>
        public void PrepareMotion(MotionClip motion)
        {
            // Validation samples float tracks with the blend hint applied, which FillMotion can't predict for these yet.
            if (AnimationBakeRules.AdditiveWithFloats(blendHint, floatSlots.Length))
                throw new InvalidDataException("This additive animation has float tracks, so Blender motion can't be used.");
            var written = retarget == null ? sourceDescription : targetDescription;
            if (motion.Skeleton.Fingerprint != written.Fingerprint || motion.Bones != written.Bones.Length)
                throw new InvalidDataException("The motion doesn't match this animation's skeleton.");
            if (retarget != null)
            {
                // Read here, on the framework thread, for FillMotion's managed work.
                floatTargets = new ReadOnlySpan<short>(outputMetadata->FloatTrackToFloatSlotIndices.Data,
                    outputMetadata->FloatTrackToFloatSlotIndices.Length).ToArray();
                targetFloats = new ReadOnlySpan<float>(skeleton->ReferenceFloats.Data, skeleton->FloatSlots.Length).ToArray();
            }
            if (floatSlots.Length > 0 && (motion.TrackFloats == null || motion.FloatTracks != floatSlots.Length))
                throw new InvalidDataException("The motion's float tracks are missing.");
            // Within a microsecond the clip keeps its own length exactly, which the metadata check compares.
            var length = AnimationBakeRules.ReplacementDuration(motion.Duration, sourceDuration);
            if (length != sourceDuration)
            {
                if (!AnimationPoseRules.ValidDuration(length)) throw new InvalidDataException("The new length must be between 1 frame and 10 minutes.");
                if (sourceDuration <= 0) throw new InvalidDataException("This animation has no length to change.");
                // Root motion and annotations are timed in seconds and have no writer here.
                if (originalAnimation->ExtractedMotion.ptr != null)
                    throw new InvalidDataException("This animation moves your character, so its length can't be changed.");
                for (var i = 0; i < originalAnimation->AnnotationTracks.Length; i++)
                    if (originalAnimation->AnnotationTracks[i].Annotations.Length > 0)
                        throw new InvalidDataException("This animation has Havok annotations, so its length can't be changed yet.");
                // Validation compares against this copy of the source's metadata, so it must carry the new length too.
                var metadataAnimation = arena.Alloc<AnimationNative.Interleaved>();
                native.Initialize(metadataAnimation, originalAnimation);
                metadataAnimation->Animation.Duration = length;
                outputMetadata->Animation = new hkRefPtr<hkaAnimation> { ptr = &metadataAnimation->Animation };
            }
            if ((long)motion.Samples * (skeleton->Bones.Length * sizeof(hkQsTransformf) + skeleton->FloatSlots.Length * 8) > AnimationPap.MaxFileSize)
                throw new InvalidDataException("This animation is too large to bake.");
            frames = motion.Samples;
            duration = length;
        }

        /// <summary>
        /// Takes <paramref name="motion"/>'s samples as what the build writes, and its float tracks; bones it moves
        /// away from their reference pose that the clip didn't track get a track. Touches managed state only.
        /// </summary>
        public void FillMotion(MotionClip motion, CancellationToken token)
        {
            if (motion.Samples != frames) throw new InvalidOperationException("Prepare the motion before filling it in.");
            expected.Clear();
            expectedFloats.Clear();
            rawFloats.Clear();
            float[] references = sourceDescription.ReferenceFloats.IsDefault ? [] : sourceDescription.ReferenceFloats.ToArray();
            for (var f = 0; f < frames; f++)
            {
                token.ThrowIfCancellationRequested();
                var values = new hkQsTransformf[motion.Bones];
                for (var b = 0; b < values.Length; b++)
                {
                    values[b] = ToHavok(motion.Get(f, b));
                    AnimationNative.CheckTransform(values[b]);
                }
                expected.Add(values);
                // Without a retarget the source's float slots are the output's.
                var floats = references.ToArray();
                for (var t = 0; t < floatSlots.Length; t++)
                    floats[floatSlots[t]] = motion.TrackFloats![f * motion.FloatTracks + t];
                rawFloats.Add(floats);
                var written = floats.ToArray();
                if (retarget != null)
                {
                    // As sampling maps them: each track's value onto the slot the rebuild's skeleton gives it.
                    written = targetFloats.ToArray();
                    for (var t = 0; t < floatSlots.Length; t++)
                        written[floatTargets[t]] = AnimationRetarget.MapFloat(floats[floatSlots[t]],
                            sourceDescription.ReferenceFloats[floatSlots[t]], targetDescription.ReferenceFloats[floatTargets[t]], blendHint);
                }
                expectedFloats.Add(written);
            }
            foreach (var bone in AnimationBakeRules.ReplacementTracks(retarget?.MapTracks(sourceTracks) ?? sourceTracks, motion))
                affected.Add(bone);
        }

        /// <summary>
        /// Whether the layers' moves of the hips go onto n_hara (<see cref="MotionClip.HipsOnHara"/>): a clip rebuilt for another race,
        /// which Live shows through the game's race conversion. Its save moves the hips that way too, so it plays as Live shows it.
        /// </summary>
        private bool HipsOnHara => request.RepairModel != null;

        /// <summary>The sampled motion as owned data, with each sample's float track values. Touches managed state only.</summary>
        public MotionClip Decode()
        {
            if (expected.Count != frames) throw new InvalidOperationException("Sample the animation before reading it.");
            var floats = new float[(long)frames * floatSlots.Length];
            for (var f = 0; f < frames; f++)
                for (var t = 0; t < floatSlots.Length; t++)
                    floats[f * floatSlots.Length + t] = rawFloats[f][floatSlots[t]];
            // Without a rebuild the source's tracks are the decoded skeleton's bones; a rebuild's retarget maps them onto its standard.
            var clip = new MotionClip(targetDescription, duration, frames, floats, floatSlots.Length)
            {
                SourceTracks = retarget == null ? [.. sourceTracks] : [.. retarget.MapTracks(sourceTracks)],
                ReferenceFollowers = referenceChannels == null ? [] : [.. referenceChannels.Followers
                    .Select(b => retarget?.BoneMap[b] ?? b).Where(b => b >= 0).Select(b => (short)b)],
                BlendHint = blendHint,
                Loops = this.clip.IsLoop,
                HipsOnHara = HipsOnHara,
            };
            for (var f = 0; f < frames; f++)
                for (var b = 0; b < expected[f].Length; b++)
                    clip.Set(f, b, FromHavok(expected[f][b]));
            AnimationBakeRules.RestRoot(clip);
            return clip;
        }

        /// <summary>
        /// The sampled source's body bone lengths (see <see cref="RaceFit"/>): its tracked bones, without those whose translation
        /// follows the sampling skeleton's reference. None for an additive clip. Touches managed state only.
        /// </summary>
        public ImmutableDictionary<string, float> SourceLengths() => blendHint != 0 ? ImmutableDictionary<string, float>.Empty
            : sourceBody.Lengths(referenceChannels == null ? null
                : Enumerable.Range(0, sourceDescription.Bones.Length).Where(b => referenceChannels.Components(b).HasFlag(ReferenceComponents.Translation)));

        /// <summary>
        /// The source's body bone lengths (see <see cref="SourceLengths"/>) from <paramref name="count"/> samples spread over it,
        /// in place of sampling it whole. Runs on the framework thread.
        /// </summary>
        public ImmutableDictionary<string, float> Measure(int count)
        {
            var samples = Math.Max(2, Math.Min(count, frames));
            for (var i = 0; i < samples; i++)
            {
                var time = sourceDuration * i / (samples - 1);
                sampler!.Sample(time);
                var values = new ReadOnlySpan<hkQsTransformf>(sampler.Transforms, sampler.BoneCount).ToArray();
                sourceBody.Add(b => AnimationNative.Translation(values[b]));
                if (referenceChannels == null)
                    continue;
                referenceSampler!.Sample(time);
                referenceChannels.Observe(values, new(sampler.Skeleton->ReferencePose.Data, sampler.BoneCount),
                    new(referenceSampler.Transforms, referenceSampler.BoneCount), new(referenceSampler.Skeleton->ReferencePose.Data, referenceSampler.BoneCount));
            }
            return SourceLengths();
        }

        /// <summary>The built output's body bone lengths (see <see cref="RaceFit"/>): the bones it has tracks for. None for an additive clip.</summary>
        public ImmutableDictionary<string, float> OutputLengths()
        {
            if (blendHint != 0)
                return ImmutableDictionary<string, float>.Empty;
            var output = new RaceFitSamples(targetDescription, builtTracks);
            foreach (var sample in expected)
                output.Add(b => AnimationNative.Translation(sample[b]));
            return output.Lengths();
        }

        private static MotionTransform FromHavok(hkQsTransformf t) => new(AnimationNative.Translation(t), AnimationNative.Rotation(t), AnimationNative.Scale(t));

        private static hkQsTransformf ToHavok(MotionTransform t)
        {
            hkQsTransformf value = default;
            value.Translation.X = t.Position.X; value.Translation.Y = t.Position.Y; value.Translation.Z = t.Position.Z;
            value.Rotation.X = t.Rotation.X; value.Rotation.Y = t.Rotation.Y; value.Rotation.Z = t.Rotation.Z; value.Rotation.W = t.Rotation.W;
            value.Scale.X = t.Scale.X; value.Scale.Y = t.Scale.Y; value.Scale.Z = t.Scale.Z;
            return value;
        }

        public void Build()
        {
            // Keep the source's tracks and add only bones the pose/IK changed; they are put in bone order below.
            var sourceTracks = new ReadOnlySpan<short>(originalBinding->TransformTrackToBoneIndices.Data,
                originalBinding->TransformTrackToBoneIndices.Length).ToArray();
            var tracks = new List<short>(retarget?.MapTracks(sourceTracks) ?? sourceTracks);
            if (tracks.Distinct().Count() != tracks.Count) throw new InvalidDataException("Duplicate track bindings are not supported.");
            tracks.AddRange(affected.Order().Where(i => !tracks.Contains((short)i)).Select(i => (short)i));
            // Channels the source left to the skeleton's reference pose stay trackless, so they follow
            // whatever skeleton plays the clip, as the source did, rather than freezing at the rest pose
            // of the skeleton sampled here. A bone an edit moved, or one with stored parts, keeps its track.
            if (referenceChannels != null)
                AnimationReferenceChannels.Drop(tracks, expected,
                    new ReadOnlySpan<hkQsTransformf>(skeleton->ReferencePose.Data, skeleton->Bones.Length),
                    referenceChannels.Followers.Select(b => retarget?.BoneMap[b] ?? b));
            // Bones the animation never moved get no track, repair included: a track per
            // bone of the target skeleton would bind bones no animation should drive.
            // Unticked bones get no track at all, whatever added them above, so nothing
            // in this animation drives them and in-game physics can move them again.
            AnimationBones.Exclude(tracks, expected,
                new ReadOnlySpan<hkQsTransformf>(skeleton->ReferencePose.Data, skeleton->Bones.Length), excluded);            // A reference-only repair still needs a sampled channel for a valid interleaved
            // source. Pin a bone the user kept rather than one they left out.
            if (tracks.Count == 0) tracks.Add((short)Enumerable.Range(0, skeleton->Bones.Length).First(i => !excluded.Contains(i)));
            // In bone order, as the game's clips are: converting a clip for another race, the game finds the ear nodes it holds at rest
            // by their rank among the tracked bones, so out of order it holds another bone (AnimationBones.JawAndEars). Partitioned
            // bindings keep their order.
            if (outputMetadata->PartitionIndices.Length == 0) tracks.Sort();
            var animation = arena.Alloc<AnimationNative.Interleaved>();
            native.Initialize(animation, originalAnimation);
            animation->Animation.Duration = duration;
            animation->Animation.NumberOfTransformTracks = tracks.Count;
            animation->Transforms = arena.Array<hkQsTransformf>(checked(frames * tracks.Count));
            animation->Floats = arena.Array<float>(checked(frames * originalAnimation->NumberOfFloatTracks));
            for (var f = 0; f < frames; f++)
            {
                for (var t = 0; t < tracks.Count; t++)
                    animation->Transforms[f * tracks.Count + t] = Encode(expected[f][tracks[t]], skeleton->ReferencePose[tracks[t]], originalBinding->BlendHint.Storage);
                for (var t = 0; t < originalAnimation->NumberOfFloatTracks; t++)
                    animation->Floats[f * originalAnimation->NumberOfFloatTracks + t] = rawFloats[f][originalBinding->FloatTrackToFloatSlotIndices[t]];
            }
            var binding = arena.BorrowBinding(outputMetadata);
            builtTracks = [.. tracks];
            binding->TransformTrackToBoneIndices = arena.Copy<short>(builtTracks);
            hkaAnimation* final = &animation->Animation;
            if (originalAnimation->Type is hkaAnimation.AnimationType.SplineCompressedAnimation or
                hkaAnimation.AnimationType.PredictiveCompressedAnimation)
            {
                // Compress only tracks. Avoid allocating annotation copies or extra motion references
                // that would be lost when reattaching the unchanged metadata from the source graph.
                animation->Animation.ExtractedMotion = default;
                animation->Animation.AnnotationTracks = default;
                final = compressed = native.Compress(arena, animation);
            }
            // The compressor must not discard these original channels.
            final->ExtractedMotion = originalAnimation->ExtractedMotion;
            final->AnnotationTracks = originalAnimation->AnnotationTracks;
            binding->Animation = new hkRefPtr<hkaAnimation> { ptr = final };
            // Release samplers before redirecting pointers in the resource graph.
            rawSampler!.Dispose(); rawSampler = null; sampler!.Dispose(); sampler = null;
            referenceSampler?.Dispose(); referenceSampler = null;
            doc!.Container->Animations[clip.BindingIndex] = new hkRefPtr<hkaAnimation> { ptr = final };
            doc.Container->Bindings[clip.BindingIndex] = new hkRefPtr<hkaAnimationBinding> { ptr = binding };
            replaced = true;
        }
        public void BeginValidation(byte[] bytes)
        {
            verification = new AnimationNative.Document(bytes);
            if (verification.Container->Bindings.Length != originalPrints.Length) throw new InvalidDataException("Baking changed the binding count.");
            for (var i = 0; i < originalPrints.Length; i++)
            {
                if (i != clip.BindingIndex && AnimationNative.Fingerprint(verification.Container->Bindings[i].ptr) != originalPrints[i])
                    throw new InvalidDataException("Baking changed an unselected animation.");
                if (AnimationNative.ExtractedMotionFingerprint(verification.Container->Bindings[i].ptr, motionPath) != originalMotionPrints[i])
                    throw new InvalidDataException("Baking changed extracted motion.");
            }
            var binding = verification.Container->Bindings[clip.BindingIndex].ptr;
            if (AnimationNative.MetadataFingerprint(binding) != AnimationNative.MetadataFingerprint(outputMetadata))
                throw new InvalidDataException("Baking changed annotations or binding metadata.");
            if (binding->Animation.ptr->Duration != duration || binding->BlendHint.Storage != originalBinding->BlendHint.Storage ||
                binding->Animation.ptr->NumberOfFloatTracks != originalAnimation->NumberOfFloatTracks ||
                binding->Animation.ptr->AnnotationTracks.Length != originalAnimation->AnnotationTracks.Length)
                throw new InvalidDataException("Baking changed required animation metadata.");
            verifySampler = new AnimationNative.Sampler(skeleton, binding);
        }
        public bool ValidateBatch(CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                token.ThrowIfCancellationRequested();
                verifySampler!.Sample(Time(validationFrame));
                for (var i = 0; i < verifySampler.BoneCount; i++)
                    if (!AnimationNative.Near(verifySampler.Transforms[i], expected[validationFrame][i], 0.002f))
                        throw new InvalidDataException($"The baked animation failed the pose check at frame {validationFrame}, bone {skeleton->Bones[i].Name.String}. No files were replaced.");
                for (var i = 0; i < skeleton->FloatSlots.Length; i++)
                    if (!float.IsFinite(verifySampler.Floats[i]) || Math.Abs(verifySampler.Floats[i] - expectedFloats[validationFrame][i]) > 0.002f)
                        throw new InvalidDataException("Baking changed a float animation channel.");
                validationFrame++;
            } while (validationFrame < frames && watch.ElapsedMilliseconds < 3);
            return validationFrame == frames;
        }
        public void Dispose()
        {
            verifySampler?.Dispose(); verifySampler = null; verification?.Dispose(); verification = null;
            rawSampler?.Dispose(); rawSampler = null; sampler?.Dispose(); sampler = null;
            referenceSampler?.Dispose(); referenceSampler = null;
            targetSampler?.Dispose(); targetSampler = null;
            if (replaced && doc != null)
            {
                doc.Container->Animations[clip.BindingIndex] = new hkRefPtr<hkaAnimation> { ptr = originalAnimation };
                doc.Container->Bindings[clip.BindingIndex] = new hkRefPtr<hkaAnimationBinding> { ptr = originalBinding };
                replaced = false;
            }
            if (compressed != null)
            {
                // These references point into the original graph, which retains ownership.
                compressed->ExtractedMotion = default; compressed->AnnotationTracks = default;
                compressed->VirtDtor(0); compressed = null;
            }
            doc?.Dispose(); doc = null; skeletonDoc?.Dispose(); skeletonDoc = null; arena.Dispose();
        }
    }
}
