using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// What a copy motion layer plays: another clip's body bones as it moves them, read from the animation
/// <paramref name="Donor"/> (the loader's timeline <paramref name="Key"/>, made for <paramref name="Race"/>), sampled
/// <paramref name="Samples"/> times over <paramref name="Duration"/> seconds. Each bone's local rotation is x, y, z, w per
/// sample (<paramref name="Rotations"/>, one sample when it holds still); its position and scale, x, y, z per sample, are
/// kept only when they change. The layer copies the donor frames <paramref name="From"/> to <paramref name="To"/> (0 for
/// the donor's end); with <paramref name="Fit"/> they play once over the layer, sped up or slowed down.
/// </summary>
internal sealed record MotionCopy(string Donor, string Key, string? Race, float Duration, int Samples, int From,
    ImmutableDictionary<string, ImmutableArray<float>> Rotations, ImmutableDictionary<string, ImmutableArray<float>> Positions,
    ImmutableDictionary<string, ImmutableArray<float>> Scales, int To = 0, bool Fit = false);

/// <summary>
/// Motion copied from another clip: read from a decoded clip, checked, and played onto a pose in place of the bones' own.
/// The copied frames play once over the layer when fitted; otherwise a range no longer than the layer plays a whole number
/// of times, each stretched a little to fit, and a longer one plays a part as long as the layer from its first frame at its
/// own pace. Either way each pass is closed onto its start, so a loop starts over seamlessly.
/// </summary>
internal static class MotionCopies
{
    /// <summary>The most samples a copied motion keeps: two minutes at 30 a second.</summary>
    public const int MaxSamples = MotionIdles.MaxSamples;
    /// <summary>The roots, copied only when picked by hand: they move the whole character.</summary>
    public static readonly ImmutableArray<string> Roots = ["n_root", MotionHold.Body];
    // A bone turning less than this (degrees) over the whole clip is stored as one sample.
    private const float StillAngle = .05f;
    // A bone moving or scaling less than this over the whole clip keeps no position or scale.
    private const float Still = 1e-4f;
    private static readonly string[] Parts = ["Spine", "Neck and head", "Left arm", "Right arm", "Left fingers", "Right fingers", "Left leg", "Right leg", "Tail"];
    private static readonly ImmutableArray<PoseGroup> Groups = [.. PoseMap.Groups.Where(group => Parts.Contains(group.Name))];

    /// <summary>Whether <paramref name="bone"/> is copied from a donor: a body part the chips offer, or a root.</summary>
    public static bool Stored(string bone) => Roots.Contains(bone) || Groups.Any(group => group.Contains(bone));

    /// <summary>
    /// The motion of <paramref name="donor"/> to copy, called <paramref name="name"/>: every stored bone's local transforms,
    /// rotations aligned sample to sample so they never turn the long way. Throws when the clip has no length or none of those bones.
    /// </summary>
    public static MotionCopy Read(MotionClip donor, string name, string key, string? race)
    {
        if (!(donor.Duration > 0))
            throw new InvalidDataException("This animation has no length to copy.");
        var samples = Math.Min(donor.Samples, MaxSamples);
        var rotations = ImmutableDictionary.CreateBuilder<string, ImmutableArray<float>>(StringComparer.Ordinal);
        var positions = ImmutableDictionary.CreateBuilder<string, ImmutableArray<float>>(StringComparer.Ordinal);
        var scales = ImmutableDictionary.CreateBuilder<string, ImmutableArray<float>>(StringComparer.Ordinal);
        var bones = donor.Skeleton.Bones;
        for (var b = 0; b < bones.Length; b++)
        {
            var bone = bones[b].Name;
            if (!Stored(bone))
                continue;
            var first = donor.Get(0, b);
            var start = Quaternion.Normalize(first.Rotation);
            var turn = new float[samples * 4];
            var place = new float[samples * 3];
            var size = new float[samples * 3];
            bool turns = false, moves = false, scaled = false;
            var previous = start;
            for (var k = 0; k < samples; k++)
            {
                var value = MotionIdles.At(donor, b, k, samples);
                var q = MotionEvaluator.Align(Quaternion.Normalize(value.Rotation), previous);
                previous = q;
                turn[k * 4] = q.X; turn[k * 4 + 1] = q.Y; turn[k * 4 + 2] = q.Z; turn[k * 4 + 3] = q.W;
                place[k * 3] = value.Position.X; place[k * 3 + 1] = value.Position.Y; place[k * 3 + 2] = value.Position.Z;
                size[k * 3] = value.Scale.X; size[k * 3 + 1] = value.Scale.Y; size[k * 3 + 2] = value.Scale.Z;
                turns |= Degrees(q, start) > StillAngle;
                moves |= Vector3.Distance(value.Position, first.Position) > Still;
                scaled |= Vector3.Distance(value.Scale, first.Scale) > Still;
            }
            rotations[bone] = turns ? [.. turn] : [start.X, start.Y, start.Z, start.W];
            if (moves)
                positions[bone] = [.. place];
            if (scaled)
                scales[bone] = [.. size];
        }
        if (rotations.Count == 0)
            throw new InvalidDataException("This animation has no body bones to copy.");
        return new MotionCopy(name, key, race, donor.Duration, samples, 0, rotations.ToImmutable(), positions.ToImmutable(), scales.ToImmutable());
    }

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(a, b)), 0, 1)) * 180 / MathF.PI;

    /// <summary>Throws when <paramref name="copy"/> can't be read: its samples, length, frame range or values.</summary>
    public static void Validate(MotionCopy copy, string name)
    {
        if (copy.Donor == null || copy.Key == null || copy.Rotations == null || copy.Positions == null || copy.Scales == null ||
            copy.Samples < 2 || copy.Samples > MaxSamples || !float.IsFinite(copy.Duration) || copy.Duration <= 0 || copy.Duration > 3600 ||
            copy.From < 0 || copy.From > Frames(copy) || copy.To < 0 || copy.To > 0 && (copy.To <= copy.From || copy.To > Frames(copy)) ||
            !Tracks(copy.Rotations, 4, copy.Samples) || !Tracks(copy.Positions, 3, copy.Samples) ||
            !Tracks(copy.Scales, 3, copy.Samples))
            throw new InvalidDataException($"{name} has copied motion that can't be read.");
    }

    private static bool Tracks(ImmutableDictionary<string, ImmutableArray<float>> tracks, int stride, int samples) =>
        tracks.All(pair => !string.IsNullOrEmpty(pair.Key) && !pair.Value.IsDefault && (pair.Value.Length == stride || pair.Value.Length == samples * stride) &&
                           pair.Value.All(float.IsFinite));

    /// <summary>The donor's length in frames.</summary>
    public static float Frames(MotionCopy copy) => copy.Duration * TimelineDocument.Fps;

    /// <summary>Whether <paramref name="copy"/> has any bone to copy.</summary>
    public static bool Moves(MotionCopy copy) => copy.Rotations.Count > 0 || copy.Positions.Count > 0 || copy.Scales.Count > 0;

    /// <summary>Whether <paramref name="layer"/> copies <paramref name="bone"/>: a picked one, or with none picked any but the roots.</summary>
    private static bool Covers(MotionLayer layer, string bone) => layer.Bones.IsEmpty ? !Roots.Contains(bone) : layer.Bones.Contains(bone);

    /// <summary>The bones <paramref name="layer"/> changes: the copied ones it covers, in the parts it changes.</summary>
    public static IEnumerable<string> Moved(MotionLayer layer)
    {
        if (layer.Copy is not { } copy)
            return [];
        var bones = new HashSet<string>(StringComparer.Ordinal);
        if (layer.Components.HasFlag(PoseComponents.Rotation))
            bones.UnionWith(copy.Rotations.Keys);
        if (layer.Components.HasFlag(PoseComponents.Position))
            bones.UnionWith(copy.Positions.Keys);
        if (layer.Components.HasFlag(PoseComponents.Scale))
            bones.UnionWith(copy.Scales.Keys);
        return bones.Where(bone => Covers(layer, bone));
    }

    /// <summary>
    /// <paramref name="layers"/> as a save's record keeps them: each copy keeps only the bones its layer copies, so several
    /// long copies stay within the size a record loads at.
    /// </summary>
    public static ImmutableArray<MotionLayer> Saved(ImmutableArray<MotionLayer> layers) =>
        layers.IsDefaultOrEmpty ? layers : [.. layers.Select(layer => layer is { Kind: MotionLayerKind.CopyMotion, Copy: { } copy }
            ? layer with { Copy = copy with { Rotations = Kept(copy.Rotations, layer), Positions = Kept(copy.Positions, layer), Scales = Kept(copy.Scales, layer) } }
            : layer)];

    private static ImmutableDictionary<string, ImmutableArray<float>> Kept(ImmutableDictionary<string, ImmutableArray<float>> tracks, MotionLayer layer) =>
        tracks.Where(pair => Covers(layer, pair.Key)).ToImmutableDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    // Where the layer's timing starts and how long it runs: the loop itself on a loop the layer covers (MotionEvaluator.Wraps).
    private static (float Start, float Span) Span(MotionLayer layer, float loop) =>
        MotionEvaluator.Wraps(layer, loop) ? (0, loop) : (layer.Start, layer.End - layer.Start);

    /// <summary>The donor frames the layer copies: From to To (the donor's end when To is 0), at least a frame long.</summary>
    public static (float From, float To) Range(MotionCopy copy)
    {
        var own = Frames(copy);
        var to = copy.To > 0 ? Math.Min(copy.To, own) : own;
        return (Math.Clamp(copy.From, 0, Math.Max(0, to - 1)), to);
    }

    /// <summary>Whether the copied frames are longer than the layer and not fitted, so a part of them plays at its own pace.</summary>
    public static bool Part(MotionCopy copy, MotionLayer layer, float loop = 0)
    {
        var (from, to) = Range(copy);
        return !copy.Fit && to - from > Span(layer, loop).Span;
    }

    /// <summary>The donor frames that play: a part's first layer-long stretch, or else the whole range.</summary>
    public static (float From, float To) PlayedFrames(MotionCopy copy, MotionLayer layer, float loop = 0)
    {
        var (from, to) = Range(copy);
        return Part(copy, layer, loop) ? (from, from + Span(layer, loop).Span) : (from, to);
    }

    /// <summary>How many times the copied frames play over the layer: once for a part or when fitted.</summary>
    public static int Times(MotionCopy copy, MotionLayer layer, float loop = 0)
    {
        if (copy.Fit || Part(copy, layer, loop))
            return 1;
        var (from, to) = Range(copy);
        return (int)Math.Max(1, MathF.Round(Span(layer, loop).Span / (to - from)));
    }

    /// <summary>How fast the copied frames play: donor frames per layer frame, 1 for a part.</summary>
    public static float Speed(MotionCopy copy, MotionLayer layer, float loop = 0)
    {
        var (from, to) = PlayedFrames(copy, layer, loop);
        return Times(copy, layer, loop) * (to - from) / Span(layer, loop).Span;
    }

    /// <summary>
    /// Where in the donor's samples <paramref name="frame"/> falls, and the samples its pass runs between: the frames
    /// <see cref="PlayedFrames"/> names, played <see cref="Times"/> times over the layer, so a part keeps its own pace and
    /// a fitted or repeated range is stretched to fit.
    /// </summary>
    public static (float From, float To, float At) SampleAt(MotionCopy copy, MotionLayer layer, float frame, float loop = 0)
    {
        var (start, span) = Span(layer, loop);
        var (from, to) = PlayedFrames(copy, layer, loop);
        var per = (copy.Samples - 1) / Frames(copy);
        var times = Times(copy, layer, loop);
        var through = Math.Clamp((frame - start) / span, 0, 1) * times;
        var cycle = through >= times ? 1 : through - MathF.Floor(through);
        return (from * per, to * per, (from + cycle * (to - from)) * per);
    }

    /// <summary>
    /// Plays <paramref name="layer"/>'s copied motion onto one pose at <paramref name="frame"/>, at <paramref name="weight"/>
    /// (its amount through its fades, at most 1), for the bones it covers in <paramref name="mask"/> (null for all): each
    /// part it changes goes toward the donor's value, rotation by slerp, position and scale in a line. Each pass is closed
    /// onto its start: the gap between its last sample and its first is taken out evenly over the pass. Bones the skeleton
    /// lacks are skipped.
    /// </summary>
    public static void Apply(Span<MotionTransform> pose, MotionLayer layer, Dictionary<string, int> index, HashSet<int>? mask, float frame, float weight,
        float loop = 0)
    {
        if (layer.Copy is not { } copy || weight <= 0)
            return;
        weight = Math.Min(weight, 1);
        var (from, to, at) = SampleAt(copy, layer, frame, loop);
        var t = to > from ? (at - from) / (to - from) : 0;
        if (layer.Components.HasFlag(PoseComponents.Rotation))
            foreach (var (bone, track) in copy.Rotations)
                if (Target(layer, bone, index, mask) is { } b)
                {
                    var value = Rotation(track, at);
                    if (track.Length > 4)
                    {
                        var gap = Rotation(track, to) * Quaternion.Inverse(Rotation(track, from));
                        value = Quaternion.Normalize(MotionEvaluator.Pow(Quaternion.Inverse(gap), t) * value);
                    }
                    pose[b] = pose[b] with { Rotation = MotionEvaluator.Slerp(pose[b].Rotation, value, weight) };
                }
        if (layer.Components.HasFlag(PoseComponents.Position))
            foreach (var (bone, track) in copy.Positions)
                if (Target(layer, bone, index, mask) is { } b)
                    pose[b] = pose[b] with { Position = Vector3.Lerp(pose[b].Position, Closed(track, from, to, at, t), weight) };
        if (layer.Components.HasFlag(PoseComponents.Scale))
            foreach (var (bone, track) in copy.Scales)
                if (Target(layer, bone, index, mask) is { } b)
                    pose[b] = pose[b] with { Scale = Vector3.Lerp(pose[b].Scale, Closed(track, from, to, at, t), weight) };
    }

    private static int? Target(MotionLayer layer, string bone, Dictionary<string, int> index, HashSet<int>? mask) =>
        Covers(layer, bone) && index.TryGetValue(bone, out var b) && (mask == null || mask.Contains(b)) ? b : null;

    private static Quaternion Rotation(ImmutableArray<float> track, float at)
    {
        if (track.Length == 4)
            return Quaternion.Normalize(new Quaternion(track[0], track[1], track[2], track[3]));
        var last = track.Length / 4 - 1;
        var low = Math.Clamp((int)at, 0, last);
        var high = Math.Min(low + 1, last);
        return MotionEvaluator.Slerp(Turn(track, low), Turn(track, high), at - low);
    }

    private static Quaternion Turn(ImmutableArray<float> track, int k) => new(track[k * 4], track[k * 4 + 1], track[k * 4 + 2], track[k * 4 + 3]);

    // A position or scale at sample at, with the pass's gap taken out evenly.
    private static Vector3 Closed(ImmutableArray<float> track, float from, float to, float at, float t) =>
        track.Length == 3 ? Place(track, 0) : Place(track, at) - (Place(track, to) - Place(track, from)) * t;

    private static Vector3 Place(ImmutableArray<float> track, float at)
    {
        var last = track.Length / 3 - 1;
        var low = Math.Clamp((int)at, 0, last);
        var high = Math.Min(low + 1, last);
        var a = new Vector3(track[low * 3], track[low * 3 + 1], track[low * 3 + 2]);
        var b = new Vector3(track[high * 3], track[high * 3 + 1], track[high * 3 + 2]);
        return Vector3.Lerp(a, b, at - low);
    }
}
