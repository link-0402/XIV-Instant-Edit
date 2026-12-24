using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>A blend put before an appended clip: the frame the timeline before it ends on, the clip starting on the next, and the blend's length.</summary>
internal sealed record AppendedBlend(int At, int Frames);

/// <summary>
/// Another clip played after the timeline: the timeline as it plays now, then every frame of the clip, as one motion on the open
/// clip's skeleton. The added clip goes on from where the body ends. Pure.
/// </summary>
internal static class MotionAppend
{
    private const string TooLong = "The timeline would be too long.";

    // A clip that moves neither thigh is an upper-body one: the game plays it over what the rest of the body does.
    private static readonly string[] Thighs = ["j_asi_a_l", "j_asi_a_r"];

    /// <summary>
    /// The timeline as it plays now: <paramref name="output"/> (its motion cut or stretched) with <paramref name="layers"/> but those that
    /// stay live after the append (<see cref="StaysLive"/>, <see cref="Ui.Timeline.TimelineEdits.AppendMotion"/>). A Fix clipping layer
    /// keeps out of its partner's body as <paramref name="links"/> has it, out of your own alone without it.
    /// </summary>
    public static MotionClip Played(MotionClip output, IReadOnlyList<MotionLayer>? layers, CancellationToken token, MotionLinkSet? links = null)
    {
        var played = output.Clone();
        MotionEvaluator.Apply(played, [.. (layers ?? []).Where(layer => !StaysLive(layer))], token, links);
        return played;
    }

    /// <summary>
    /// Whether <paramref name="layer"/> stays a layer on the part already there: it follows a partner (<see cref="MotionLinks.Tracked"/>). A Fix
    /// clipping layer with a partner bakes in as one without does: it corrects what plays, wherever it stands among the layers.
    /// </summary>
    public static bool StaysLive(MotionLayer layer) => MotionLinks.Tracked(layer) && !ClipPartners.FollowsPartner(layer);

    /// <summary>Whether <paramref name="layer"/> goes into the motion of an append and changes it.</summary>
    public static bool Bakes(MotionLayer layer) => !StaysLive(layer) && MotionEvaluator.Active(layer);

    /// <summary>Whether one of <paramref name="layers"/> bakes with a partner's body track, so an append, a still pose or Blender waits while tracks are built, as a save does.</summary>
    public static bool BakesPartner(IReadOnlyList<MotionLayer> layers) => layers.Any(ClipPartners.MayChange);

    /// <summary>
    /// Why nothing can go after a timeline with <paramref name="layers"/>: the layers that follow a partner stay live on the part already
    /// there while the others bake into its motion, so one that a baked layer acts after (a close or match loop acts last) would change
    /// that part. Null when none does.
    /// </summary>
    public static string? Refusal(IReadOnlyList<MotionLayer>? layers)
    {
        var live = false;
        foreach (var layer in (layers ?? []).OrderBy(layer => layer.Fix?.Kind is MotionFixKind.MatchLoop or MotionFixKind.CloseLoop ? 1 : 0))
        {
            if (StaysLive(layer))
                live |= layer.Enabled;
            else if (live && Bakes(layer))
                return "Layers that follow a partner must be last.";
        }
        return null;
    }

    /// <summary>What the motion is called with <paramref name="added"/> after <paramref name="earlier"/>, the motion the timeline played: both, unless that was the clip's own or a still pose.</summary>
    public static string Named(MotionReplacement? earlier, string added) =>
        earlier?.Origin is { Still: false, Action.Length: > 0 } from ? $"{from.Action} + {added}" : added;

    /// <summary>
    /// <paramref name="donor"/>, a game or mod animation on its own skeleton, played after <paramref name="before"/>, the timeline as it plays
    /// now. <paramref name="convertsRace"/>: the donor's skeleton is another race's than <paramref name="before"/>'s.
    /// </summary>
    public static MotionClip Append(MotionClip before, MotionClip donor, bool convertsRace, CancellationToken token)
    {
        var after = Fit(before, donor, convertsRace, token);
        Continue(before, after);
        token.ThrowIfCancellationRequested();
        return Join(before, after);
    }

    /// <summary>
    /// <paramref name="donor"/> on <paramref name="before"/>'s skeleton, one sample a frame, by bone name as the game plays another skeleton's
    /// clip (<see cref="AnimationRetarget"/>). The bones it doesn't move rest, or hold <paramref name="before"/>'s last pose under an upper-body donor.
    /// </summary>
    internal static MotionClip Fit(MotionClip before, MotionClip donor, bool convertsRace, CancellationToken token)
    {
        if (before.BlendHint != 0 || donor.BlendHint != 0)
            throw new InvalidDataException("Additive animations can't be appended.");
        var (from, to) = (donor.Skeleton, before.Skeleton);
        // A clip of a single pose has no length of its own: it holds for the shortest one.
        var frames = Math.Max(TimelineDocument.MinLength, TimelineDocument.MotionFrames(donor.Duration) ?? TimelineDocument.MinLength);
        if (Length(before) + 1 + frames > TimelineDocument.MaxLength)
            throw new InvalidDataException(TooLong);

        short[] tracks = donor.SourceTracks.IsDefaultOrEmpty ? [.. Enumerable.Range(0, donor.Bones).Select(b => (short)b)] : [.. donor.SourceTracks];
        // A bone whose track follows the skeleton's reference pose plays at the reference of the skeleton it is on.
        var turned = donor.ReferenceFollowers.IsDefaultOrEmpty ? tracks : [.. tracks.Except(donor.ReferenceFollowers)];
        var retarget = from.Fingerprint == to.Fingerprint ? null
            : new AnimationRetarget(from, to, new AnimationChannels(from.Name, [.. turned], [], [], null, null), dropMissing: true, convertsRace: convertsRace);
        var index = MotionEvaluator.Index(to);
        var moves = new bool[to.Bones.Length];
        foreach (var track in tracks)
            if (index.TryGetValue(from.Bones[track].Name, out var bone))
                moves[bone] = true;
        if (Thighs.Any(name => index.TryGetValue(name, out var thigh) && moves[thigh]))
            Array.Fill(moves, true);

        var after = MotionHold.Held(before, Length(before), frames);
        var held = Sample(before, before.Samples - 1);
        for (var k = 0; k <= frames; k++)
        {
            token.ThrowIfCancellationRequested();
            var pose = donor.Pose(k);
            if (retarget != null)
                pose = [.. retarget.Map([.. pose.Select(bone => bone.ToBone())]).Select(MotionTransform.From)];
            for (var b = 0; b < moves.Length; b++)
                after.Set(k, b, moves[b] ? pose[b] : held[b]);
        }
        return after;
    }

    /// <summary>Moves <paramref name="after"/>'s body sideways and forward so it starts where <paramref name="before"/>'s ends. Height and facing stay.</summary>
    internal static void Continue(MotionClip before, MotionClip after)
    {
        if (Gap(before, after) is { } gap)
            Move(after, MotionEvaluator.Index(after.Skeleton)[MotionHold.Body], gap);
    }

    /// <summary>
    /// How far <paramref name="after"/>'s body moves sideways and forward so its first sample stands where <paramref name="before"/>'s last
    /// does; null without the body bone or with broken numbers.
    /// </summary>
    internal static Vector3? Gap(MotionClip before, MotionClip after)
    {
        if (before.Samples == 0 || after.Samples == 0 || !MotionEvaluator.Index(after.Skeleton).TryGetValue(MotionHold.Body, out var hip) ||
            !MotionEvaluator.Index(before.Skeleton).TryGetValue(MotionHold.Body, out var was))
            return null;
        var end = MotionEvaluator.ModelSpace(before.Skeleton, Sample(before, before.Samples - 1))[was].Position;
        var start = MotionEvaluator.ModelSpace(after.Skeleton, Sample(after, 0))[hip].Position;
        var move = new Vector3(end.X - start.X, 0, end.Z - start.Z);
        return float.IsFinite(move.X) && float.IsFinite(move.Z) ? move : null;
    }

    /// <summary>Moves the bone <paramref name="hip"/> by <paramref name="move"/>, in character space, on every sample.</summary>
    internal static void Move(MotionClip clip, int hip, Vector3 move)
    {
        var parent = clip.Skeleton.Bones[hip].Parent;
        for (var s = 0; s < clip.Samples; s++)
        {
            // The move is in character space; the body's position is in its parent's.
            var local = parent < 0 ? move
                : Vector3.Transform(move, Quaternion.Inverse(Quaternion.Normalize(MotionEvaluator.ModelSpace(clip.Skeleton, Sample(clip, s))[parent].Rotation)));
            var at = clip.Get(s, hip);
            clip.Set(s, hip, at with { Position = at.Position + local });
        }
    }

    /// <summary>
    /// <paramref name="after"/> played after <paramref name="before"/> (the timeline as it plays now) as one clip on before's
    /// skeleton, one sample a frame: before's frames, then every sample of after from the next frame on. The float tracks are
    /// before's, its last held through after.
    /// </summary>
    public static MotionClip Join(MotionClip before, MotionClip after)
    {
        if (!ReferenceEquals(before.Skeleton, after.Skeleton) && before.Skeleton.Fingerprint != after.Skeleton.Fingerprint)
            throw new InvalidDataException("The added clip is for a different skeleton.");
        var first = Length(before);
        var frames = first + after.Samples;
        if (frames > TimelineDocument.MaxLength || (frames + 1L) * before.Bones * MotionClip.Stride * sizeof(float) > MotionClip.MaxBytes)
            throw new InvalidDataException(TooLong);
        var tracks = before.FloatTracks;
        float[]? floats = null;
        if (before.TrackFloats is { } source)
        {
            floats = new float[(long)(frames + 1) * tracks];
            for (var k = 0; k <= frames; k++)
            {
                var at = before.Duration <= 0 ? 0
                    : (int)MathF.Round(Math.Clamp(Math.Min(k, first) / (float)TimelineDocument.Fps / before.Duration, 0, 1) * (before.Samples - 1));
                Array.Copy(source, (long)at * tracks, floats, (long)k * tracks, tracks);
            }
        }
        var clip = new MotionClip(before.Skeleton, frames / (float)TimelineDocument.Fps, frames + 1, floats, tracks)
        {
            SourceTracks = before.SourceTracks,
            ReferenceFollowers = before.ReferenceFollowers,
            BlendHint = before.BlendHint,
            Loops = before.Loops,
            HipsOnHara = before.HipsOnHara,
        };
        for (var k = 0; k <= first; k++)
        {
            var pose = before.Pose(k);
            for (var b = 0; b < pose.Length; b++)
                clip.Set(k, b, pose[b]);
        }
        for (var s = 0; s < after.Samples; s++)
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(first + 1 + s, b, after.Get(s, b));
        MotionEvaluator.Continuity(clip);
        return clip;
    }

    /// <summary>A clip's length in timeline frames.</summary>
    public static int Length(MotionClip clip) =>
        TimelineDocument.MotionFrames(clip.Duration) ?? throw new InvalidDataException("Could not read the timeline length.");

    private static MotionTransform[] Sample(MotionClip clip, int sample)
    {
        var pose = new MotionTransform[clip.Bones];
        for (var b = 0; b < pose.Length; b++)
            pose[b] = clip.Get(sample, b);
        return pose;
    }
}
