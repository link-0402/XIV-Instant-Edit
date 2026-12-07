using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Moves a whole-body turn the hips carry onto <c>n_hara</c>, their and the spine's common parent, as the game's own lying poses carry
/// it (user ruling 2026-11-25). Kept on <c>j_kosi</c> and <c>j_sebo_a</c> separately, a turn near 180 degrees can sit on opposite
/// sides of it for the two (165 degrees one way, 168 the other, on a standing clip), and the game's blend into the clip takes each
/// the short way, so the hips and chest swing opposite ways as it starts. Only when the hips turn more than <see cref="MoveDegrees"/>
/// about <c>n_hara</c>'s up axis somewhere in the clip; every bone keeps its place in model space. Pure.
/// </summary>
internal static class BodyTurn
{
    /// <summary>From this turn of the hips off their rest about the up axis, in degrees, the turn moves onto <c>n_hara</c>.</summary>
    public const float MoveDegrees = 90;

    /// <summary>
    /// The least share of the hips' turn about the up axis (the length of its twist part; 1 for a pure turn about it, 0 for hips tipped
    /// fully over) a clip needs on every sample for the move: under it the twist is ill-defined and the clip keeps its n_hara.
    /// </summary>
    public const float MinTwist = .3f;

    private const string Body = "n_hara", Hips = "j_kosi";

    /// <summary>The bones a move rewrites on <paramref name="skeleton"/>: <c>n_hara</c> and every bone right under it; empty without both bones.</summary>
    public static int[] Bones(SkeletonDescription skeleton)
    {
        var index = MotionEvaluator.Index(skeleton);
        if (!index.TryGetValue(Body, out var body) || !index.TryGetValue(Hips, out var hips) || skeleton.Bones[hips].Parent != body)
            return [];
        return [body, .. Enumerable.Range(0, skeleton.Bones.Length).Where(b => skeleton.Bones[b].Parent == body)];
    }

    /// <summary>
    /// Moves <paramref name="clip"/>'s body turn onto <c>n_hara</c> in place, sample by sample: <c>n_hara</c> takes the hips' turn about
    /// its up axis, and every bone under it is turned back by as much. Returns whether it moved one.
    /// </summary>
    public static bool Move(MotionClip clip)
    {
        var bones = Bones(clip.Skeleton);
        if (Angles(clip, bones) is not { } angles)
            return false;
        var body = bones[0];
        for (var s = 0; s < clip.Samples; s++)
        {
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angles[s]);
            var back = Quaternion.Inverse(turn);
            var own = clip.Get(s, body);
            clip.Set(s, body, own with { Rotation = Quaternion.Normalize(Quaternion.Normalize(own.Rotation) * turn) });
            foreach (var child in bones.AsSpan(1))
            {
                var value = clip.Get(s, child);
                clip.Set(s, child, value with { Position = Vector3.Transform(value.Position, back), Rotation = Quaternion.Normalize(back * Quaternion.Normalize(value.Rotation)) });
            }
        }
        return true;
    }

    /// <summary>Whether <see cref="Move"/> would move a turn of <paramref name="clip"/>'s; the clip stays as it is.</summary>
    public static bool Turns(MotionClip clip) => Angles(clip, Bones(clip.Skeleton)) != null;

    /// <summary>The hips' turn about n_hara's up axis on every sample, continuous, in radians; null when the clip has none to move.</summary>
    private static float[]? Angles(MotionClip clip, int[] bones)
    {
        if (bones.Length == 0 || clip.Samples == 0)
            return null;
        var hips = MotionEvaluator.Index(clip.Skeleton)[Hips];
        var rest = Quaternion.Inverse(Quaternion.Normalize(clip.Skeleton.Bones[hips].Reference.Rotation));
        var angles = new float[clip.Samples];
        for (var s = 0; s < clip.Samples; s++)
        {
            // The hips' turn off their rest in n_hara's space, and its twist about n_hara's up axis, kept continuous from sample to sample.
            var turn = Quaternion.Normalize(Quaternion.Normalize(clip.Get(s, hips).Rotation) * rest);
            // Hips tipped near upside down (face down, a handstand) have no clear turn about the up axis: it could jump between samples.
            if (MathF.Sqrt(turn.Y * turn.Y + turn.W * turn.W) < MinTwist)
                return null;
            var angle = 2 * MathF.Atan2(turn.Y, turn.W);
            angle -= MathF.Tau * MathF.Round(angle / MathF.Tau);
            if (s > 0)
                angle += MathF.Tau * MathF.Round((angles[s - 1] - angle) / MathF.Tau);
            angles[s] = angle;
        }
        return angles.Max(MathF.Abs) > MoveDegrees * MathF.PI / 180 ? angles : null;
    }
}
