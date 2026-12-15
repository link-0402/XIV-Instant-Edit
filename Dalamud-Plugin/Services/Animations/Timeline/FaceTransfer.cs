using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Use for: a face that exists only baked, carried from the face folder it was saved in to another race's or face's, relative to
/// the face it was made from (the saver's base) and the other folder's own (its base), both still. Turns are measured in head space,
/// relative to the face root <see cref="Root"/>, whose axes are the same on every face: each bone turns there as it turned against the
/// saver's base. A bone's own move goes through its parents' base frames, scaled by how long its chain is on each face. Bones are
/// matched by name; a bone the saved face lacks, or doesn't move, keeps the other folder's base.
/// </summary>
internal static class FaceTransfer
{
    /// <summary>The face root head space is measured from.</summary>
    public const string Root = "j_kao";

    // The game's still faces turn under 0.056 degrees between their samples: below these a face is still, and a saved face its base. Their
    // position noise is unmeasured; half a millimetre is still far below the moves that matter.
    private const float StillTurn = 0.2f * MathF.PI / 180, StillMove = 0.0005f, StillScale = 0.001f;
    // Below these a bone keeps its base value exactly, so a bone nothing moves stays as the other folder's base has it.
    private const float SameTurn = 0.00001f, SameMove = 0.000001f, SameScale = 0.000001f;
    // A chain shorter than this has no length to scale by: its moves go over 1:1.
    private const float NoLength = 0.00001f;
    // How far a chain's length may scale a move: faces differ by up to about 2.2 times, so more is a rig the measure doesn't fit.
    private const float MinReach = 0.25f, MaxReach = 4;

    /// <summary>Whether <paramref name="clip"/> is a pose: no longer than <see cref="TimelineDocument.PoseFrames"/>, its samples alike.</summary>
    public static bool Still(MotionClip clip)
    {
        if (TimelineDocument.Frames(clip.Duration) > TimelineDocument.PoseFrames)
            return false;
        for (var s = 1; s < clip.Samples; s++)
            for (var b = 0; b < clip.Bones; b++)
                if (!Close(clip.Get(s, b), clip.Get(0, b), StillTurn, StillMove, StillScale))
                    return false;
        return true;
    }

    /// <summary>Whether <paramref name="face"/> moves any bone away from <paramref name="still"/>'s first sample, bones matched by name.</summary>
    public static bool Differs(MotionClip face, MotionClip still)
    {
        var index = MotionEvaluator.Index(still.Skeleton);
        for (var b = 0; b < face.Bones; b++)
        {
            if (!index.TryGetValue(face.Skeleton.Bones[b].Name, out var at))
                continue;
            var rest = still.Get(0, at);
            for (var s = 0; s < face.Samples; s++)
                if (!Close(face.Get(s, b), rest, StillTurn, StillMove, StillScale))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="source"/>, a face on the saver's face skeleton made from <paramref name="sourceBase"/> (on the same skeleton), carried
    /// onto <paramref name="targetBase"/>'s skeleton: as long as <paramref name="source"/>, with <paramref name="targetBase"/>'s tracks, blend
    /// hint and float values. Null when it can't be: a base that moves, a skeleton without <see cref="Root"/>, the two source clips on
    /// different skeletons, or a target without any of the bones the face moves. <paramref name="note"/> hears of a move scale held to its limits.
    /// </summary>
    public static MotionClip? Transfer(MotionClip source, MotionClip sourceBase, MotionClip targetBase, Action<string>? note = null)
    {
        var s = source.Skeleton;
        var t = targetBase.Skeleton;
        if (sourceBase.Skeleton.Fingerprint != s.Fingerprint || sourceBase.Bones != source.Bones || !Still(sourceBase) || !Still(targetBase))
            return null;
        var sIndex = MotionEvaluator.Index(s);
        var tIndex = MotionEvaluator.Index(t);
        if (!sIndex.TryGetValue(Root, out var sRoot) || !tIndex.TryGetValue(Root, out var tRoot))
            return null;
        var sUnder = Under(s, sRoot);
        var tUnder = Under(t, tRoot);

        // The saved face's bones that move against its base, each on its own. Those the target lacks are left out; a target with none of those
        // that move beyond a file's own noise (an old rig without jaw or tongue) can't show the face.
        var moved = new bool[source.Bones];
        var (moves, shown) = (false, false);
        for (var b = 0; b < source.Bones; b++)
        {
            if (!sUnder[b])
                continue;
            var rest = sourceBase.Get(0, b);
            var clearly = false;
            for (var i = 0; i < source.Samples && !clearly; i++)
            {
                moved[b] |= !Close(source.Get(i, b), rest, SameTurn, SameMove, SameScale);
                clearly = !Close(source.Get(i, b), rest, StillTurn, StillMove, StillScale);
            }
            moves |= clearly;
            shown |= clearly && tIndex.TryGetValue(s.Bones[b].Name, out var there) && tUnder[there];
        }
        if (moves && !shown)
            return null;

        // Each target bone's source bone under the root (-1 for none), and how far its moves reach there against the source.
        var map = new int[t.Bones.Length];
        var reach = new float[t.Bones.Length];
        for (var b = 0; b < map.Length; b++)
        {
            map[b] = tUnder[b] && sIndex.TryGetValue(t.Bones[b].Name, out var from) && sUnder[from] ? from : -1;
            reach[b] = map[b] < 0 ? 1 : Reach(s, map[b], t, b, note);
        }

        var sHead0 = new Quaternion[s.Bones.Length];
        var tHead0 = new Quaternion[t.Bones.Length];
        Head(s, sUnder, b => sourceBase.Get(0, b).Rotation, sHead0);
        Head(t, tUnder, b => targetBase.Get(0, b).Rotation, tHead0);
        var floats = targetBase.TrackFloats == null ? null : new float[(long)source.Samples * targetBase.FloatTracks];
        var clip = new MotionClip(t, source.Duration, source.Samples, floats, targetBase.FloatTracks)
        {
            SourceTracks = targetBase.SourceTracks, ReferenceFollowers = targetBase.ReferenceFollowers, BlendHint = targetBase.BlendHint,
            Loops = source.Loops,
        };
        var sHead = new Quaternion[s.Bones.Length];
        var head = new Quaternion[t.Bones.Length];
        for (var i = 0; i < source.Samples; i++)
        {
            Head(s, sUnder, b => source.Get(i, b).Rotation, sHead);
            for (var b = 0; b < t.Bones.Length; b++)
            {
                var rest = targetBase.Get(0, b);
                var from = map[b];
                var value = rest;
                if (from >= 0 && moved[from])
                {
                    var now = source.Get(i, from);
                    var was = sourceBase.Get(0, from);
                    var parent = t.Bones[b].Parent;
                    var parentHead = parent == tRoot ? Quaternion.Identity : head[parent];
                    var sParent = s.Bones[from].Parent;
                    var rotation = rest.Rotation;
                    // The bone's turn in head space against the saver's base, put onto this face's base there, then local to its parent as built.
                    // On the base's side of the sphere: the two files may store the same turn with opposite signs.
                    if (Turn(now.Rotation, was.Rotation) > SameTurn)
                        rotation = MotionEvaluator.Align(Quaternion.Normalize(Quaternion.Inverse(parentHead) *
                                                         (Quaternion.Normalize(sHead[from] * Quaternion.Inverse(sHead0[from])) * tHead0[b])), rest.Rotation);
                    // Only the bone's own move, from the saver's parent frame through head space into this face's parent frame, scaled to its chain.
                    var position = rest.Position;
                    var move = now.Position - was.Position;
                    if (move.Length() > SameMove)
                    {
                        var inHead = sParent == sRoot ? move : Vector3.Transform(move, sHead0[sParent]);
                        position += reach[b] * (parent == tRoot ? inHead : Vector3.Transform(inHead, Quaternion.Inverse(tHead0[parent])));
                    }
                    value = new MotionTransform(position, rotation, new Vector3(
                        Scaled(rest.Scale.X, now.Scale.X, was.Scale.X), Scaled(rest.Scale.Y, now.Scale.Y, was.Scale.Y), Scaled(rest.Scale.Z, now.Scale.Z, was.Scale.Z)));
                }
                clip.Set(i, b, value);
                head[b] = tUnder[b] ? Quaternion.Normalize((t.Bones[b].Parent == tRoot ? Quaternion.Identity : head[t.Bones[b].Parent]) * value.Rotation) : Quaternion.Identity;
            }
            if (floats != null)
                for (var f = 0; f < targetBase.FloatTracks; f++)
                    floats[(long)i * targetBase.FloatTracks + f] = targetBase.TrackFloats![f];
        }
        return clip;
    }

    // Closest: a millimetre of a bone's position weighs as much as a degree of its turn.
    private const float MetreWeight = MathF.PI / 180 / 0.001f;

    /// <summary>
    /// Which of <paramref name="candidates"/>, still faces, <paramref name="face"/> was most likely made from: the one whose pose is nearest the
    /// face's bones that hold still (its rest bones), by each bone's turn in head space (under <see cref="Root"/>) plus its position (a
    /// millimetre weighs as a degree), summed over those bones and averaged over the face's samples. The bones the face moves are left out for
    /// every candidate alike, as their pose says what was added, not what it was made from; when it moves every bone they all count. Bones the
    /// face and every candidate leave at the skeleton's rest are skipped. Only candidates on the face's skeleton that are <see cref="Still"/>
    /// count, and <paramref name="scored"/> hears each one's index and score; the nearest wins, a tie the earlier. -1 when none counts, no bone
    /// counts, or the skeleton has no <see cref="Root"/>.
    /// </summary>
    public static int Closest(MotionClip face, IReadOnlyList<MotionClip> candidates, Action<int, float>? scored = null)
    {
        var skeleton = face.Skeleton;
        if (!MotionEvaluator.Index(skeleton).TryGetValue(Root, out var root))
            return -1;
        var under = Under(skeleton, root);
        var heads = new Quaternion[face.Samples][];
        for (var i = 0; i < face.Samples; i++)
        {
            heads[i] = new Quaternion[face.Bones];
            Head(skeleton, under, b => face.Get(i, b).Rotation, heads[i]);
        }
        // The face's rest bones: under the root, holding their head-space turn and position over its samples.
        var resting = new bool[face.Bones];
        for (var b = 0; b < face.Bones; b++)
        {
            resting[b] = under[b];
            for (var i = 1; i < face.Samples && resting[b]; i++)
                resting[b] = Turn(heads[i][b], heads[0][b]) <= StillTurn && Vector3.Distance(face.Get(i, b).Position, face.Get(0, b).Position) <= StillMove;
        }
        if (!resting.Any(rest => rest))
            Array.Copy(under, resting, under.Length);
        var counted = Enumerable.Range(0, candidates.Count).Where(c => candidates[c].Skeleton.Fingerprint == skeleton.Fingerprint &&
                                                                       candidates[c].Bones == face.Bones && Still(candidates[c])).ToList();
        // A bone at the skeleton's rest in the face and in every candidate says nothing: left out for all of them alike.
        for (var b = 0; b < face.Bones; b++)
        {
            var rest = skeleton.Bones[b].Reference;
            resting[b] &= !(Enumerable.Range(0, face.Samples).All(i => AtRest(face.Get(i, b), rest)) && counted.All(c => AtRest(candidates[c].Get(0, b), rest)));
        }
        if (!resting.Any(rest => rest))
            return -1;

        var (best, bestScore) = (-1, float.MaxValue);
        var head0 = new Quaternion[face.Bones];
        foreach (var c in counted)
        {
            var candidate = candidates[c];
            Head(skeleton, under, b => candidate.Get(0, b).Rotation, head0);
            var score = 0f;
            for (var b = 0; b < face.Bones; b++)
            {
                if (!resting[b])
                    continue;
                var still = candidate.Get(0, b);
                var sum = 0f;
                for (var i = 0; i < face.Samples; i++)
                    sum += Turn(heads[i][b], head0[b]) + MetreWeight * Vector3.Distance(face.Get(i, b).Position, still.Position);
                score += sum / face.Samples;
            }
            scored?.Invoke(c, score);
            if (score < bestScore)
                (best, bestScore) = (c, score);
        }
        return best;

        static bool AtRest(MotionTransform value, BoneTransform rest) =>
            Turn(value.Rotation, rest.Rotation) <= SameTurn && Vector3.Distance(value.Position, rest.Position) <= SameMove;
    }

    /// <summary>Which bones are below <paramref name="root"/> (parents come before their children).</summary>
    private static bool[] Under(SkeletonDescription skeleton, int root)
    {
        var under = new bool[skeleton.Bones.Length];
        for (var b = 0; b < under.Length; b++)
            under[b] = skeleton.Bones[b].Parent is var parent and >= 0 && (parent == root || under[parent]);
        return under;
    }

    /// <summary>Each bone's rotation relative to the root from its local ones; identity for the root and the bones not under it.</summary>
    private static void Head(SkeletonDescription skeleton, bool[] under, Func<int, Quaternion> local, Quaternion[] head)
    {
        for (var b = 0; b < head.Length; b++)
            head[b] = under[b] ? Quaternion.Normalize(head[skeleton.Bones[b].Parent] * Quaternion.Normalize(local(b))) : Quaternion.Identity;
    }

    /// <summary>
    /// How much longer bone <paramref name="tb"/>'s chain is on <paramref name="t"/> than <paramref name="sb"/>'s on <paramref name="s"/>: the
    /// rest offsets of the descendants both have summed, or the bone's own offset when they share none; 1 when either is about 0, and held
    /// between <see cref="MinReach"/> and <see cref="MaxReach"/>.
    /// </summary>
    private static float Reach(SkeletonDescription s, int sb, SkeletonDescription t, int tb, Action<string>? note)
    {
        var sLengths = Descendants(s, sb);
        var tLengths = Descendants(t, tb);
        var shared = sLengths.Keys.Where(tLengths.ContainsKey).ToList();
        var from = shared.Count == 0 ? s.Bones[sb].Reference.Position.Length() : shared.Sum(name => sLengths[name]);
        var to = shared.Count == 0 ? t.Bones[tb].Reference.Position.Length() : shared.Sum(name => tLengths[name]);
        if (from < NoLength || to < NoLength)
            return 1;
        var ratio = to / from;
        if (ratio is >= MinReach and <= MaxReach)
            return ratio;
        note?.Invoke($"{t.Bones[tb].Name} moves {ratio:0.##} times as far there; held to {Math.Clamp(ratio, MinReach, MaxReach):0.##}.");
        return Math.Clamp(ratio, MinReach, MaxReach);
    }

    /// <summary>Every descendant of <paramref name="bone"/> by name, with its rest offset from its parent.</summary>
    private static Dictionary<string, float> Descendants(SkeletonDescription skeleton, int bone)
    {
        var below = new bool[skeleton.Bones.Length];
        var lengths = new Dictionary<string, float>(StringComparer.Ordinal);
        for (var b = bone + 1; b < below.Length; b++)
        {
            var parent = skeleton.Bones[b].Parent;
            if (parent != bone && (parent < 0 || !below[parent]))
                continue;
            below[b] = true;
            lengths[skeleton.Bones[b].Name] = skeleton.Bones[b].Reference.Position.Length();
        }
        return lengths;
    }

    /// <summary>A rest scale component times the source's ratio to its base; the rest one when the source's didn't change.</summary>
    private static float Scaled(float rest, float now, float was) =>
        MathF.Abs(now - was) <= SameScale || MathF.Abs(was) < SameScale ? rest : rest * now / was;

    /// <summary>The angle between two rotations, from the vector part of the turn between them, which floats keep precise for small turns.</summary>
    private static float Turn(Quaternion a, Quaternion b)
    {
        var turn = Quaternion.Conjugate(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        return 2 * MathF.Asin(MathF.Min(1, new Vector3(turn.X, turn.Y, turn.Z).Length()));
    }

    private static bool Close(MotionTransform a, MotionTransform b, float turn, float move, float scale) =>
        Turn(a.Rotation, b.Rotation) <= turn && Vector3.Distance(a.Position, b.Position) <= move && Vector3.Distance(a.Scale, b.Scale) <= scale;
}
