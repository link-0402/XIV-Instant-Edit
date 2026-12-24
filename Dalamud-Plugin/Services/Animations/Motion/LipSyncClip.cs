using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The mouth shapes a sound plays, one shape vector per timeline frame over (Close, Open, Jaw, Round, Wide, Press), as a Mouth shapes
/// layer's keys blend to (<see cref="MotionMouths.Vector"/>), stored frame after frame.
/// </summary>
internal sealed record LipSyncShapes(int Frames, ImmutableArray<float> Values)
{
    /// <summary>Frame <paramref name="frame"/>'s vector.</summary>
    public ReadOnlySpan<float> At(int frame) => Values.AsSpan(frame * MouthRecipes.Parts, MouthRecipes.Parts);

    /// <summary>
    /// The lip-sync-only hiss shape (s, sh, f) over (Close, Open, Jaw, Round, Wide, Press): teeth nearly together, lips a little wide.
    /// Not a layer key shape: the layer has no S (the user's ruling). Bake names don't hash it: a change needs a
    /// <see cref="LipSyncClip.Version"/> bump.
    /// </summary>
    public static ImmutableArray<float> Hiss { get; } = [0, .1f, .1f, 0, .5f, 0];

    /// <summary>
    /// The shapes <paramref name="curve"/> says, frame by frame: each shape's recipe at the amount it plays then, and Hiss's shape.
    /// Without <paramref name="round"/> or <paramref name="wide"/> (the face has no Round or Wide base) O and Oo, or E and Ee, play as A,
    /// so they still open.
    /// </summary>
    public static LipSyncShapes From(LipSyncCurve curve, bool round = true, bool wide = true)
    {
        var frames = curve.Frames;
        var values = new float[frames * MouthRecipes.Parts];
        for (var f = 0; f < frames; f++)
        {
            for (var i = 0; i < LipSyncCurve.Shapes; i++)
            {
                var amount = curve.At(f, i);
                if (!(amount > 0))
                    continue;
                for (var part = 0; part < MouthRecipes.Parts; part++)
                    values[f * MouthRecipes.Parts + part] += amount * (i == LipSyncCurve.Hiss ? Hiss[part] : MouthRecipes.Weight(Played(LipSyncCurve.ShapeOf(i), round, wide), part));
            }
        }
        return new(frames, [.. values]);
    }

    /// <summary><paramref name="shape"/> as a face plays it: A for a round or wide shape the face has no base for.</summary>
    private static MouthShape Played(MouthShape shape, bool round, bool wide) => shape switch
    {
        MouthShape.O or MouthShape.Oo when !round => MouthShape.A,
        MouthShape.E or MouthShape.Ee when !wide => MouthShape.A,
        _ => shape,
    };
}

/// <summary>
/// A lip baked into a face's nor1 lip, before a timeline names it: the whole PAP, the lip's entry there, its length in frames and its
/// binding's fingerprint. The entry is the bake's own, so a reused bake never stamps another entry of a face that moved its lip.
/// </summary>
internal sealed record LipBake(byte[] Pap, int Entry, int Frames, string Print)
{
    /// <summary>The bake as the clip <paramref name="name"/>: a stamped copy (<see cref="LipSyncClip.Stamp"/>) with its entry and fingerprint.</summary>
    public (byte[] Pap, int EntryIndex, string Name, string Print) As(string name) => (LipSyncClip.Stamp(Pap, Entry, name, Frames), Entry, name, Print);
}

/// <summary>
/// Builds the clip lips made from a sound play: per timeline frame the face at rest, then the sound's <see cref="LipSyncShapes"/> played
/// on it from the face's Mouth shapes bases as the layer plays them (evened, <see cref="MouthEvening"/>), times Mouth open. Dalamud-free.
/// </summary>
internal static class LipSyncClip
{
    /// <summary>
    /// Goes up when what a built clip looks like changes, so generated names don't reuse older clips. 3: the Mouth shapes bases and
    /// recipes, evened, in place of nor1's own open (2026-11-29). 4: lip sync analysis 3, vowels from formants, M for hums and gaps,
    /// hiss and breaths (2026-12-06).
    /// </summary>
    public const int Version = 4;

    private static readonly string[] MouthGroups = ["Mouth and lips", "Jaw and teeth", "Tongue"];

    /// <summary>Whether lips made from a sound may move <paramref name="bone"/>: a mouth, lip, jaw, teeth or tongue bone.</summary>
    public static bool IsMouth(string bone) =>
        PoseMap.FaceGroups.Any(group => MouthGroups.Contains(group.Name, StringComparer.Ordinal) && group.Contains(bone));

    /// <summary>The sample where <paramref name="clip"/>'s mouth bones turn furthest from their reference: a lip's widest open.</summary>
    public static int PeakSample(MotionClip clip)
    {
        var mouth = Enumerable.Range(0, clip.Skeleton.Bones.Length).Where(b => IsMouth(clip.Skeleton.Bones[b].Name)).ToArray();
        var best = 0;
        var most = -1.0;
        for (var s = 0; s < clip.Samples; s++)
        {
            var sum = 0.0;
            foreach (var b in mouth)
            {
                var dot = Math.Abs(System.Numerics.Quaternion.Dot(clip.Get(s, b).Rotation, clip.Skeleton.Bones[b].Reference.Rotation));
                sum += 2 * Math.Acos(Math.Min(1.0, dot));
            }
            if (sum > most) { most = sum; best = s; }
        }
        return best;
    }

    /// <summary><paramref name="changes"/> with lip bones only: Round, Wide and Press shape the lips and leave the jaw to Jaw.</summary>
    public static ImmutableDictionary<string, ImmutableArray<float>> LipsOnly(ImmutableDictionary<string, ImmutableArray<float>> changes) =>
        changes.Where(pair => PoseMap.FaceGroups.Any(group => group.Name == "Mouth and lips" && group.Contains(pair.Key)))
            .ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>
    /// The clip on <paramref name="skeleton"/>: one sample per frame of <paramref name="shapes"/> (at least two), every bone at its
    /// reference pose with that frame's shape played on it from <paramref name="bases"/> (<see cref="MotionMouths.Play"/>), at
    /// <paramref name="mouthOpen"/>. The track layout (<paramref name="sourceTracks"/>, <paramref name="referenceFollowers"/>) is the
    /// template lip's, so the bake keeps its tracks. <paramref name="weights"/> (by frame, over 0 to <paramref name="weightEnd"/>, the
    /// lips' length) scale Mouth open frame by frame as a layer's weight scales it
    /// (<see cref="MotionEvaluator.WeightAt(ImmutableArray{MotionWeight}, float, float, float)"/>); null for none.
    /// </summary>
    public static MotionClip Build(SkeletonDescription skeleton, LipSyncShapes shapes, MouthBases bases, float mouthOpen, sbyte blendHint,
        ImmutableArray<short> sourceTracks = default, ImmutableArray<short> referenceFollowers = default,
        ImmutableArray<MotionWeight>? weights = null, int weightEnd = 0)
    {
        var points = weights is { IsDefaultOrEmpty: false } given ? given : [];
        var frames = shapes.Frames;
        var samples = Math.Max(2, frames);
        var clip = new MotionClip(skeleton, (samples - 1) / (float)TimelineDocument.Fps, samples)
        {
            BlendHint = blendHint,
            SourceTracks = sourceTracks.IsDefault ? [] : sourceTracks,
            ReferenceFollowers = referenceFollowers.IsDefault ? [] : referenceFollowers,
            Loops = false,
        };
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var b = 0; b < skeleton.Bones.Length; b++)
            index.TryAdd(skeleton.Bones[b].Name, b);
        var play = new MotionMouths.MouthPlay(bases, null, skeleton, index);
        var pose = new MotionTransform[skeleton.Bones.Length];
        for (var s = 0; s < samples; s++)
        {
            var f = Math.Min(s, frames - 1);
            for (var b = 0; b < pose.Length; b++)
                pose[b] = MotionTransform.From(skeleton.Bones[b].Reference);
            if (f >= 0)
                play.Play(pose, shapes.At(f), mouthOpen * MotionEvaluator.WeightAt(points, 0, weightEnd, f));
            for (var b = 0; b < pose.Length; b++)
                clip.Set(s, b, pose[b]);
        }
        return clip;
    }

    /// <summary>
    /// A lip entry's own timeline (<paramref name="tmb"/>, the template lip's) for the clip <paramref name="name"/> of
    /// <paramref name="frames"/> frames: its one C009 names the clip and it and the header last as long. The game plays the clip
    /// the C009 names, not the entry's: a copy still naming the template plays the template (measured 2026-11-21).
    /// </summary>
    /// <exception cref="InvalidDataException">The timeline has no C009 or more than one, or the name or length is out of range.</exception>
    public static byte[] EntryTimeline(byte[] tmb, string name, int frames)
    {
        if (name.Length is 0 or > 31)
            throw new InvalidDataException($"A lip-sync clip name must be 1 to 31 characters, not {name.Length}.");
        if (frames is < 1 or > LipSyncAudio.MaxFrames)
            throw new InvalidDataException($"A lip-sync clip of {frames} frames is out of range.");
        var file = TmbFile.Parse(tmb);
        var motions = file.Entries.Where(e => e.Magic == "C009").ToArray();
        if (motions.Length != 1)
            throw new InvalidDataException($"A lip-sync timeline must have one C009 entry, not {motions.Length}.");
        file.SetString(motions[0].Id, name);
        if (motions[0].Int32(12) != frames) file.SetInt32(motions[0].Id, 12, frames);
        if (file.Length != frames) file.SetLength(frames);
        var output = file.ToArray(out _);
        _ = TmbFile.Parse(output);
        return output;
    }

    /// <summary>
    /// A baked lip (<paramref name="pap"/>, its entry <paramref name="entry"/>) as the clip <paramref name="name"/> of <paramref name="frames"/>
    /// frames: a new PAP whose entry's timeline names it (<see cref="EntryTimeline"/>), so one bake can play under the name each use asks for.
    /// </summary>
    public static byte[] Stamp(byte[] pap, int entry, string name, int frames)
    {
        var file = new AnimationPap(pap);
        return file.WithTimeline(entry, EntryTimeline(file.TimelineBytes(entry), name, frames));
    }
}
