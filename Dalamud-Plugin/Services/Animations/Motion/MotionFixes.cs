using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A fix layer's passes over a whole clip (<see cref="MotionFixKind"/>), applied by <see cref="MotionEvaluator.Apply"/>.
/// Pure managed code: the bake and Live use it alike.
/// </summary>
internal static class MotionFixes
{
    /// <summary>Smooth jitter's threshold at full strength: a shake below it is smoothed, a move past twice it kept.</summary>
    private const float JitterDegrees = 4, JitterDistance = .01f;

    /// <summary>The low-pass over a sample and two neighbours each side, binomial, summing to 16.</summary>
    private static readonly float[] Window = [1, 4, 6, 4, 1];

    /// <summary>
    /// <paramref name="loop"/>'s timeline frames <paramref name="fade"/> and one after as local transforms by bone name:
    /// the frame the game shows as a startup ends that many frames into its cross-fade, which a match lands on, and the
    /// loop's speed there per timeline frame whatever its sample rate. Past the loop's end the frames wrap round it, as
    /// the game plays it on; a loop with no frame 1 gives frame 0 twice.
    /// </summary>
    public static MotionFix LoopPose(MotionClip loop, int fade = 0)
    {
        var length = loop.Frame(loop.Samples - 1);
        float At(int frame) => length <= 0 ? 0 : frame <= length ? frame : frame % length;
        fade = Math.Clamp(fade, 0, LoopFades.Most);
        var first = loop.Pose(At(fade));
        var second = loop.Pose(length < 1 ? Math.Max(0, length) : At(fade + 1));
        var firsts = ImmutableDictionary.CreateBuilder<string, BoneTransform>(StringComparer.Ordinal);
        var seconds = ImmutableDictionary.CreateBuilder<string, BoneTransform>(StringComparer.Ordinal);
        for (var b = 0; b < loop.Bones; b++)
        {
            var name = loop.Skeleton.Bones[b].Name;
            firsts[name] = first[b].ToBone();
            seconds[name] = second[b].ToBone();
        }
        return new MotionFix(MotionFixKind.MatchLoop, firsts.ToImmutable(), seconds.ToImmutable(), fade);
    }

    /// <summary>
    /// The frames a match blends over on a motion <paramref name="end"/> frames long: the layer's length back from the
    /// motion's last frame. Its stored frames only carry that length, so a cut or a length change can't leave the blend mid-clip.
    /// </summary>
    public static (int Start, int End) MatchSpan(MotionLayer layer, float end)
    {
        var last = (int)Math.Round(end, MidpointRounding.AwayFromZero);
        return (Math.Max(0, last - (layer.End - layer.Start)), last);
    }

    /// <summary>
    /// Match startup to loop: puts each loop bone's last sample on the loop frame the game shows then
    /// (<see cref="MotionFix.Fade"/>) through <see cref="SeamBlend"/> over <see cref="SeamBlend.ForMatch"/>'s span: the gap
    /// spread over the blend, the last Smooth seam frames carrying the loop's speed in. Gaps are read from
    /// the clip as it arrives. Loop bones the skeleton lacks or the layer's limit leaves out are skipped.
    /// </summary>
    internal static void ApplyMatch(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float end, CancellationToken token)
    {
        if (layer.Fix is not { LoopFirst: { } firsts, LoopSecond: { } seconds })
            return;
        var rotate = layer.Components.HasFlag(PoseComponents.Rotation);
        var move = layer.Components.HasFlag(PoseComponents.Position);
        var span = SeamBlend.ForMatch(layer, clip, end);
        foreach (var (name, target) in firsts)
        {
            if (!index.TryGetValue(name, out var b) || !seconds.TryGetValue(name, out var next) ||
                !layer.Bones.IsEmpty && !layer.Bones.Contains(name, StringComparer.Ordinal))
                continue;
            token.ThrowIfCancellationRequested();
            SeamBlend.Apply(clip, b, span, rotate, move, layer.Amount, (target, next));
        }
    }

    /// <summary>
    /// The frames a close loop changes on a motion <paramref name="end"/> frames long: the end side's and the start side's,
    /// an unused side empty. Its length N is the layer's, at least 1 and at most the motion's. Before puts all of it at the
    /// end, After at the start, Centered the end's ceil(N / 2) frames and the start's floor(N / 2).
    /// </summary>
    public static ((int Start, int End) End, (int Start, int End) Start) CloseSpans(MotionLayer layer, float end)
    {
        var last = Math.Max(0, (int)Math.Round(end, MidpointRounding.AwayFromZero));
        // At most the motion's length, so a motion under a frame long gets two empty sides.
        var length = Math.Min(Math.Max(1, layer.End - layer.Start), last);
        return layer.Fix?.Placement switch
        {
            JoinPlacement.Before => ((last - length, last), (0, 0)),
            JoinPlacement.After => ((last, last), (0, length)),
            _ => ((last - (length + 1) / 2, last), (0, length / 2)),
        };
    }

    /// <summary>
    /// The frames a close loop or a match smooths at the seam (its Smooth seam, <see cref="SeamBlend"/>) on a motion
    /// <paramref name="end"/> frames long: the end side's and the start side's, as <see cref="CloseSpans"/> gives the ones it
    /// changes, the seam split by <see cref="SeamBlend.Sides"/> and kept to each side. A match's start side is empty, and
    /// another layer's both sides.
    /// </summary>
    public static ((int Start, int End) End, (int Start, int End) Start) SeamSpans(MotionLayer layer, float end)
    {
        if (layer.Fix is { Kind: MotionFixKind.MatchLoop } match)
        {
            var (start, last) = MatchSpan(layer, end);
            return ((Math.Max(start, last - match.Seam), last), (0, 0));
        }
        var (endSpan, startSpan) = CloseSpans(layer, end);
        if (layer.Fix is not { Kind: MotionFixKind.CloseLoop } close)
            return ((endSpan.End, endSpan.End), (0, 0));
        var (endSeam, startSeam) = SeamBlend.Sides(close);
        return ((Math.Max(endSpan.Start, endSpan.End - endSeam), endSpan.End), (0, Math.Min(startSeam, startSpan.End)));
    }

    /// <summary>
    /// Close loop: blends a looping clip's end into its start through <see cref="SeamBlend"/> over
    /// <see cref="SeamBlend.ForClose"/>'s span (<see cref="CloseSpans"/> for the frames each side changes). The gap is read from
    /// the clip as it arrives, after a lone twist on the seam goes back between its neighbours (<see cref="Untwist"/>); at
    /// full amount the last sample is then the first.
    /// </summary>
    internal static void ApplyClose(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float end, CancellationToken token)
    {
        if (clip.Samples <= 2)
            return;
        var rotate = layer.Components.HasFlag(PoseComponents.Rotation);
        var move = layer.Components.HasFlag(PoseComponents.Position);
        var amount = layer.Amount;
        var bones = layer.Bones.IsEmpty ? [.. Enumerable.Range(0, clip.Bones)] : layer.Bones.Where(index.ContainsKey).Select(name => index[name]).ToArray();
        UntwistSeam(clip, bones, rotate, move, amount);
        var span = SeamBlend.ForClose(layer, end);
        foreach (var b in bones)
        {
            token.ThrowIfCancellationRequested();
            SeamBlend.Apply(clip, b, span, rotate, move, amount);
        }
    }

    /// <summary>
    /// A close's first pass, before any gap is read: on each of <paramref name="bones"/> a lone twist on the seam goes back
    /// between its neighbours (<see cref="Untwist"/>), <paramref name="amount"/> of the way, so the blend closes the gap the
    /// motion either side leaves, not one into the twist: a clip whose first frame alone is off, its last frame on its second.
    /// It doesn't depend on the close's length or Smooth seam. With <paramref name="nearSeam"/> only the keys near the seam
    /// are found, which gives the same result (<see cref="SeamKeys"/>).
    /// </summary>
    internal static void UntwistSeam(MotionClip clip, int[] bones, bool rotate, bool move, float amount, bool nearSeam = false)
    {
        var last = clip.Samples - 1;
        var rotations = new Quaternion[clip.Samples];
        var positions = new Vector3[clip.Samples];
        var read = new int[clip.Samples];
        var keys = new List<int>(clip.Samples);
        foreach (var b in bones)
        {
            if (nearSeam && SeamKeys(clip, b, rotations, positions, read, keys))
            {
                var nearMoved = new bool[keys.Count];
                Untwist(clip, b, keys, [.. keys.Select(i => rotations[i])], [.. keys.Select(i => positions[i])], nearMoved, rotate, move, true, true,
                    _ => Math.Clamp(amount, 0, 1));
                Rejoin(clip, b, keys, nearMoved, rotations, positions, rotate, move, 0, last);
                continue;
            }
            for (var i = 0; i < clip.Samples; i++)
                (rotations[i], positions[i]) = (Quaternion.Normalize(clip.Get(i, b).Rotation), clip.Get(i, b).Position);
            KeysOf(rotations, positions, keys);
            var moved = new bool[keys.Count];
            Untwist(clip, b, keys, [.. keys.Select(i => rotations[i])], [.. keys.Select(i => positions[i])], moved, rotate, move, true, true,
                _ => Math.Clamp(amount, 0, 1));
            Rejoin(clip, b, keys, moved, rotations, positions, rotate, move, 0, last);
        }
    }

    /// <summary>
    /// Bone <paramref name="b"/>'s keys near the seam into <paramref name="keys"/>, as <see cref="KeysOf"/> finds them over the
    /// whole track: the first <see cref="SeamKeyCount"/>, then every key from a sample that isn't halfway between its
    /// neighbours (always a key, so the keys after it don't depend on those before it) at least four times as many samples
    /// before the end. <see cref="Untwist"/> with a seam reads and moves only keys within four of it, and <see cref="Rejoin"/>
    /// only joins those it moved, so on these keys they give what they give on all of them. The samples read go into
    /// <paramref name="rotations"/> and <paramref name="positions"/> (<paramref name="read"/> marks them). False when the track
    /// is too short, or halfway samples run too far back from its end: then find them all.
    /// </summary>
    private static bool SeamKeys(MotionClip clip, int b, Quaternion[] rotations, Vector3[] positions, int[] read, List<int> keys)
    {
        var last = clip.Samples - 1;
        var stamp = b + 1;
        void Fill(int i)
        {
            if (read[i] == stamp)
                return;
            var value = clip.Get(i, b);
            (rotations[i], positions[i], read[i]) = (Quaternion.Normalize(value.Rotation), value.Position, stamp);
        }
        bool IsHalfway(int i)
        {
            Fill(i - 1);
            Fill(i);
            Fill(i + 1);
            return Halfway(rotations, positions, i);
        }
        keys.Clear();
        for (var i = 0; i < last && keys.Count < SeamKeyCount; i++)
            if (i == 0 || keys[^1] != i - 1 || !IsHalfway(i))
            {
                Fill(i);
                keys.Add(i);
            }
        if (keys.Count < SeamKeyCount)
            return false;
        var reset = last - 4 * SeamKeyCount;
        while (reset > keys[^1] + 1 && IsHalfway(reset))
            reset--;
        if (reset <= keys[^1] + 1)
            return false;
        Fill(reset);
        keys.Add(reset);
        for (var i = reset + 1; i <= last; i++)
            if (i == last || keys[^1] != i - 1 || !IsHalfway(i))
            {
                Fill(i);
                keys.Add(i);
            }
        return true;
    }

    /// <summary>How many keys <see cref="SeamKeys"/> takes from the start: more than the four a seam's twist reads.</summary>
    private const int SeamKeyCount = 6;

    /// <summary>
    /// Smooth jitter over the layer's span: each sample of <paramref name="bones"/> moves toward a short low-pass of its
    /// neighbours where the samples round it differ from theirs by little (a shake) and stays where one differs by a lot
    /// (a snap or a fast curve), through the layer's fades. The test and the share it gives are taken over neighbours,
    /// not per sample. Game clips decode at about twice their key rate, the samples between keys halfway between their
    /// neighbours: a track is smoothed on its keys and the samples between go with them (<see cref="Rejoin"/>), since
    /// keys lie farther off the low-pass than the samples between and smoothing both apart left a ripple. A lone twist
    /// goes back between its neighbours before the low-pass, whatever its size (<see cref="Untwist"/>). Bones that
    /// never move are left alone, so no track is made from rounding.
    /// </summary>
    internal static void ApplySmooth(MotionClip clip, MotionLayer layer, IReadOnlyCollection<int> bones, float loop, float end, CancellationToken token)
    {
        var rotate = layer.Components.HasFlag(PoseComponents.Rotation);
        var move = layer.Components.HasFlag(PoseComponents.Position);
        int first = -1, last = -1;
        for (var i = 0; i < clip.Samples; i++)
            if (MotionEvaluator.Inside(layer, clip.Frame(i), end))
            {
                if (first < 0) first = i;
                last = i;
            }
        if (first < 0)
            return;
        // A looping clip's last sample is its first one's moment (MotionCutter writes the first over it at a seam,
        // PinPlanting wraps by Samples - 1), so round the seam neighbours wrap by Samples - 1.
        var wraps = MotionEvaluator.Wraps(layer, loop);
        var turnLimit = layer.Amount * JitterDegrees * MathF.PI / 180;
        var moveLimit = layer.Amount * JitterDistance;
        var rotations = new Quaternion[clip.Samples];
        var positions = new Vector3[clip.Samples];
        var averages = new Vector3[clip.Samples];
        var means = new Vector3[clip.Samples];
        var turnOff = new float[clip.Samples];
        var moveOff = new float[clip.Samples];
        var turnShare = new float[clip.Samples];
        var moveShare = new float[clip.Samples];
        var keys = new List<int>(clip.Samples);
        foreach (var b in bones)
        {
            token.ThrowIfCancellationRequested();
            for (var i = 0; i < clip.Samples; i++)
            {
                var value = clip.Get(i, b);
                rotations[i] = Quaternion.Normalize(value.Rotation);
                positions[i] = value.Position;
            }
            var inverse = Quaternion.Inverse(rotations[0]);
            bool turns = false, moves = false;
            for (var i = 1; i < clip.Samples && !(turns && moves); i++)
            {
                var turn = inverse * MotionEvaluator.Align(rotations[i], rotations[0]);
                turns |= rotate && new Vector3(turn.X, turn.Y, turn.Z).LengthSquared() > 1e-10f;
                moves |= move && Vector3.DistanceSquared(positions[i], positions[0]) > 1e-12f;
            }
            if (!turns && !moves)
                continue;
            // The keys are smoothed as a track of their own (the ends always keys, so a loop still wraps by one less than
            // their count) and the samples between go with them. Lone twists go first (Untwist).
            KeysOf(rotations, positions, keys);
            var count = keys.Count;
            var keyRotations = new Quaternion[count];
            var keyPositions = new Vector3[count];
            var moved = new bool[count];
            for (var k = 0; k < count; k++)
                (keyRotations[k], keyPositions[k]) = (rotations[keys[k]], positions[keys[k]]);
            Untwist(clip, b, keys, keyRotations, keyPositions, moved, turns, moves, wraps, false,
                i => i < first || i > last ? 0 : MotionEvaluator.Fade(layer, clip.Frame(i), end));
            // Every key's low-pass and how far it lies off it, the span's neighbours included: the line the window's weights
            // fit through the neighbours at their samples, read at the key's own. On evenly spaced keys that's their weighted
            // mean. Where the gaps change (a sample on a straight stretch read as one between keys) the mean sat off the key's
            // sample by a fraction of a sample's motion, which bent a clean move at its fastest.
            for (var k = 0; k < count; k++)
            {
                var q = keyRotations[k];
                var back = Quaternion.Inverse(q);
                var at = KeyPlace(keys, k, wraps, clip.Samples);
                float weights = 0, spread = 0, square = 0;
                Vector3 average = Vector3.Zero, turnSlope = Vector3.Zero, mean = Vector3.Zero, moveSlope = Vector3.Zero;
                for (var d = -2; d <= 2; d++)
                {
                    var (rotation, position) = Neighbour(keyRotations, keyPositions, k + d, wraps);
                    var (w, t) = (Window[d + 2], KeyPlace(keys, k + d, wraps, clip.Samples) - at);
                    var turn = turns ? MotionCutter.Log(MotionEvaluator.Align(rotation, q) * back) : Vector3.Zero;
                    (weights, spread, square) = (weights + w, spread + w * t, square + w * t * t);
                    (average, turnSlope) = (average + w * turn, turnSlope + w * t * turn);
                    (mean, moveSlope) = (mean + w * position, moveSlope + w * t * position);
                }
                var fit = weights * square - spread * spread;
                (averages[k], means[k]) = fit > 1e-6f * weights * square
                    ? ((square * average - spread * turnSlope) / fit, (square * mean - spread * moveSlope) / fit)
                    : (average / weights, mean / weights);
                turnOff[k] = averages[k].Length();
                moveOff[k] = Vector3.Distance(means[k], keyPositions[k]);
            }
            // A key is a shake only if no neighbour lies far off its low-pass...
            for (var k = 0; k < count; k++)
            {
                float turnMost = 0, moveMost = 0;
                for (var d = -2; d <= 2; d++)
                {
                    var at = Near(k + d, count, wraps);
                    turnMost = MathF.Max(turnMost, turnOff[at]);
                    moveMost = MathF.Max(moveMost, moveOff[at]);
                }
                turnShare[k] = turns ? Smoothing(turnMost, turnLimit) : 0;
                moveShare[k] = moves ? Smoothing(moveMost, moveLimit) : 0;
            }
            for (var k = 0; k < count; k++)
            {
                var i = keys[k];
                var share = i < first || i > last ? 0 : MotionEvaluator.Fade(layer, clip.Frame(i), end);
                if (share <= 0)
                    continue;
                // ...and neighbours move by much the same share, so the hand-over to a kept move adds no ripple.
                float smoothTurn = 0, smoothMove = 0;
                for (var d = -2; d <= 2; d++)
                {
                    var at = Near(k + d, count, wraps);
                    smoothTurn += Window[d + 2] * turnShare[at];
                    smoothMove += Window[d + 2] * moveShare[at];
                }
                smoothTurn *= share / 16;
                smoothMove *= share / 16;
                var value = clip.Get(i, b);
                if (smoothTurn > 0)
                    value = value with { Rotation = MotionEvaluator.Slerp(value.Rotation, Quaternion.Normalize(MotionCutter.Exp(averages[k]) * keyRotations[k]), smoothTurn) };
                if (smoothMove > 0)
                    value = value with { Position = Vector3.Lerp(value.Position, means[k], smoothMove) };
                clip.Set(i, b, value);
                moved[k] |= smoothTurn > 0 || smoothMove > 0;
            }
            Rejoin(clip, b, keys, moved, rotations, positions, rotate, move, first, last);
        }
    }

    /// <summary>
    /// A track's keys into <paramref name="keys"/>: every sample but those halfway between their neighbours, which game
    /// clips decoding at twice their key rate put between keys, one at a time after a key so keys stay evenly spaced (a
    /// steady stretch, halfway throughout, keeps every other sample). The first and last samples are always keys.
    /// </summary>
    private static void KeysOf(Quaternion[] rotations, Vector3[] positions, List<int> keys)
    {
        keys.Clear();
        for (var i = 0; i < rotations.Length; i++)
            if (i == 0 || i == rotations.Length - 1 || keys[^1] != i - 1 || !Halfway(rotations, positions, i))
                keys.Add(i);
    }

    /// <summary>
    /// Carries the samples from <paramref name="first"/> to <paramref name="last"/> between keys onto the line between the
    /// keys as they are now, each keeping how far it lay off the line between them as they were (<paramref name="rotations"/>
    /// and <paramref name="positions"/>), only where a key either side <paramref name="moved"/>. A sample halfway between keys
    /// stays halfway; one a clip samples every frame that only reads as halfway, on a nearly straight stretch, keeps its
    /// curve: put on the line, it left a sawtooth.
    /// </summary>
    private static void Rejoin(MotionClip clip, int b, List<int> keys, bool[] moved, Quaternion[] rotations, Vector3[] positions,
        bool rotate, bool move, int first, int last)
    {
        for (var k = 0; k + 1 < keys.Count; k++)
        {
            if (!moved[k] && !moved[k + 1])
                continue;
            var (from, to) = (keys[k], keys[k + 1]);
            for (var i = Math.Max(from + 1, first); i < to && i <= last; i++)
            {
                var (before, after, value) = (clip.Get(from, b), clip.Get(to, b), clip.Get(i, b));
                var t = (float)(i - from) / (to - from);
                if (rotate)
                {
                    var off = Quaternion.Inverse(MotionEvaluator.Slerp(rotations[from], rotations[to], t)) * Quaternion.Normalize(value.Rotation);
                    value = value with { Rotation = Quaternion.Normalize(MotionEvaluator.Slerp(before.Rotation, after.Rotation, t) * off) };
                }
                if (move)
                    value = value with { Position = Vector3.Lerp(before.Position, after.Position, t) + value.Position - Vector3.Lerp(positions[from], positions[to], t) };
                clip.Set(i, b, value);
            }
        }
    }

    /// <summary>
    /// Key <paramref name="k"/>'s sample, counted on round a loop as <see cref="Neighbour"/> wraps; past a clip's ends, the
    /// sample of the key it mirrors through the end one, as far the other way.
    /// </summary>
    private static float KeyPlace(List<int> keys, int k, bool wraps, int samples)
    {
        var count = keys.Count;
        if (wraps)
        {
            var period = count - 1;
            var at = (k % period + period) % period;
            return keys[at] + (k - at) / period * (samples - 1);
        }
        if (k >= 0 && k < count)
            return keys[k];
        var end = k < 0 ? 0 : count - 1;
        return 2 * keys[end] - keys[Math.Clamp(2 * end - k, 0, count - 1)];
    }

    /// <summary>
    /// A hand shape over the clip: each finger bone's local rotation goes to its shape's target by the layer's weight. With
    /// Keep finger motion, the shape takes the finger's average over the layer's samples instead, and each sample keeps its
    /// turn from that average. Sides whose hand the skeleton lacks are skipped; positions, scales and other bones are left alone.
    /// </summary>
    internal static void ApplyHand(MotionClip clip, MotionLayer layer, float end, CancellationToken token)
    {
        if (layer.Fix?.Hand is not { } hand)
            return;
        foreach (var targets in Hands(clip.Skeleton, hand))
        {
            var offsets = hand.KeepMotion ? Offsets(clip, layer, targets, end, token) : [];
            for (var i = 0; i < clip.Samples; i++)
            {
                if ((i & 63) == 0)
                    token.ThrowIfCancellationRequested();
                var weight = MotionEvaluator.Weight(layer, clip.Frame(i), end);
                if (weight <= 0)
                    continue;
                foreach (var (b, target) in targets)
                {
                    var value = clip.Get(i, b);
                    var aim = offsets.TryGetValue(b, out var offset) ? Quaternion.Normalize(offset * Quaternion.Normalize(value.Rotation)) : target;
                    clip.Set(i, b, value with { Rotation = MotionEvaluator.Slerp(value.Rotation, aim, weight) });
                }
            }
        }
    }

    /// <summary>A Replace hand shape on one pose at <paramref name="weight"/>, as <see cref="ApplyHand"/> sets a sample.</summary>
    internal static void ApplyHandAt(SkeletonDescription skeleton, MotionTransform[] pose, MotionLayer layer, float weight)
    {
        if (weight <= 0 || layer.Fix?.Hand is not { KeepMotion: false } hand)
            return;
        foreach (var targets in Hands(skeleton, hand))
            foreach (var (b, target) in targets)
                pose[b] = pose[b] with { Rotation = MotionEvaluator.Slerp(pose[b].Rotation, target, weight) };
    }

    /// <summary>
    /// Reset to root over the clip: with Rotation each root bone's rotation goes to <see cref="ResetTurn"/>'s, with Offset its
    /// position goes to its rest, by the layer's weight. Samples it wouldn't change are left as they are, so a root at rest gets
    /// no track from rounding. With Rotation and Y ticked, a facing turn baked under the root then comes out of the body too
    /// (<see cref="ResetBodyFacing"/>).
    /// </summary>
    internal static void ApplyResetRoot(MotionClip clip, MotionLayer layer, float end, CancellationToken token)
    {
        var (axes, move) = ResetParts(layer);
        if (axes == MotionAxes.None && !move)
            return;
        var roots = Roots(clip.Skeleton);
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var weight = MotionEvaluator.Weight(layer, clip.Frame(i), end);
            if (weight <= 0)
                continue;
            foreach (var b in roots)
                if (Reset(clip.Get(i, b), clip.Skeleton.Bones[b].Reference, axes, move, weight) is { } reset)
                    clip.Set(i, b, reset);
        }
        if (axes.HasFlag(MotionAxes.Y))
            ResetBodyFacing(clip, layer, end, token);
    }

    /// <summary>What a root reset takes out: the axes of the turn (none without Rotation) and whether the offset (Position).</summary>
    private static (MotionAxes Axes, bool Move) ResetParts(MotionLayer layer) =>
        layer.Fix is not { } fix ? (MotionAxes.None, false)
        : (layer.Components.HasFlag(PoseComponents.Rotation) ? fix.Axes : MotionAxes.None, layer.Components.HasFlag(PoseComponents.Position));

    // The bones whose turn about Y from their rest, in character space, is where the body faces.
    private static readonly string[] FacingBones = ["j_kosi", "j_sebo_a"];

    /// <summary>
    /// Takes a facing turn out of the body bone (n_hara), for poses saved with the turn under an unanimated root: the
    /// hips' and lower spine's turn about Y from their rest in character space, averaged over the layer's samples, is
    /// turned back on the body bone by the layer's weight, its spot with it, so the motion's own sway stays. A skeleton
    /// without those bones, or a body already facing forward, is left as it is. One pose can't measure it, so Live's
    /// Bones window (<see cref="ApplyResetRootAt"/>) leaves it to the bake.
    /// </summary>
    private static void ResetBodyFacing(MotionClip clip, MotionLayer layer, float end, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        if (!index.TryGetValue(MotionHold.Body, out var body))
            return;
        int[] facers = [.. FacingBones.Where(index.ContainsKey).Select(name => index[name]).Where(b => skeleton.Bones[b].Parent == body)];
        if (facers.Length == 0)
            return;
        var restBody = RestModel(skeleton, body);
        var parent = skeleton.Bones[body].Parent;
        var sum = Vector4.Zero;
        Quaternion? first = null;
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            if (!MotionEvaluator.Inside(layer, clip.Frame(i), end))
                continue;
            var model = Model(clip, i, body);
            foreach (var b in facers)
            {
                var rest = restBody * skeleton.Bones[b].Reference.Rotation;
                var turn = Twist(Quaternion.Normalize(model * clip.Get(i, b).Rotation * Quaternion.Inverse(rest)), Vector3.UnitY);
                first ??= turn;
                turn = MotionEvaluator.Align(turn, first.Value);
                sum += new Vector4(turn.X, turn.Y, turn.Z, turn.W);
            }
        }
        if (sum.LengthSquared() < 1e-12f)
            return;
        var back = Quaternion.Inverse(Quaternion.Normalize(new Quaternion(sum.X, sum.Y, sum.Z, sum.W)));
        if (new Vector3(back.X, back.Y, back.Z).LengthSquared() <= 1e-10f)
            return;
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var weight = MotionEvaluator.Weight(layer, clip.Frame(i), end);
            if (weight <= 0)
                continue;
            // The turn is about the character's up; in the parent's space it turns with the parent.
            var above = parent >= 0 ? Model(clip, i, parent) : Quaternion.Identity;
            var local = Quaternion.Normalize(Quaternion.Inverse(above) * MotionEvaluator.Slerp(Quaternion.Identity, back, weight) * above);
            var value = clip.Get(i, body);
            clip.Set(i, body, value with
            {
                Rotation = Quaternion.Normalize(local * value.Rotation),
                Position = Vector3.Transform(value.Position, local),
            });
        }
    }

    /// <summary>Bone <paramref name="b"/>'s rotation in character space at sample <paramref name="i"/>.</summary>
    private static Quaternion Model(MotionClip clip, int i, int b)
    {
        var model = Quaternion.Identity;
        for (var at = b; at >= 0; at = clip.Skeleton.Bones[at].Parent)
            model = Quaternion.Normalize(clip.Get(i, at).Rotation) * model;
        return Quaternion.Normalize(model);
    }

    private static Quaternion RestModel(SkeletonDescription skeleton, int b)
    {
        var model = Quaternion.Identity;
        for (var at = b; at >= 0; at = skeleton.Bones[at].Parent)
            model = Quaternion.Normalize(skeleton.Bones[at].Reference.Rotation) * model;
        return Quaternion.Normalize(model);
    }

    /// <summary>A root reset on one pose at <paramref name="weight"/>, as <see cref="ApplyResetRoot"/> sets a sample; the body's facing needs the clip.</summary>
    internal static void ApplyResetRootAt(SkeletonDescription skeleton, MotionTransform[] pose, MotionLayer layer, float weight)
    {
        var (axes, move) = ResetParts(layer);
        if (weight <= 0 || axes == MotionAxes.None && !move)
            return;
        foreach (var b in Roots(skeleton))
            if (Reset(pose[b], skeleton.Bones[b].Reference, axes, move, weight) is { } reset)
                pose[b] = reset;
    }

    /// <summary>
    /// <paramref name="value"/> with its turn on <paramref name="axes"/> and, when <paramref name="move"/>, its offset taken back
    /// toward <paramref name="rest"/> by <paramref name="weight"/>; null when that changes nothing.
    /// </summary>
    private static MotionTransform? Reset(MotionTransform value, BoneTransform rest, MotionAxes axes, bool move, float weight)
    {
        var reset = value;
        if (axes != MotionAxes.None && Reset(value.Rotation, rest.Rotation, axes, weight) is { } turned)
            reset = reset with { Rotation = turned };
        if (move && Vector3.DistanceSquared(value.Position, rest.Position) > 1e-12f)
            reset = reset with { Position = Vector3.Lerp(value.Position, rest.Position, weight) };
        return reset == value ? null : reset;
    }

    /// <summary><paramref name="rotation"/> turned toward its <see cref="ResetTurn"/> by <paramref name="weight"/>; null when that changes nothing.</summary>
    private static Quaternion? Reset(Quaternion rotation, Quaternion rest, MotionAxes axes, float weight)
    {
        rotation = Quaternion.Normalize(rotation);
        var aim = MotionEvaluator.Align(ResetTurn(rotation, rest, axes), rotation);
        var off = Quaternion.Inverse(rotation) * aim;
        return new Vector3(off.X, off.Y, off.Z).LengthSquared() <= 1e-10f ? null : MotionEvaluator.Slerp(rotation, aim, weight);
    }

    private static int[] Roots(SkeletonDescription skeleton) =>
        [.. Enumerable.Range(0, skeleton.Bones.Length).Where(b => skeleton.Bones[b].Parent < 0)];

    /// <summary>
    /// <paramref name="rotation"/> with its turn from <paramref name="rest"/> taken out on <paramref name="axes"/>, by swing and
    /// twist, so no axis order matters: all three give the rest; two keep only the twist about the third (X and Z keep the facing);
    /// one takes out the twist about it (Y alone keeps the tilt).
    /// </summary>
    internal static Quaternion ResetTurn(Quaternion rotation, Quaternion rest, MotionAxes axes)
    {
        rest = Quaternion.Normalize(rest);
        var turn = Quaternion.Inverse(rest) * Quaternion.Normalize(rotation);
        var picked = BitOperations.PopCount((uint)(axes & MotionAxes.All));
        if (picked == 0)
            return Quaternion.Normalize(rotation);
        if (picked == 3)
            return rest;
        var twist = Twist(turn, Axis(picked == 1 ? axes : MotionAxes.All & ~axes));
        return Quaternion.Normalize(rest * (picked == 1 ? turn * Quaternion.Inverse(twist) : twist));
    }

    private static Vector3 Axis(MotionAxes axis) => axis switch
    {
        MotionAxes.X => Vector3.UnitX,
        MotionAxes.Y => Vector3.UnitY,
        _ => Vector3.UnitZ,
    };

    /// <summary>The part of <paramref name="q"/> that turns about <paramref name="axis"/>; none when q only swings the axis half round.</summary>
    internal static Quaternion Twist(Quaternion q, Vector3 axis)
    {
        var along = Vector3.Dot(new Vector3(q.X, q.Y, q.Z), axis) * axis;
        var twist = new Quaternion(along, q.W);
        return twist.LengthSquared() < 1e-12f ? Quaternion.Identity : Quaternion.Normalize(twist);
    }

    /// <summary>Each side's finger targets on <paramref name="skeleton"/>, left first; a side without a usable hand gives none.</summary>
    private static IEnumerable<Dictionary<int, Quaternion>> Hands(SkeletonDescription skeleton, MotionHand hand) =>
        Rigs(skeleton, hand).Select(rig => HandShapes.Targets(skeleton, rig, hand, rig.HasTips && hand.Tips));

    /// <summary>The hands <paramref name="hand"/> shapes on <paramref name="skeleton"/>, left first; a side without a usable one is left out.</summary>
    internal static IEnumerable<HandRig> Rigs(SkeletonDescription skeleton, MotionHand hand)
    {
        MotionSide[] sides = hand.Side switch
        {
            MotionHandSide.Both => [MotionSide.Left, MotionSide.Right],
            MotionHandSide.Left => [MotionSide.Left],
            _ => [MotionSide.Right],
        };
        foreach (var side in sides)
            if (HandRig.For(skeleton, side) is { } rig)
                yield return rig;
    }

    /// <summary>
    /// Keep finger motion's change per bone: the one that carries the bone's average over the layer's samples (as an
    /// amplitude's pivot) onto its target. A bone that holds still has none, so it takes its target exactly, as Replace does.
    /// </summary>
    private static Dictionary<int, Quaternion> Offsets(MotionClip clip, MotionLayer layer, Dictionary<int, Quaternion> targets, float end, CancellationToken token)
    {
        var offsets = new Dictionary<int, Quaternion>();
        int first = -1, last = -1;
        for (var i = 0; i < clip.Samples; i++)
            if (MotionEvaluator.Inside(layer, clip.Frame(i), end))
            {
                if (first < 0) first = i;
                last = i;
            }
        if (first < 0)
            return offsets;
        foreach (var (b, target) in targets)
        {
            token.ThrowIfCancellationRequested();
            var reference = Quaternion.Normalize(clip.Get(first, b).Rotation);
            var sum = Vector4.Zero;
            for (var i = first; i <= last; i++)
            {
                var q = MotionEvaluator.Align(Quaternion.Normalize(clip.Get(i, b).Rotation), reference);
                sum += new Vector4(q.X, q.Y, q.Z, q.W);
            }
            var pivot = sum.LengthSquared() < 1e-12f ? reference : Quaternion.Normalize(new Quaternion(sum.X, sum.Y, sum.Z, sum.W));
            var inverse = Quaternion.Inverse(pivot);
            var turns = false;
            for (var i = first; i <= last && !turns; i++)
            {
                var turn = inverse * MotionEvaluator.Align(Quaternion.Normalize(clip.Get(i, b).Rotation), pivot);
                turns = new Vector3(turn.X, turn.Y, turn.Z).LengthSquared() > 1e-10f;
            }
            if (turns)
                offsets[b] = Quaternion.Normalize(target * inverse);
        }
        return offsets;
    }

    /// <summary>
    /// Smooth jitter's twist pass, before the low-pass: a run of up to <see cref="TwistKeys"/> keys that leaves the motion
    /// either side and comes straight back goes onto the line between the keys round it, through the layer's fades. The
    /// low-pass alone spread a lone twist over its window, and kept one past twice its limit as a move. A run is a twist
    /// when it lies farther off that line than the keys round it lie apart, and than the motion either side carried on
    /// would put it: a sudden start, stop or fast swing doesn't come back, a shake is the low-pass's. Turns and moves are
    /// tested apart. On a loop the run may be the first key, whose neighbour back is the key before the last; with
    /// <paramref name="seam"/> only runs holding it are. Each repaired sample goes <paramref name="share"/> of the way.
    /// </summary>
    private static void Untwist(MotionClip clip, int b, List<int> keys, Quaternion[] keyRotations, Vector3[] keyPositions,
        bool[] moved, bool turns, bool moves, bool wraps, bool seam, Func<int, float> share)
    {
        var count = keys.Count;
        var period = count - 1;
        // A key's sample, counted on round a loop.
        float Place(int k) => KeyPlace(keys, k, wraps, clip.Samples);
        // Each run key's place on the line between the keys round the run.
        var lines = new (Quaternion Rotation, Vector3 Position)[TwistKeys];
        for (var run = 1; run <= TwistKeys; run++)
        {
            // The run's keys k to k + run - 1, the keys round it a and z, and one more beyond each.
            for (var k = wraps ? 0 : 2; wraps ? k < period : k + run + 1 < count; k++)
            {
                if (wraps && period < run + 4)
                    break;
                if (seam && k != 0 && k + run <= period)
                    continue;
                var (a, z) = (k - 1, k + run);
                var (ta, tz, tb, ty) = (Place(a), Place(z), Place(a - 1), Place(z + 1));
                var (ra, pa) = Neighbour(keyRotations, keyPositions, a, wraps);
                var (rz, pz) = Neighbour(keyRotations, keyPositions, z, wraps);
                var (rb, pb) = Neighbour(keyRotations, keyPositions, a - 1, wraps);
                var (ry, py) = Neighbour(keyRotations, keyPositions, z + 1, wraps);
                rz = MotionEvaluator.Align(rz, ra);
                bool twists = turns, shifts = moves;
                var (turnApart, moveApart) = (twists ? Degrees(ra, rz) : 0, shifts ? Vector3.Distance(pa, pz) : 0);
                // The cheapest tests first, and none once the run can't be a twist or a shift: nearly every run lies near its line.
                for (var j = 0; j < run && (twists || shifts); j++)
                {
                    var at = wraps ? Near(k + j, count, true) : k + j;
                    var t = Place(k + j);
                    var s = (t - ta) / (tz - ta);
                    if (twists)
                    {
                        var line = lines[j].Rotation = MotionEvaluator.Slerp(ra, rz, s);
                        var off = Degrees(keyRotations[at], line);
                        twists = off > TwistDegrees && off > TwistRatio * turnApart &&
                                 off > TwistRatio * Degrees(TurnedOn(ra, rb, ta - tb, t - ta), line) &&
                                 off > TwistRatio * Degrees(TurnedOn(rz, ry, tz - ty, t - tz), line);
                    }
                    if (shifts)
                    {
                        var line = lines[j].Position = Vector3.Lerp(pa, pz, s);
                        var off = Vector3.Distance(keyPositions[at], line);
                        shifts = off > TwistDistance && off > TwistRatio * moveApart &&
                                 off > TwistRatio * Vector3.Distance(MovedOn(pa, pb, ta - tb, t - ta), line) &&
                                 off > TwistRatio * Vector3.Distance(MovedOn(pz, py, tz - ty, t - tz), line);
                    }
                }
                if (!twists && !shifts)
                    continue;
                for (var j = 0; j < run; j++)
                {
                    var at = wraps ? Near(k + j, count, true) : k + j;
                    var i = keys[at];
                    var weight = share(i);
                    if (weight <= 0)
                        continue;
                    var value = clip.Get(i, b);
                    if (twists)
                        value = value with { Rotation = MotionEvaluator.Slerp(value.Rotation, lines[j].Rotation, weight) };
                    if (shifts)
                        value = value with { Position = Vector3.Lerp(value.Position, lines[j].Position, weight) };
                    clip.Set(i, b, value);
                    (keyRotations[at], keyPositions[at], moved[at]) = (Quaternion.Normalize(value.Rotation), value.Position, true);
                }
            }
        }
    }

    // A twist is at most two keys long (four samples at the game's decode rate), at least a quarter degree or half a
    // millimetre off, and twice as far off as the keys round it lie apart or the motion either side carried on would put it.
    private const int TwistKeys = 2;
    private const float TwistDegrees = .25f, TwistDistance = 5e-4f, TwistRatio = 2;

    /// <summary>
    /// Where the turn from <paramref name="before"/> to <paramref name="key"/> over <paramref name="gap"/> samples goes
    /// <paramref name="on"/> samples past the key at the same speed.
    /// </summary>
    private static Quaternion TurnedOn(Quaternion key, Quaternion before, float gap, float on) =>
        MotionCutter.Exp(MotionCutter.Log(MotionEvaluator.Align(key, before) * Quaternion.Inverse(before)) / gap * on) * key;

    /// <summary><see cref="TurnedOn"/> for a place.</summary>
    private static Vector3 MovedOn(Vector3 key, Vector3 before, float gap, float on) => key + (key - before) * on / gap;

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    /// <summary>Whether sample <paramref name="i"/> lies halfway between its neighbours in turn and place, as a sample between keys does.</summary>
    private static bool Halfway(Quaternion[] rotations, Vector3[] positions, int i)
    {
        if (Vector3.DistanceSquared((positions[i - 1] + positions[i + 1]) / 2, positions[i]) > HalfwayDistance * HalfwayDistance)
            return false;
        // The neighbours' sum points where their slerp at one half does, to within rounding: only a dot that close to the
        // line needs the slerp itself, so the answer is the slerp's.
        var sum = rotations[i - 1] + MotionEvaluator.Align(rotations[i + 1], rotations[i - 1]);
        if (sum.LengthSquared() > 1e-6f)
        {
            var near = MathF.Abs(Quaternion.Dot(Quaternion.Normalize(sum), rotations[i]));
            if (near >= HalfwayDot + HalfwayMargin)
                return true;
            if (near <= HalfwayDot - HalfwayMargin)
                return false;
        }
        var halfway = MotionEvaluator.Slerp(rotations[i - 1], rotations[i + 1], .5f);
        return MathF.Abs(Quaternion.Dot(Quaternion.Normalize(halfway), rotations[i])) >= HalfwayDot;
    }

    // How near halfway a sample between keys sits: within about a sixth of a degree (as near as a float dot tells), a hundredth of a millimetre.
    private const float HalfwayDot = .999999f, HalfwayDistance = 1e-5f;

    // How far the sum's dot may lie from the slerp's: a few times their rounding, which near a dot of 1 is a few 1e-7.
    private const float HalfwayMargin = 5e-7f;

    /// <summary>Sample <paramref name="at"/>'s index, round a loop as <see cref="Neighbour"/> wraps, else held at the clip's ends.</summary>
    private static int Near(int at, int samples, bool wraps)
    {
        if (wraps)
        {
            var period = samples - 1;
            return (at % period + period) % period;
        }
        return Math.Clamp(at, 0, samples - 1);
    }

    /// <summary>How far a sample <paramref name="residual"/> off its low-pass moves to it: fully below <paramref name="limit"/>, not at all past twice it.</summary>
    private static float Smoothing(float residual, float limit) =>
        limit > 0 ? 1 - AnimationPoseRules.SmoothStep(Math.Clamp((residual - limit) / limit, 0, 1)) : 0;

    /// <summary>
    /// Sample <paramref name="at"/>, round a loop; past a clip's ends, the sample as far in mirrored through the end one
    /// (its turn from the end undone, its move reversed), so steady motion there reads as steady and isn't pulled in.
    /// </summary>
    private static (Quaternion Rotation, Vector3 Position) Neighbour(Quaternion[] rotations, Vector3[] positions, int at, bool wraps)
    {
        var samples = rotations.Length;
        if (wraps)
        {
            var period = samples - 1;
            at = (at % period + period) % period;
        }
        if (at >= 0 && at < samples)
            return (rotations[at], positions[at]);
        var end = at < 0 ? 0 : samples - 1;
        var mirror = Math.Clamp(2 * end - at, 0, samples - 1);
        var turn = MotionEvaluator.Align(rotations[mirror], rotations[end]) * Quaternion.Inverse(rotations[end]);
        return (MotionCutter.Exp(-MotionCutter.Log(turn)) * rotations[end], 2 * positions[end] - positions[mirror]);
    }
}
