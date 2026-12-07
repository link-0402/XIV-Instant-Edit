using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>How a loop runs from its end into its start: cleanly, with a pose gap, or slowing to a stop or jumping in speed.</summary>
internal enum SeamState : byte { Clean, Pops, Stalls }

/// <summary>
/// The jump where one frame runs into another, such as across a cut or a loop's seam: the mean and
/// worst bone angle between the two poses in degrees, the mean bone speed into the first and out
/// of the second, in degrees per frame, and the bone that moves farthest between them, in meters.
/// </summary>
internal sealed record JoinGap(float MeanAngle, float WorstAngle, string WorstBone, float SpeedIn, float SpeedOut, float WorstMove = 0, string WorstMoveBone = "");

/// <summary>
/// A loop's seam: its gap, the clip's typical speed (the median per-frame mean bone speed), the frame
/// a hold of the start's pose begins at when the loop ends standing still on it, and its state.
/// </summary>
internal sealed record SeamReport(JoinGap Gap, float TypicalSpeed, int? StallFrom, SeamState State);

/// <summary>
/// Measures a loop's seam on a decoded clip. Means are over the clip's own tracks (every bone when it
/// has none recorded), angles in degrees, moves in meters, at whole timeline frames.
/// </summary>
internal static class LoopSeam
{
    /// <summary>A speed jump at the seam over this share of the typical speed counts as a stall.</summary>
    public const float JumpShare = .5f;

    /// <summary>
    /// An end holds the start's pose while every bone stays this close to it, in degrees: tight enough
    /// that a motion only slowing into the pose, as most loops end, doesn't count.
    /// </summary>
    public const float HoldDegrees = .25f;

    /// <summary>The shortest hold that stalls, in frames.</summary>
    public const int HoldFrames = 3;

    /// <summary>A mean pose gap of this many degrees or more pops.</summary>
    public const float PopDegrees = 1f;

    /// <summary>One bone's gap of this many degrees or more pops too, though the mean over every track stays low: one arm a layer turns.</summary>
    public const float WorstPopDegrees = 10f;

    /// <summary>One bone moving this far across the gap pops, in meters, however fast it moves elsewhere.</summary>
    public const float WorstPopMove = .02f;

    /// <summary>
    /// A bone also pops when its gap is at least this many times the most it moves in a frame (its 90th percentile step,
    /// see <see cref="BoneSteps"/>) and at least <see cref="BonePopDegrees"/> or <see cref="BonePopMove"/>: an idle's hips
    /// drifting 12 mm over a loop that otherwise moves them a fraction of a millimetre a frame.
    /// </summary>
    public const float BonePopShare = 8f;

    /// <summary>The smallest gaps the per-bone test counts, in degrees and meters: smaller ones don't show.</summary>
    public const float BonePopDegrees = 1.5f, BonePopMove = .003f;

    /// <summary>Whether a pose gap pops: its mean or its worst bone is at the line or over it.</summary>
    public static bool Pops(JoinGap gap) => gap.MeanAngle >= PopDegrees || gap.WorstAngle >= WorstPopDegrees || gap.WorstMove >= WorstPopMove;

    /// <summary>
    /// A loop whose typical speed is under this many degrees per frame barely moves, as idles and poses
    /// do: its seam can pop but never stalls, since a change of speed that small doesn't show.
    /// </summary>
    public const float MinSpeed = .3f;

    /// <summary>For each frame f from 0 to the clip's last but one, the mean bone angle from frame f to f + 1.</summary>
    public static float[] Speeds(MotionClip clip)
    {
        var bones = Tracked(clip);
        var frames = Frames(clip);
        var speeds = new float[frames];
        var previous = Rotations(clip, 0, bones);
        for (var f = 0; f < frames; f++)
        {
            var next = Rotations(clip, f + 1, bones);
            speeds[f] = Mean(previous, next);
            previous = next;
        }
        return speeds;
    }

    /// <summary>The jump from frame <paramref name="left"/> into frame <paramref name="right"/>.</summary>
    public static JoinGap Gap(MotionClip clip, int left, int right)
    {
        var bones = Tracked(clip);
        var a = Rotations(clip, left, bones);
        var b = Rotations(clip, right, bones);
        var pa = Positions(clip, left, bones);
        var pb = Positions(clip, right, bones);
        float worst = 0, worstMove = 0;
        string worstBone = string.Empty, worstMoveBone = string.Empty;
        for (var i = 0; i < bones.Length; i++)
        {
            if (Angle(a[i], b[i]) is var angle && angle > worst)
                (worst, worstBone) = (angle, clip.Skeleton.Bones[bones[i]].Name);
            if (Vector3.Distance(pa[i], pb[i]) is var move && move > worstMove)
                (worstMove, worstMoveBone) = (move, clip.Skeleton.Bones[bones[i]].Name);
        }
        var speedIn = Mean(Rotations(clip, Math.Max(0, left - 1), bones), a);
        var speedOut = Mean(b, Rotations(clip, Math.Min(Frames(clip), right + 1), bones));
        return new JoinGap(Mean(a, b), worst, worstBone, speedIn, speedOut, worstMove, worstMoveBone);
    }

    /// <summary>The seam of a loop playing frames <paramref name="from"/> to <paramref name="to"/>, its end running back into its start.</summary>
    public static SeamReport Analyze(MotionClip clip, int from, int to)
    {
        var frames = Frames(clip);
        to = Math.Clamp(to, 1, frames);
        from = Math.Clamp(from, 0, to - 1);
        var speeds = Speeds(clip);
        var span = speeds.AsSpan(from, to - from).ToArray();
        Array.Sort(span);
        var typical = span.Length % 2 == 1 ? span[span.Length / 2] : (span[span.Length / 2 - 1] + span[span.Length / 2]) / 2;
        var gap = Gap(clip, to, from);

        // Walk back from the end while every bone stays on the start's pose: those frames hold still on
        // it. A motion slowing into the pose leaves it too soon to count, and is left to the ease.
        var bones = Tracked(clip);
        var start = Rotations(clip, from, bones);
        var f = to + 1;
        while (f - 1 > from && Worst(Rotations(clip, f - 1, bones), start) <= HoldDegrees)
            f--;
        var moves = typical >= MinSpeed;
        int? stall = moves && f <= to - HoldFrames ? f : null;
        SeamState state;
        if (stall != null || moves && Math.Abs(gap.SpeedOut - gap.SpeedIn) > JumpShare * typical)
            state = SeamState.Stalls;
        else if (Pops(gap))
            state = SeamState.Pops;
        else
        {
            // The per-bone tests share each bone's steps.
            var steps = BoneSteps(clip, from, to, bones);
            state = BonePops(clip, from, to, bones, steps) || Snaps(clip, from, to, bones, steps) ? SeamState.Pops : SeamState.Clean;
        }
        return new SeamReport(gap, typical, stall, state);
    }

    /// <summary>A bone snaps at the seam when its speed changes there at least this many times as sharply as anywhere else in the loop...</summary>
    public const float SnapShare = 2f;

    /// <summary>...and by at least this much from one frame to the next, in degrees or metres a frame: smaller changes don't show.</summary>
    public const float SnapDegrees = 1f, SnapMove = .002f;

    /// <summary>
    /// The least a bone's own sharpest change counts as, in degrees and metres a frame, so a bone that barely moves has a ratio;
    /// also the least one-frame turn or move that counts as the bone moving at all (<see cref="Snaps(MotionClip, int, int, int[])"/>).
    /// </summary>
    public const float OwnChangeDegrees = .1f, OwnChangeMove = 2e-4f;

    /// <summary>
    /// A one-frame turn at least this large is a flip (a helper bone turned round and back), not a snap, and so is the shift
    /// the bone makes on those frames: the gap checks see real pops.
    /// </summary>
    public const float FlipDegrees = 90f;

    /// <summary>The shortest loop whose seam can snap, in frames: a shorter one has too few frames to compare with.</summary>
    private const int SnapFrames = 12;

    /// <summary>
    /// A bone's change of speed (turn or move, as a vector, per frame) at frame <paramref name="f"/> of the loop
    /// <paramref name="from"/> to <paramref name="to"/>, wrapping at the seam, against its sharpest change over the rest of the
    /// loop (the 3 frames either side of the seam left out, floored at <see cref="OwnChangeDegrees"/> / <see cref="OwnChangeMove"/>):
    /// the change itself and that ratio. A change beside a flip (<see cref="FlipDegrees"/>), turn or move, counts as none, there
    /// and in the sharpest change. <see cref="Snaps(MotionClip, int, int, int[])"/> and <see cref="CloseSeam"/> both read the seam through this.
    /// </summary>
    internal static (float Turn, float TurnRatio, float Move, float MoveRatio) SpeedChange(MotionClip clip, int from, int to, int bone, int f)
    {
        var (turns, moves, ownTurn, ownMove, _) = Changes(clip, from, to, [bone])[0];
        var at = Wrap(f - from, to - from);
        return (turns[at], turns[at] / ownTurn, moves[at], moves[at] / ownMove);
    }

    /// <summary>
    /// Whether any of <paramref name="bones"/> snaps at the seam of frames <paramref name="from"/> to <paramref name="to"/>: at the
    /// frame into the seam or one of the two frames out of it, a <see cref="SpeedChange"/> whose ratio is at least
    /// <see cref="SnapShare"/> and whose size is at least <see cref="SnapDegrees"/> (or <see cref="SnapMove"/>) and at least the
    /// bone's own 90th-percentile step (<see cref="BoneSteps"/>): its speed changes in one frame by as much as it usually moves in
    /// a fast one. That last line keeps a brisk ease on a fast bone from reading as a snap. Loops shorter than
    /// <see cref="SnapFrames"/> never snap.
    /// A bone that moves nowhere else in the loop doesn't snap: the gap checks see a still bone whose last frame differs from its first.
    /// It moves when one of its one-frame turns or moves outside the 3 frames either side of the seam reaches
    /// <see cref="OwnChangeDegrees"/> or <see cref="OwnChangeMove"/>.
    /// </summary>
    internal static bool Snaps(MotionClip clip, int from, int to, int[] bones) => Snaps(clip, from, to, bones, null);

    /// <summary><see cref="Snaps(MotionClip, int, int, int[])"/>, with every one of <paramref name="bones"/>' steps already read, or null.</summary>
    private static bool Snaps(MotionClip clip, int from, int to, int[] bones, (float TurnMedian, float TurnHigh, float MoveMedian, float MoveHigh)[]? allSteps)
    {
        var length = to - from;
        if (length < SnapFrames)
            return false;
        // Only a bone whose speed changes by SnapDegrees or SnapMove at the seam can snap: those are found from the frames
        // round the seam, and only they are read over the whole loop.
        var picked = Near(clip, from, to, bones);
        if (picked.Length == 0)
            return false;
        int[] near = [.. picked.Select(at => bones[at])];
        (float TurnMedian, float TurnHigh, float MoveMedian, float MoveHigh)[] steps = allSteps != null ? [.. picked.Select(at => allSteps[at])] : BoneSteps(clip, from, to, near);
        var changes = Changes(clip, from, to, near);
        for (var i = 0; i < near.Length; i++)
        {
            var (turns, moves, ownTurn, ownMove, elsewhere) = changes[i];
            if (!elsewhere)
                continue;
            foreach (var at in (ReadOnlySpan<int>)[length - 1, 0, 1])
            {
                if (turns[at] >= SnapShare * ownTurn && turns[at] >= SnapDegrees && turns[at] >= steps[i].TurnHigh)
                    return true;
                if (moves[at] >= SnapShare * ownMove && moves[at] >= SnapMove && moves[at] >= steps[i].MoveHigh)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Where in <paramref name="bones"/> the bones are whose speed changes by at least <see cref="SnapDegrees"/> or
    /// <see cref="SnapMove"/> at the frame into the seam of frames <paramref name="from"/> to <paramref name="to"/> or one of the
    /// two frames out of it, read from the two frames either side of the seam as <see cref="Changes"/> reads them.
    /// </summary>
    private static int[] Near(MotionClip clip, int from, int to, int[] bones)
    {
        var (a, b, c) = (Rotations(clip, to - 2, bones), Rotations(clip, to - 1, bones), Rotations(clip, to, bones));
        var (d, e, g) = (Rotations(clip, from, bones), Rotations(clip, from + 1, bones), Rotations(clip, from + 2, bones));
        var (pa, pb, pc) = (Positions(clip, to - 2, bones), Positions(clip, to - 1, bones), Positions(clip, to, bones));
        var (pd, pe, pg) = (Positions(clip, from, bones), Positions(clip, from + 1, bones), Positions(clip, from + 2, bones));
        var near = new List<int>();
        for (var i = 0; i < bones.Length; i++)
        {
            var (into, last, first, second) = (Spin(a[i], b[i]), Spin(b[i], c[i]), Spin(d[i], e[i]), Spin(e[i], g[i]));
            var (stepInto, stepLast, stepFirst, stepSecond) = (pb[i] - pa[i], pc[i] - pb[i], pe[i] - pd[i], pg[i] - pe[i]);
            foreach (var (turn, move) in (ReadOnlySpan<(float, float)>)[Change(last, into, stepLast, stepInto), Change(first, last, stepFirst, stepLast),
                         Change(second, first, stepSecond, stepFirst)])
                if (turn >= SnapDegrees || move >= SnapMove)
                {
                    near.Add(i);
                    break;
                }
        }
        return [.. near];
    }

    /// <summary>
    /// How much a bone's speed changes from one frame's turn and move (<paramref name="spinBefore"/>, <paramref name="stepBefore"/>)
    /// to the next's, in degrees and metres a frame; none, turn or move, when either one-frame turn is a flip
    /// (<see cref="FlipDegrees"/>): the shift a flip carries is part of it.
    /// </summary>
    private static (float Turn, float Move) Change(Vector3 spin, Vector3 spinBefore, Vector3 step, Vector3 stepBefore) =>
        spin.Length() >= FlipDegrees || spinBefore.Length() >= FlipDegrees ? (0, 0) : ((spin - spinBefore).Length(), (step - stepBefore).Length());

    /// <summary>The turn from <paramref name="from"/> to <paramref name="to"/>, the short way, as a turn vector in degrees.</summary>
    private static Vector3 Spin(Quaternion from, Quaternion to)
    {
        var q0 = Quaternion.Normalize(from);
        return MotionCutter.Log(MotionEvaluator.Align(Quaternion.Normalize(to), q0) * Quaternion.Inverse(q0)) * (180 / MathF.PI);
    }

    /// <summary>
    /// Each of <paramref name="bones"/>' change of speed at each frame of the loop <paramref name="from"/> to <paramref name="to"/>
    /// (index 0 at <paramref name="from"/>, the speed into it the one from the loop's last frame), its sharpest elsewhere,
    /// floored, and whether it moves elsewhere: a one-frame turn or move of at least <see cref="OwnChangeDegrees"/> or
    /// <see cref="OwnChangeMove"/> between frames outside the 3 either side of the seam. Each frame is read once for every bone.
    /// </summary>
    private static (float[] Turns, float[] Moves, float OwnTurn, float OwnMove, bool Elsewhere)[] Changes(MotionClip clip, int from, int to, int[] bones)
    {
        var length = Math.Max(1, to - from);
        var turns = new float[bones.Length][];
        var moves = new float[bones.Length][];
        var elsewhere = new bool[bones.Length];
        // Each bone's speed from the frame before to this one, as a turn vector in degrees and a move; the first frame's
        // is kept for the change into it from the last.
        var (spins, steps, firstSpins, firstSteps) = (new Vector3[bones.Length], new Vector3[bones.Length], new Vector3[bones.Length], new Vector3[bones.Length]);
        for (var i = 0; i < bones.Length; i++)
            (turns[i], moves[i]) = (new float[length], new float[length]);
        var (rotations, positions, next, nextPositions) = (new Quaternion[bones.Length], new Vector3[bones.Length], new Quaternion[bones.Length], new Vector3[bones.Length]);
        ReadFrame(clip, from, bones, rotations, positions);
        for (var k = 0; k < length; k++)
        {
            ReadFrame(clip, from + k + 1, bones, next, nextPositions);
            for (var i = 0; i < bones.Length; i++)
            {
                var spin = Spin(rotations[i], next[i]);
                var step = nextPositions[i] - positions[i];
                if (k == 0)
                    (firstSpins[i], firstSteps[i]) = (spin, step);
                else
                    (turns[i][k], moves[i][k]) = Change(spin, spins[i], step, steps[i]);
                if (k > 3 && k < length - 4 && (spin.Length() >= OwnChangeDegrees || step.Length() >= OwnChangeMove))
                    elsewhere[i] = true;
                (spins[i], steps[i]) = (spin, step);
            }
            (rotations, positions, next, nextPositions) = (next, nextPositions, rotations, positions);
        }
        var result = new (float[], float[], float, float, bool)[bones.Length];
        for (var i = 0; i < bones.Length; i++)
        {
            // Into the first frame from the last, wrapping at the seam.
            (turns[i][0], moves[i][0]) = Change(firstSpins[i], spins[i], firstSteps[i], steps[i]);
            float ownTurn = OwnChangeDegrees, ownMove = OwnChangeMove;
            for (var k = 4; k < length - 3; k++)
                (ownTurn, ownMove) = (Math.Max(ownTurn, turns[i][k]), Math.Max(ownMove, moves[i][k]));
            result[i] = (turns[i], moves[i], ownTurn, ownMove, elsewhere[i]);
        }
        return result;
    }

    private static int Wrap(int at, int length) => (at % length + length) % length;

    /// <summary>
    /// The frames a Close loop needs to close the seam of frames <paramref name="from"/> to <paramref name="to"/> moving no
    /// bone faster than it usually moves (its median step, at least <see cref="CloseSpeedDegrees"/> or <see cref="CloseSpeedMove"/>
    /// a frame): the blend's quintic peaks at 15/8 of its mean speed. Gaps too small to show are left out. At least
    /// <paramref name="least"/>, at most the loop's length.
    /// </summary>
    public static int CloseFrames(MotionClip clip, int from, int to, int least)
    {
        var frames = Frames(clip);
        to = Math.Clamp(to, 1, frames);
        from = Math.Clamp(from, 0, to - 1);
        var bones = Tracked(clip);
        var steps = BoneSteps(clip, from, to, bones);
        var (a, b) = (Rotations(clip, to, bones), Rotations(clip, from, bones));
        var (pa, pb) = (Positions(clip, to, bones), Positions(clip, from, bones));
        double need = 0;
        for (var i = 0; i < bones.Length; i++)
        {
            if (Angle(a[i], b[i]) is var angle && angle > HoldDegrees)
                need = Math.Max(need, angle / Math.Max(steps[i].TurnMedian, CloseSpeedDegrees));
            if (Vector3.Distance(pa[i], pb[i]) is var move && move > HoldMove)
                need = Math.Max(need, move / Math.Max(steps[i].MoveMedian, CloseSpeedMove));
        }
        return Math.Clamp((int)Math.Ceiling(need * 15 / 8), Math.Min(least, to - from), to - from);
    }

    /// <summary>The slowest a bone is taken to move for <see cref="CloseFrames"/>, in degrees and meters a frame.</summary>
    public const float CloseSpeedDegrees = .05f, CloseSpeedMove = 5e-5f;

    /// <summary>A gap a bone's move under this many meters leaves out of <see cref="CloseFrames"/>, as <see cref="HoldDegrees"/> does a turn.</summary>
    public const float HoldMove = 5e-4f;

    /// <summary>The Smooth seam frames Add suggests.</summary>
    public static readonly int[] SeamChoices = [0, 2, 4, 6, 8, 12, 16];

    /// <summary>A suggested close leaves no bone's speed changing more sharply than this many times its own sharpest change elsewhere.</summary>
    public const float SeamLimit = 1.25f;

    /// <summary>
    /// The Smooth seam for a Centered Close loop over <paramref name="blend"/> frames on the seam of frames <paramref name="from"/>
    /// to <paramref name="to"/>: 0 when the seam reads Clean; else the fewest of <see cref="SeamChoices"/> (none over
    /// <paramref name="blend"/>) for which, after closing, no tracked bone's speed changes in the seam zone more sharply
    /// than <see cref="SeamLimit"/> times its own sharpest change outside the blend (or outside the seam zone on full-length
    /// blends), on the clip as it arrives (floored at <see cref="OwnChangeDegrees"/> / <see cref="OwnChangeMove"/>); when none
    /// is, the choice with the lowest such ratio.
    /// </summary>
    public static int CloseSeam(MotionClip clip, int from, int to, int blend)
    {
        var frames = Frames(clip);
        to = Math.Clamp(to, 1, frames);
        from = Math.Clamp(from, 0, to - 1);
        if (Analyze(clip, from, to).State == SeamState.Clean)
            return 0;
        var trial = new SeamTrial(clip, from, to, blend);
        var (best, lowest) = (0, float.MaxValue);
        foreach (var seam in SeamChoices)
        {
            if (seam > blend)
                break;
            var worst = trial.Worst(seam);
            if (worst <= SeamLimit)
                return seam;
            if (worst < lowest)
                (best, lowest) = (seam, worst);
        }
        return best;
    }

    /// <summary>
    /// The clip <see cref="CloseSeam"/> measures for one choice: closed by a Centered Close loop over <paramref name="blend"/>
    /// frames with a Smooth seam of <paramref name="seam"/>, on the clip's tracked bones; after the choices
    /// <paramref name="before"/> on the same trial, as <see cref="CloseSeam"/> tries them.
    /// </summary>
    internal static MotionClip CloseTrial(MotionClip clip, int from, int to, int blend, int seam, int[]? before = null)
    {
        to = Math.Clamp(to, 1, Frames(clip));
        from = Math.Clamp(from, 0, to - 1);
        var trial = new SeamTrial(clip, from, to, blend);
        foreach (var earlier in before ?? [])
            trial.Close(earlier);
        return trial.Close(seam);
    }

    /// <summary>
    /// <see cref="CloseSeam"/>'s choices on one clip, the work they share done once: the close's first pass
    /// (<see cref="MotionFixes.UntwistSeam"/>) on a copy, and each bone's own sharpest change outside the blend (or outside
    /// the seam zone when fewer than <see cref="OwnChanges"/> frames remain between the blend's sides), read lazily once across
    /// choices. A choice then blends only the blend's frames again (<see cref="SeamBlend.Apply"/>) and measures the seam
    /// zone. A clip whose hips' move goes onto <c>n_hara</c> is closed by a whole Close loop layer instead, as it plays.
    /// </summary>
    private sealed class SeamTrial
    {
        private const int OwnChanges = 12;
        private readonly MotionClip clip;
        private readonly MotionClip? prepared, work;
        private readonly MotionLayer layer;
        private readonly int[] bones;
        private readonly int from, to;
        private readonly float end;

        // The blend's frames and the narrower seam probe zone as offsets into the loop, the start side's past its length.
        private readonly int windowFrom, windowTo, probeFrom, probeTo;
        private readonly float[] ownTurn, ownMove;

        public SeamTrial(MotionClip clip, int from, int to, int blend)
        {
            (this.clip, this.from, this.to) = (clip, from, to);
            bones = Tracked(clip);
            end = clip.Frame(clip.Samples - 1);
            layer = new MotionLayer("close-seam", MotionLayerKind.Fix, "Close loop", to - blend, to, 0, 0, 1,
                PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth, Fix: new MotionFix(MotionFixKind.CloseLoop));
            var (endSpan, startSpan) = MotionFixes.CloseSpans(layer, end);
            (windowFrom, windowTo) = (Math.Max(0, endSpan.Start - from), to - from + startSpan.End);
            var length = to - from;
            var maxSeam = 0;
            foreach (var choice in SeamChoices)
                if (choice <= blend)
                    maxSeam = choice;
            var probeEnd = Math.Min(length - windowFrom, (maxSeam + 1) / 2 + 2);
            var probeStart = Math.Min(windowTo - length, maxSeam / 2 + 2);
            (probeFrom, probeTo) = (length - probeEnd, length + probeStart);
            (ownTurn, ownMove) = (new float[bones.Length], new float[bones.Length]);
            if (clip.HipsOnHara || !clip.Loops || clip.Samples <= 2)
                return;
            prepared = clip.Clone();
            MotionFixes.UntwistSeam(prepared, bones, true, true, 1, nearSeam: true);
            work = prepared.Clone();
        }

        /// <summary>The clip closed with a Smooth seam of <paramref name="seam"/>; the trial's own copy, changed by the next choice.</summary>
        public MotionClip Close(int seam)
        {
            var closing = layer with { Fix = layer.Fix! with { Seam = seam } };
            if (prepared == null || work == null)
            {
                var closed = clip.Clone();
                MotionEvaluator.Apply(closed, [closing]);
                return closed;
            }
            var span = SeamBlend.ForClose(closing, end);
            var last = work.Samples - 1;
            // The samples a choice may have changed, a frame wider: the span's sides are the same for every seam.
            var startTo = Math.Clamp((int)MathF.Ceiling((span.To - end + 1) / end * last), 0, last);
            var endFrom = Math.Clamp((int)MathF.Floor((span.From - 1) / end * last), 0, last);
            if (endFrom <= startTo)
                (startTo, endFrom) = (last, last + 1);
            for (var k = 0; k < bones.Length; k++)
            {
                var b = bones[k];
                for (var i = 0; i <= startTo; i++)
                    work.Set(i, b, prepared.Get(i, b));
                for (var i = endFrom; i <= last; i++)
                    work.Set(i, b, prepared.Get(i, b));
                SeamBlend.Apply(work, b, span, true, true, 1);
            }
            return work;
        }

        /// <summary>The worst ratio a Smooth seam of <paramref name="seam"/> leaves over the seam probe zone (<see cref="CloseSeam"/>).</summary>
        public float Worst(int seam)
        {
            var closed = Close(seam);
            var length = to - from;
            var count = bones.Length;
            var (rotations, positions, next, nextPositions) = (new Quaternion[count], new Vector3[count], new Quaternion[count], new Vector3[count]);
            var (spins, steps, maxTurn, maxMove) = (new Vector3[count], new Vector3[count], new float[count], new float[count]);
            // From the speed into the probe zone's first frame through its last frame's change.
            for (var k = probeFrom - 1; k <= probeTo; k++)
            {
                var at = from + Wrap(k, length);
                ReadFrame(closed, at, bones, rotations, positions);
                ReadFrame(closed, at + 1, bones, next, nextPositions);
                for (var i = 0; i < count; i++)
                {
                    var (spin, step) = (Spin(rotations[i], next[i]), nextPositions[i] - positions[i]);
                    if (k >= probeFrom)
                    {
                        var (turn, move) = Change(spin, spins[i], step, steps[i]);
                        (maxTurn[i], maxMove[i]) = (Math.Max(maxTurn[i], turn), Math.Max(maxMove[i], move));
                    }
                    (spins[i], steps[i]) = (spin, step);
                }
            }
            float worst = 0;
            for (var i = 0; i < count; i++)
            {
                // Read only as far as shows the bone within the limit; a bone past it is read to the end, so its ratio is exact.
                Own(i, maxTurn[i] / SeamLimit, maxMove[i] / SeamLimit);
                worst = Math.Max(worst, Math.Max(maxTurn[i] / ownTurn[i], maxMove[i] / ownMove[i]));
            }
            return worst;
        }

        /// <summary>
        /// Reads on bone <paramref name="i"/>'s sharpest change of speed on the clip as it arrives, outside the blend (or
        /// outside the seam probe zone when fewer than <see cref="OwnChanges"/> frames lie between the blend's sides,
        /// floored at <see cref="OwnChangeDegrees"/> / <see cref="OwnChangeMove"/>), until it is at least
        /// <paramref name="turn"/> and <paramref name="move"/> or every such frame is read. Where it stopped is kept for the next choice.
        /// </summary>
        private void Own(int i, float turn, float move)
        {
            if (scan == null)
            {
                scan = new int[bones.Length];
                (ownTurn.AsSpan()).Fill(OwnChangeDegrees);
                (ownMove.AsSpan()).Fill(OwnChangeMove);
                (scanRotation, scanPosition, scanSpin, scanStep) = (new Quaternion[bones.Length], new Vector3[bones.Length], new Vector3[bones.Length], new Vector3[bones.Length]);
                scan.AsSpan().Fill(int.MinValue);
            }
            var length = to - from;
            var (first, last) = (windowTo - length + 2, windowFrom - 2);
            if (last - first + 1 < OwnChanges)
                (first, last) = (probeTo - length + 2, probeFrom - 2);
            if (first > last || ownTurn[i] >= turn && ownMove[i] >= move || scan[i] > last)
                return;
            int[] one = [bones[i]];
            var (rotation, position) = (new Quaternion[1], new Vector3[1]);
            if (scan[i] == int.MinValue)
            {
                ReadFrame(clip, from + first - 1, one, rotation, position);
                (scanRotation![i], scanPosition![i], scan[i]) = (rotation[0], position[0], first - 1);
            }
            for (; scan[i] <= last && (ownTurn[i] < turn || ownMove[i] < move); scan[i]++)
            {
                var k = scan[i];
                ReadFrame(clip, from + k + 1, one, rotation, position);
                var (spin, step) = (Spin(scanRotation![i], rotation[0]), position[0] - scanPosition![i]);
                if (k >= first)
                {
                    var (turnChange, moveChange) = Change(spin, scanSpin![i], step, scanStep![i]);
                    (ownTurn[i], ownMove[i]) = (Math.Max(ownTurn[i], turnChange), Math.Max(ownMove[i], moveChange));
                }
                (scanSpin![i], scanStep![i], scanRotation[i], scanPosition[i]) = (spin, step, rotation[0], position[0]);
            }
        }

        // Each bone's read so far of its own sharpest change: the offset it reached and the frame and speed it reached it with.
        private int[]? scan;
        private Quaternion[]? scanRotation;
        private Vector3[]? scanPosition, scanSpin, scanStep;
    }

    /// <summary>Whether any bone's gap is well past the most it moves in a frame (<see cref="BonePopShare"/>).</summary>
    private static bool BonePops(MotionClip clip, int from, int to, int[] bones, (float TurnMedian, float TurnHigh, float MoveMedian, float MoveHigh)[] steps)
    {
        var (a, b) = (Rotations(clip, to, bones), Rotations(clip, from, bones));
        var (pa, pb) = (Positions(clip, to, bones), Positions(clip, from, bones));
        for (var i = 0; i < bones.Length; i++)
        {
            if (Angle(a[i], b[i]) is var angle && angle >= BonePopDegrees && angle >= BonePopShare * steps[i].TurnHigh)
                return true;
            if (Vector3.Distance(pa[i], pb[i]) is var move && move >= BonePopMove && move >= BonePopShare * steps[i].MoveHigh)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Each of <paramref name="bones"/>' per-frame steps over frames <paramref name="from"/> to <paramref name="to"/>, the
    /// seam left out: the median and the 90th percentile of its turn (degrees) and of its move (meters).
    /// </summary>
    private static (float TurnMedian, float TurnHigh, float MoveMedian, float MoveHigh)[] BoneSteps(MotionClip clip, int from, int to, int[] bones)
    {
        var count = to - from;
        var turns = new float[bones.Length][];
        var moves = new float[bones.Length][];
        for (var i = 0; i < bones.Length; i++)
            (turns[i], moves[i]) = (new float[count], new float[count]);
        var (rotation, position, nextRotation, nextPosition) = (new Quaternion[bones.Length], new Vector3[bones.Length], new Quaternion[bones.Length], new Vector3[bones.Length]);
        ReadFrame(clip, from, bones, rotation, position);
        for (var f = 0; f < count; f++)
        {
            ReadFrame(clip, from + f + 1, bones, nextRotation, nextPosition);
            for (var i = 0; i < bones.Length; i++)
                (turns[i][f], moves[i][f]) = (Angle(rotation[i], nextRotation[i]), Vector3.Distance(position[i], nextPosition[i]));
            (rotation, position, nextRotation, nextPosition) = (nextRotation, nextPosition, rotation, position);
        }
        var result = new (float, float, float, float)[bones.Length];
        for (var i = 0; i < bones.Length; i++)
        {
            Array.Sort(turns[i]);
            Array.Sort(moves[i]);
            result[i] = (Rank(turns[i], .5f), Rank(turns[i], .9f), Rank(moves[i], .5f), Rank(moves[i], .9f));
        }
        return result;
    }

    private static float Rank(float[] sorted, float share) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(share * (sorted.Length - 1) + .5f))];

    /// <summary>The clip's length in whole timeline frames.</summary>
    internal static int Frames(MotionClip clip) => Math.Max(1, (int)TimelineDocument.Frames(clip.Duration));

    /// <summary>The bones measured: the clip's own tracks, or every bone when it has none recorded.</summary>
    internal static int[] Tracked(MotionClip clip) =>
        clip.SourceTracks.IsDefaultOrEmpty ? [.. Enumerable.Range(0, clip.Bones)] : [.. clip.SourceTracks.Select(t => (int)t).Where(t => t < clip.Bones)];

    /// <summary>The <paramref name="bones"/>' rotations at a whole timeline frame, between the samples around it.</summary>
    internal static Quaternion[] Rotations(MotionClip clip, int frame, int[] bones)
    {
        var (low, high, t) = Between(clip, frame);
        var rotations = new Quaternion[bones.Length];
        for (var i = 0; i < bones.Length; i++)
            rotations[i] = high == low || t <= 0 ? clip.Get(low, bones[i]).Rotation
                : MotionEvaluator.Slerp(clip.Get(low, bones[i]).Rotation, clip.Get(high, bones[i]).Rotation, t);
        return rotations;
    }

    /// <summary>The <paramref name="bones"/>' local positions at a whole timeline frame, between the samples around it.</summary>
    internal static Vector3[] Positions(MotionClip clip, int frame, int[] bones)
    {
        var (low, high, t) = Between(clip, frame);
        var positions = new Vector3[bones.Length];
        for (var i = 0; i < bones.Length; i++)
            positions[i] = high == low || t <= 0 ? clip.Get(low, bones[i]).Position
                : Vector3.Lerp(clip.Get(low, bones[i]).Position, clip.Get(high, bones[i]).Position, t);
        return positions;
    }

    /// <summary><see cref="Rotations"/> and <see cref="Positions"/> at once, into arrays the caller keeps.</summary>
    private static void ReadFrame(MotionClip clip, int frame, int[] bones, Quaternion[] rotations, Vector3[] positions)
    {
        var (low, high, t) = Between(clip, frame);
        for (var i = 0; i < bones.Length; i++)
        {
            var at = clip.Get(low, bones[i]);
            if (high == low || t <= 0)
                (rotations[i], positions[i]) = (at.Rotation, at.Position);
            else
            {
                var next = clip.Get(high, bones[i]);
                (rotations[i], positions[i]) = (MotionEvaluator.Slerp(at.Rotation, next.Rotation, t), Vector3.Lerp(at.Position, next.Position, t));
            }
        }
    }

    /// <summary>The samples around a whole timeline frame and how far it lies from the first to the second.</summary>
    private static (int Low, int High, float T) Between(MotionClip clip, int frame)
    {
        var at = clip.Duration <= 0 ? 0 : Math.Clamp(frame / (double)TimelineDocument.Fps / clip.Duration, 0, 1) * (clip.Samples - 1);
        if (Math.Abs(at - Math.Round(at)) < 1e-4)
            at = Math.Round(at);
        var low = Math.Min((int)at, clip.Samples - 1);
        var high = Math.Min(low + 1, clip.Samples - 1);
        return (low, high, (float)(at - low));
    }

    private static float Worst(Quaternion[] a, Quaternion[] b)
    {
        float worst = 0;
        for (var i = 0; i < a.Length; i++)
            worst = Math.Max(worst, Angle(a[i], b[i]));
        return worst;
    }

    private static float Mean(Quaternion[] a, Quaternion[] b)
    {
        if (a.Length == 0)
            return 0;
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
            sum += Angle(a[i], b[i]);
        return (float)(sum / a.Length);
    }

    private static float Angle(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;
}
