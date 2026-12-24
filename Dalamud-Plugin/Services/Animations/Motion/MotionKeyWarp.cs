using System.Collections.Immutable;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The retime a Motion keys layer plays (<see cref="MotionKeyPlan"/>): a bone whose keys moved reads the motion entering the layer
/// where its time map says, and inside a span a deleted key smooths it plays the clean curve through its kept keys. Always in
/// full, whatever the layer's strength, parts, fades or range: those act on its value changes only (<see cref="MotionKeyPlans.AsOffset"/>).
/// Bones that don't retime are never written. Pure managed code: the bake, Live and the one-pose evaluation use it alike.
/// n_root keeps the clip's timing: the game mutes a played clip's n_root track, and the bake folds a changed n_root onto its
/// children (<see cref="MotionEvaluator.FoldRoot"/>), so a retimed root would show as a root edit. Its value keys still apply.
/// </summary>
internal static class MotionKeyWarp
{
    /// <summary>How far, in frames, a bone's source may be from the frame it plays at for the sample to stay as it is.</summary>
    private const float Still = 1e-4f;

    /// <summary>Whether <paramref name="bone"/> plays retimed: it retimes in the plan and isn't n_root.</summary>
    private static bool Warps(MotionKeyPlan plan, string bone) => bone != "n_root" && plan.Retimes(bone);

    /// <summary>The retime over <paramref name="clip"/>, reading from a copy of the clip as it enters the layer.</summary>
    public static void Apply(MotionClip clip, MotionLayer layer, MotionKeyPlan plan, Dictionary<string, int> index, CancellationToken token)
    {
        MotionClip? entering = null;
        Dictionary<int, MotionKey>? eases = null;
        foreach (var bone in plan.Bones)
        {
            token.ThrowIfCancellationRequested();
            if (!Warps(plan, bone) || !index.TryGetValue(bone, out var b))
                continue;
            var motion = entering ??= clip.Clone();
            var keys = plan.Of(bone);
            var curve = Curve.Of(layer, plan, bone, ref eases);
            Func<float, MotionTransform> read = source => MotionRepeats.At(motion, b, source);
            for (var i = 0; i < clip.Samples; i++)
                if (Value(plan, keys, curve, clip.Frame(i), read) is { } value)
                    clip.Set(i, b, value);
        }
    }

    /// <summary>The retime of one pose at <paramref name="frame"/>; <paramref name="before"/>(t, b) is bone b's local transform entering the layer at frame t.</summary>
    public static void At(SkeletonDescription skeleton, MotionTransform[] pose, MotionLayer layer, MotionKeyPlan plan, Dictionary<string, int> index, float frame,
        Func<float, int, MotionTransform> before)
    {
        if (pose.Length != skeleton.Bones.Length)
            throw new InvalidDataException("The pose does not match the skeleton.");
        Dictionary<int, MotionKey>? eases = null;
        foreach (var bone in plan.Bones)
        {
            if (!Warps(plan, bone) || !index.TryGetValue(bone, out var b))
                continue;
            if (Value(plan, plan.Of(bone), Curve.Of(layer, plan, bone, ref eases), frame, source => before(source, b)) is { } value)
                pose[b] = value;
        }
    }

    /// <summary>
    /// The value at timeline <paramref name="frame"/> of a bone with <paramref name="keys"/>, <paramref name="read"/> giving the entering
    /// motion at a frame of it; null to keep it as it is. Past the plan's last frame the motion plays on unretimed.
    /// </summary>
    private static MotionTransform? Value(MotionKeyPlan plan, ImmutableArray<PlannedKey> keys, Curve? curve, float frame, Func<float, MotionTransform> read)
    {
        var source = frame > plan.Length ? frame : plan.SourceAt(keys, frame);
        if (curve?.At(source, frame, read) is { } smoothed)
            return smoothed;
        return MathF.Abs(source - frame) <= Still ? null : read(source);
    }

    /// <summary>
    /// A bone's clean curves where deleted keys smooth it: across each smoothed span, from the key at its start to the key at its
    /// end (at their frames, valued with the entering motion at their sources), eased the start key's way: a value key's own where
    /// the layer has one at its frame, else the layer's (Flow as Smooth, <see cref="MotionEvaluator.CurveOf(MotionLayer, MotionKey)"/>).
    /// Keys the user added inside a span don't shape it; their value changes go on top of it.
    /// </summary>
    private sealed class Curve
    {
        private readonly (PlannedKey From, PlannedKey To, MotionCurve? Ease)[] spans;

        private Curve(MotionKeyPlan plan, string bone, MotionLayer layer, Dictionary<int, MotionKey> eases)
        {
            var keys = plan.Of(bone);
            var found = new List<(PlannedKey From, PlannedKey To, MotionCurve? Ease)>();
            foreach (var (from, to) in plan.Smoothed(bone))
            {
                PlannedKey? start = null, end = null;
                foreach (var key in keys)
                {
                    if (key.Source == from)
                        start ??= key;
                    else if (key.Source == to)
                        end ??= key;
                }
                if (start is { } a && end is { } b)
                    found.Add((a, b, eases.TryGetValue(a.Frame, out var own) ? MotionEvaluator.CurveOf(layer, own) : MotionEvaluator.CurveOf(layer.Interpolation, null)));
            }
            spans = [.. found];
        }

        /// <summary>The bone's curves; null when no deleted key smooths it. <paramref name="eases"/> holds the layer's keys by frame, made on first use.</summary>
        public static Curve? Of(MotionLayer layer, MotionKeyPlan plan, string bone, ref Dictionary<int, MotionKey>? eases)
        {
            if (plan.Smoothed(bone).IsEmpty)
                return null;
            eases ??= layer.Keys.GroupBy(key => key.Frame).ToDictionary(group => group.Key, group => group.First());
            return new Curve(plan, bone, layer, eases);
        }

        /// <summary>The curve at timeline <paramref name="frame"/> when <paramref name="source"/> is inside a smoothed span, its ends left out; else null.</summary>
        public MotionTransform? At(float source, float frame, Func<float, MotionTransform> read)
        {
            foreach (var (from, to, ease) in spans)
                if (source > from.Source && source < to.Source)
                {
                    var t = (frame - from.Frame) / (to.Frame - from.Frame);
                    return MotionEvaluator.Eased(read(from.Source), read(to.Source), ease is { } curve ? curve.Ease(t) : 0);
                }
            return null;
        }
    }
}