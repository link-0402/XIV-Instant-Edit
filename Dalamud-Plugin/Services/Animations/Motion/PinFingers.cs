using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A hand pin's held fingers (<see cref="MotionPin.Fingers"/>): the hand's finger bones (<see cref="HandRig"/>) keep the curl the
/// motion gives them where the hand is held, so they stay on what the hand grips. Only their local turns are held. Pure.
/// </summary>
internal static class PinFingers
{
    /// <summary>
    /// The finger bones <paramref name="pin"/> holds, each chain root first: none unless it holds its fingers, pins a hand and the
    /// skeleton has a hand rig there.
    /// </summary>
    public static ImmutableArray<int> Bones(SkeletonDescription skeleton, MotionPin pin)
    {
        if (!pin.Fingers || pin.Bone is not (PinChains.HandL or PinChains.HandR) ||
            HandRig.For(skeleton, pin.Bone == PinChains.HandL ? MotionSide.Left : MotionSide.Right) is not { } rig)
            return [];
        return [.. rig.Chains.SelectMany(chain => chain.Bones)];
    }

    /// <summary>
    /// Each stretch of <paramref name="path"/>'s held finger turns, by stretch then finger: every finger's local turn on
    /// <paramref name="clip"/> averaged over the stretch's samples, a stretch over the loop's seam over both parts, the seam once.
    /// </summary>
    public static Quaternion[][] StretchTurns(MotionClip clip, PlantedPath path, ImmutableArray<int> bones)
    {
        var turns = new Quaternion[path.Stretches.Length][];
        for (var s = 0; s < turns.Length; s++)
        {
            var stretch = path.Stretches[s];
            var seam = stretch.First > stretch.Last;
            // Round a loop the last sample is the first one's moment.
            var to = seam || path.Wraps && stretch.First == 0 && stretch.Last == clip.Samples - 1 ? clip.Samples - 2 : stretch.Last;
            turns[s] = new Quaternion[bones.Length];
            for (var j = 0; j < bones.Length; j++)
            {
                var reference = Quaternion.Normalize(clip.Get(stretch.First, bones[j]).Rotation);
                var sum = Vector4.Zero;
                void Add(int from, int last)
                {
                    for (var i = from; i <= last; i++)
                    {
                        var q = MotionEvaluator.Align(Quaternion.Normalize(clip.Get(i, bones[j]).Rotation), reference);
                        sum += new Vector4(q.X, q.Y, q.Z, q.W);
                    }
                }
                Add(stretch.First, to);
                if (seam)
                    Add(0, stretch.Last);
                turns[s][j] = sum.LengthSquared() < 1e-12f ? reference : Quaternion.Normalize(new Quaternion(sum.X, sum.Y, sum.Z, sum.W));
            }
        }
        return turns;
    }

    /// <summary>Each finger's local transform at each of <paramref name="frames"/> (timeline frames), by finger then key: the nearest sample's.</summary>
    public static MotionTransform[][] KeyTurns(MotionClip clip, int[] frames, ImmutableArray<int> bones)
    {
        var samples = frames.Select(frame => clip.Duration > 0
            ? Math.Clamp((int)MathF.Round(frame * (clip.Samples - 1) / (TimelineDocument.Fps * clip.Duration)), 0, clip.Samples - 1)
            : 0).ToArray();
        return [.. bones.Select(bone => samples.Select(sample => clip.Get(sample, bone)).ToArray())];
    }

    /// <summary>
    /// Finger <paramref name="finger"/>'s held turn at <paramref name="sample"/>: null where no stretch holds; where stretches' eases
    /// overlap, their turns (<see cref="StretchTurns"/>) blended by each one's hold, as <see cref="PlantedPath.Target"/> blends spots.
    /// </summary>
    public static Quaternion? Held(PlantedPath path, Quaternion[][] turns, int finger, int sample)
    {
        var total = 0f;
        var holding = 0;
        var last = -1;
        var sum = Vector4.Zero;
        Quaternion? reference = null;
        for (var s = 0; s < path.Stretches.Length; s++)
        {
            var hold = path.HoldOf(s, sample);
            if (hold <= 0)
                continue;
            holding++;
            last = s;
            total += hold;
            reference ??= turns[s][finger];
            var q = MotionEvaluator.Align(turns[s][finger], reference.Value);
            sum += new Vector4(q.X, q.Y, q.Z, q.W) * hold;
        }
        if (total <= 0)
            return null;
        if (holding == 1 && total >= 1)
            return turns[last][finger];
        return sum.LengthSquared() < 1e-12f ? reference : Quaternion.Normalize(new Quaternion(sum.X, sum.Y, sum.Z, sum.W));
    }

    /// <summary>
    /// Turns each of <paramref name="bones"/> in <paramref name="local"/> toward its <paramref name="held"/> turn (by its place in
    /// <paramref name="bones"/>; null leaves it) by <paramref name="weight"/>, and refreshes <paramref name="model"/> below them.
    /// </summary>
    public static void Hold(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, ImmutableArray<int> bones,
        Func<int, Quaternion?> held, float weight)
    {
        if (weight <= 0 || bones.IsEmpty)
            return;
        var changed = false;
        for (var j = 0; j < bones.Length; j++)
        {
            if (held(j) is not { } turn)
                continue;
            var current = Quaternion.Normalize(local[bones[j]].Rotation);
            local[bones[j]] = local[bones[j]] with
            {
                Rotation = Quaternion.Normalize(Quaternion.Slerp(current, MotionEvaluator.Align(Quaternion.Normalize(turn), current), Math.Min(weight, 1))),
            };
            changed = true;
        }
        if (!changed)
            return;
        foreach (var bone in bones)
            if (!bones.Contains(skeleton.Bones[bone].Parent))
                PinSolver.Refresh(skeleton, local, model, bone);
    }
}
