using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The Fix clipping fix over a whole clip, on the skeleton as the game draws it (<see cref="ClipRig"/>): each sample's hands move
/// out of the body onto its surface plus the layer's gap and out of each other, each forearm swings out of the body about its
/// shoulder-to-wrist line (<see cref="ClipArm"/>); the corrections are smoothed along each contact in the frame of the bone they
/// touch, eased in before and out after it, tested again and applied by the layer's weight. Pure.
/// </summary>
internal static class ClipFix
{
    /// <summary>Rounds of every ticked check per sample, stopping once all are clear.</summary>
    public const int Rounds = 3;

    /// <summary>Samples a contact's correction eases in over before it and out over after it.</summary>
    public const int Ease = NaturalJoints.Window;

    /// <summary>Samples either side a correction is averaged over inside a contact.</summary>
    public const int Smooth = 2;

    /// <summary>Rounds of testing again after the smoothing and the ease.</summary>
    public const int Reprojects = 2;

    /// <summary>
    /// The most an elbow swings either way, reached from 90° of bend and less on a straighter arm (<see cref="ClipArm.MostSwing"/>),
    /// and the step its search takes there, in degrees; a straighter arm's search takes the same share of its own most.
    /// </summary>
    public const float MaxSwing = 90f, SwingStep = 5f;

    /// <summary>How often the step that clears is halved toward the one before it: to a 32nd of <see cref="SwingStep"/>.</summary>
    public const int Halvings = 5;

    /// <summary>How far a palm or forearm may be from every ball around the body's points before the body is posed at all, in metres.</summary>
    public const float Reach = .25f;

    /// <summary>How far past where it should end a point may still lie and count as clear, in metres: surface and float noise.</summary>
    public const float Slack = .0005f;

    // How much shallower a swing must leave a forearm it can't clear before it is taken over none, in metres.
    private const float Better = .001f;

    /// <summary>How many passes <see cref="Apply"/> keeps to replay.</summary>
    public const int Kept = 8;

    /// <summary>Whether a probe clear of the line vouches for the points near it (<see cref="Work"/>'s covering); tests turn it off to compare.</summary>
    internal static bool Covering = true;

    /// <summary>The most bytes of posed bodies a pass keeps from detection for its re-tests; tests set it to compare.</summary>
    internal static long KeepBudget = 48L << 20;

    /// <summary>
    /// A pass kept: what it ran on (the layer and the skeleton by reference, the clip's shape and a hash of its values as they came in),
    /// the transforms it wrote and its marks.
    /// </summary>
    private sealed record KeptPass(MotionLayer Layer, SkeletonDescription Skeleton, int Samples, float Duration, float End, bool Loops, (int, int) Hash,
        (int Sample, int Bone, MotionTransform Value)[] Changes, NaturalMarks Marks)
    {
        public bool Matches(KeptPass other) => ReferenceEquals(Layer, other.Layer) && ReferenceEquals(Skeleton, other.Skeleton) && Samples == other.Samples &&
                                           Duration == other.Duration && End == other.End && Loops == other.Loops && Hash == other.Hash;
    }

    // The last passes, the latest used first; locked, as Live, the marks search and the draw thread ask from their own threads.
    private static readonly List<KeptPass> Passes = [];
    private static int version;

    /// <summary>Goes up each time a pass is kept, so a bake that left a Fix clipping layer out can tell when one may have come.</summary>
    public static int Version => Volatile.Read(ref version);

    /// <summary>
    /// The fix on <paramref name="clip"/> by <paramref name="layer"/>'s weight (<see cref="MotionEvaluator.Weight"/>). A sample
    /// with no correction is left bit for bit; a corrected one changes its arms' upper arm, forearm, hand, wrist helper and elbow
    /// helper only.
    /// Returns the frames it changed, each run with the bone of the deepest touch and its depth in centimetres (as
    /// <see cref="NaturalSpan.Degrees"/>), moved where a check still found a touch after its last round. Nothing on a skeleton
    /// without both arms. The last <see cref="Kept"/> passes are kept: the same layer on the same skeleton, with the motion coming in
    /// alike value for value, replays what it wrote. With <paramref name="cachedOnly"/> (for the draw thread) a pass not kept isn't
    /// worked out: the clip stays as it is and this returns null.
    /// </summary>
    public static NaturalMarks? Apply(MotionClip clip, MotionLayer layer, float end, CancellationToken token, bool cachedOnly = false)
    {
        if (layer.Fix is not { Kind: MotionFixKind.Clipping, Body: { } body } fix || fix.Clip == ClipChecks.None)
            return NaturalMarks.None;
        var samples = clip.Samples;
        var weights = new float[samples];
        for (var i = 0; i < samples; i++)
            weights[i] = MotionEvaluator.Weight(layer, clip.Frame(i), end);
        if (!weights.Any(weight => weight > 0))
            return NaturalMarks.None;

        var asked = new KeptPass(layer, clip.Skeleton, samples, clip.Duration, end, clip.Loops, Hash(clip), [], NaturalMarks.None);
        KeptPass? known;
        lock (Passes)
        {
            known = Passes.Find(asked.Matches);
            if (known != null)
            {
                Passes.Remove(known);
                Passes.Insert(0, known);
            }
        }
        if (known != null)
        {
            foreach (var (sample, bone, value) in known.Changes)
                clip.Set(sample, bone, value);
            return known.Marks;
        }
        if (cachedOnly)
            return null;
        var changes = new List<(int Sample, int Bone, MotionTransform Value)>();
        var marks = Pass(clip, layer, fix, body, weights, end, changes, token);
        lock (Passes)
        {
            Passes.Insert(0, asked with { Changes = [.. changes], Marks = marks });
            if (Passes.Count > Kept)
                Passes.RemoveAt(Passes.Count - 1);
        }
        Interlocked.Increment(ref version);
        return marks;
    }

    /// <summary>
    /// Where a swing of <paramref name="degrees"/> takes an arm, as <see cref="ClipArm.Solve"/> turns it: the forearm's model turn
    /// and the elbow's new place. Null on a line too short to turn about.
    /// </summary>
    internal static (Quaternion Turn, Vector3 To)? Carried(Vector3 shoulder, Vector3 elbow, Vector3 wrist, float degrees) =>
        ClipArm.Swing(shoulder, elbow, wrist, degrees) is { } whole ? (whole, shoulder + Vector3.Transform(elbow - shoulder, whole)) : null;

    /// <summary>Two hashes of every value of <paramref name="clip"/>, one seeded apart from the other.</summary>
    private static (int, int) Hash(MotionClip clip)
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(clip.Values);
        var (first, second) = (new HashCode(), new HashCode());
        second.Add(0x5bd1e995);
        first.AddBytes(bytes);
        second.AddBytes(bytes);
        return (first.ToHashCode(), second.ToHashCode());
    }

    /// <summary>The pass itself (<see cref="Apply"/>), each transform it writes added to <paramref name="changes"/>.</summary>
    private static NaturalMarks Pass(MotionClip clip, MotionLayer layer, MotionFix fix, ClipBody body, float[] weights, float end,
        List<(int Sample, int Bone, MotionTransform Value)> changes, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        if (ClipRig.For(skeleton, body) is not { } rig || ClipArm.Chain(skeleton, index, true) is not { } left ||
            ClipArm.Chain(skeleton, index, false) is not { } right)
            return NaturalMarks.None;
        var samples = clip.Samples;

        // Round a loop the layer covers, the last sample is the first one's moment: positions run 0 to Samples - 2 and wrap.
        var wraps = MotionEvaluator.Wraps(layer, clip.Loops ? end : 0);
        var period = wraps ? samples - 1 : samples;
        var work = new Work(clip, rig, [left, right], index, fix.Clip, fix.Gap);
        var spine = index.GetValueOrDefault("j_sebo_c", -1);
        var push = new[] { new Vector3[samples], new Vector3[samples] };
        var swing = new[] { new float[samples], new float[samples] };
        var owner = new[] { new int[samples], new int[samples] };
        Array.Fill(owner[0], spine);
        Array.Fill(owner[1], spine);
        var reached = new[] { new float[samples], new float[samples] };
        var depth = new float[samples];
        var touched = new int[samples];
        Array.Fill(touched, -1);


        // Each sample on its own: what clears it. Its posed body is kept for the re-tests.
        work.Keeping = true;
        var found = false;
        for (var p = 0; p < period; p++)
        {
            if ((p & 15) == 0)
                token.ThrowIfCancellationRequested();
            if (weights[p] <= 0 || !work.Load(p))
                continue;
            Span<Vector3> pushes = [Vector3.Zero, Vector3.Zero];
            Span<float> swings = [0, 0];
            work.Settle(pushes, swings, Rounds, true);
            for (var side = 0; side < 2; side++)
            {
                push[side][p] = pushes[side];
                swing[side][p] = swings[side];
                reached[side][p] = work.Reached[side];
                if (work.Owners[side] >= 0)
                    owner[side][p] = work.Owners[side];
                if (swings[side] != 0)
                    work.Prefer[side] = MathF.Sign(swings[side]);
                found |= pushes[side] != Vector3.Zero || swings[side] != 0;
            }
            (depth[p], touched[p]) = (MathF.Max(0, work.Deepest), work.DeepestBone);
        }

        if (!found || work.Unusable)
            return NaturalMarks.None;


        var turns = new Quaternion[]?[samples];
        Quaternion Turn(int sample, int bone)
        {
            if (bone < 0)
                return Quaternion.Identity;
            turns[sample] ??= work.Turns(sample);
            return turns[sample]![bone];
        }
        int Step(int p, int by) => wraps ? ((p + by) % period + period) % period : p + by is var q && q >= 0 && q < period ? q : -1;
        bool Active(int side, int p) => push[side][p] != Vector3.Zero || swing[side][p] != 0;

        // Only a contact's samples and those a bridge or ease from it reaches are tested again: the other kept bodies go.
        work.Keeping = false;
        var retested = new bool[samples];
        for (var p = 0; p < period; p++)
            if (Active(0, p) || Active(1, p))
                for (var d = -2 * Ease; d <= 2 * Ease; d++)
                    if (Step(p, d) is var q && q >= 0)
                        retested[q] = true;
        work.Forget(sample => retested[sample]);

        // The runs of positions on holds, each in order; round a loop all in it, one run from 0.
        List<int[]> Runs(Func<int, bool> on)
        {
            var runs = new List<int[]>();
            var all = Enumerable.Range(0, period).All(on);
            for (var p = 0; p < period; p++)
            {
                if (!on(p) || (all ? p != 0 : Step(p, -1) is var before && before >= 0 && on(before)))
                    continue;
                var run = new List<int>();
                for (var q = p; q >= 0 && on(q) && run.Count < period; q = Step(q, 1))
                    run.Add(q);
                runs.Add([.. run]);
            }
            return runs;
        }

        var settled = 0;
        // Through a contact each elbow keeps the way it swings: the way its deepest sample's smallest swing took, held from there out
        // to both ends while that way can clear the forearm within the most its bend lets it swing; it turns only where it can't.
        for (var side = 0; side < 2; side++)
            foreach (var run in Runs(p => Active(side, p)))
            {
                var swinging = run.Where(p => swing[side][p] != 0).ToArray();
                if (swinging.Length == 0)
                    continue;
                var seed = Array.IndexOf(run, swinging.MaxBy(p => reached[side][p]));
                foreach (var direction in (ReadOnlySpan<int>)[1, -1])
                {
                    var way = MathF.Sign(swing[side][run[seed]]);
                    for (var k = seed + direction; k >= 0 && k < run.Length; k += direction)
                    {
                        var p = run[k];
                        if (swing[side][p] == 0)
                            continue;
                        if (MathF.Sign(swing[side][p]) != way)
                        {
                            if ((settled++ & 15) == 0)
                                token.ThrowIfCancellationRequested();
                            work.Load(p);
                            work.Lock[side] = way;
                            Span<Vector3> pushes = [Vector3.Zero, Vector3.Zero];
                            Span<float> swings = [0, 0];
                            work.Settle(pushes, swings, Rounds, true);
                            work.Lock[side] = 0;
                            (push[side][p], swing[side][p]) = (pushes[side], swings[side]);
                            owner[side][p] = work.Owners[side] >= 0 ? work.Owners[side] : spine;
                        }
                        if (swing[side][p] != 0)
                            way = MathF.Sign(swing[side][p]);
                    }
                }
            }


        // Inside each contact, each correction averaged with its neighbours', in the frame of the bone it touches, and no larger than
        // its own: a deeper neighbour would otherwise lift a resting hand off the surface. Testing again makes up what's short.
        var smoothPush = new[] { new Vector3[samples], new Vector3[samples] };
        var smoothSwing = new[] { new float[samples], new float[samples] };
        for (var side = 0; side < 2; side++)
            for (var p = 0; p < period; p++)
            {
                if (!Active(side, p))
                    continue;
                var bone = owner[side][p];
                var (sum, turned, count) = (Vector3.Zero, 0f, 0);
                var seen = new HashSet<int>();
                foreach (var direction in (ReadOnlySpan<int>)[-1, 1])
                    for (var (q, k) = (p, 0); k <= Smooth && q >= 0 && Active(side, q); (q, k) = (Step(q, direction), k + 1))
                        if (seen.Add(q))
                        {
                            sum += Vector3.Transform(push[side][q], Quaternion.Inverse(Turn(q, bone)));
                            turned += swing[side][q];
                            count++;
                        }
                var averaged = Vector3.Transform(sum / count, Turn(p, bone));
                var most = push[side][p].Length();
                smoothPush[side][p] = averaged.Length() > most ? Vector3.Normalize(averaged) * most : averaged;
                smoothSwing[side][p] = Math.Clamp(turned / count, -MathF.Abs(swing[side][p]), MathF.Abs(swing[side][p]));
            }


        // Test the contacts again: what the smoothing left in is pushed out, each elbow swinging on the way it took.
        var moved = new bool[samples];
        var tested = 0;
        void Reproject(int sample, int at)
        {
            if ((tested++ & 15) == 0)
                token.ThrowIfCancellationRequested();
            work.Load(sample);
            Span<Vector3> pushes = [smoothPush[0][at], smoothPush[1][at]];
            Span<float> swings = [smoothSwing[0][at], smoothSwing[1][at]];
            for (var side = 0; side < 2; side++)
            {
                work.Lock[side] = MathF.Sign(swings[side]);
                if (swings[side] != 0)
                    work.Prefer[side] = MathF.Sign(swings[side]);
            }
            moved[sample] = work.Settle(pushes, swings, Reprojects, false);
            work.Lock[0] = work.Lock[1] = 0;
            for (var side = 0; side < 2; side++)
                (smoothPush[side][sample], smoothSwing[side][sample]) = (pushes[side], swings[side]);
        }
        for (var p = 0; p < period; p++)
            if (Active(0, p) || Active(1, p))
                Reproject(p, p);


        // The contacts after testing again, those it started included. Between two of a side at most two eases apart, the correction
        // goes from the first one's end to the next one's start on a smoothstep, riding the bone they touch (j_sebo_c when they touch
        // two); round the rest, each end's correction eases in and out over Ease samples, riding its bone. Where two still meet, the
        // larger correction. Added to what testing again left there, then tested again.
        var on = new[] { new bool[samples], new bool[samples] };
        for (var side = 0; side < 2; side++)
            for (var p = 0; p < period; p++)
                on[side][p] = smoothPush[side][p] != Vector3.Zero || smoothSwing[side][p] != 0;
        var offered = new[] { new (float Push, float Swing)[samples], new (float Push, float Swing)[samples] };
        Array.Fill(offered[0], (-1, -1));
        Array.Fill(offered[1], (-1, -1));
        var offerPush = new[] { new Vector3[samples], new Vector3[samples] };
        var offerSwing = new[] { new float[samples], new float[samples] };
        var easedAt = new HashSet<int>();
        void Offer(int side, int q, Vector3 add, float turn, int from)
        {
            var size = (add.Length(), MathF.Abs(turn));
            if (size.CompareTo(offered[side][q]) <= 0)
                return;
            (offered[side][q], offerPush[side][q], offerSwing[side][q]) = (size, add, turn);
            if (touched[q] < 0 || depth[q] <= 0)
                touched[q] = touched[from];
            // A sample the layer doesn't reach takes none of it.
            if (weights[q] > 0)
                easedAt.Add(q);
        }
        void EaseOut(int side, int p, int direction)
        {
            var bone = owner[side][p];
            var local = Vector3.Transform(smoothPush[side][p], Quaternion.Inverse(Turn(p, bone)));
            for (var (q, d) = (Step(p, direction), 1); d <= Ease && q >= 0 && !on[side][q]; (q, d) = (Step(q, direction), d + 1))
            {
                var f = AnimationPoseRules.SmoothStep(1 - d / (Ease + 1f));
                Offer(side, q, f * Vector3.Transform(local, Turn(q, bone)), f * smoothSwing[side][p], p);
            }
        }
        for (var side = 0; side < 2; side++)
            foreach (var run in Runs(p => on[side][p]))
            {
                if (run.Length == period)
                    continue;
                var (first, last) = (run[0], run[^1]);
                var gap = new List<int>();
                var next = -1;
                for (var q = Step(last, 1); q >= 0 && gap.Count <= 2 * Ease; q = Step(q, 1))
                {
                    if (on[side][q])
                    {
                        next = q;
                        break;
                    }
                    gap.Add(q);
                }
                if (next >= 0)
                {
                    var bone = owner[side][last] == owner[side][next] ? owner[side][next] : spine;
                    var from = Vector3.Transform(smoothPush[side][last], Quaternion.Inverse(Turn(last, bone)));
                    var to = Vector3.Transform(smoothPush[side][next], Quaternion.Inverse(Turn(next, bone)));
                    for (var k = 0; k < gap.Count; k++)
                    {
                        var t = AnimationPoseRules.SmoothStep((k + 1) / (gap.Count + 1f));
                        Offer(side, gap[k], Vector3.Transform(Vector3.Lerp(from, to, t), Turn(gap[k], bone)),
                            smoothSwing[side][last] + (smoothSwing[side][next] - smoothSwing[side][last]) * t, t < .5f ? last : next);
                    }
                }
                else
                    EaseOut(side, last, 1);
                // The ease in, unless the contact before bridged to this one.
                var bridged = false;
                for (var (q, d) = (Step(first, -1), 0); q >= 0 && d <= 2 * Ease; (q, d) = (Step(q, -1), d + 1))
                    if (on[side][q])
                    {
                        bridged = true;
                        break;
                    }
                if (!bridged)
                    EaseOut(side, first, -1);
            }
        foreach (var q in easedAt.Order())
        {
            for (var side = 0; side < 2; side++)
            {
                smoothPush[side][q] += offerPush[side][q];
                smoothSwing[side][q] += offerSwing[side][q];
            }
            Reproject(q, q);
        }
        // The loop's last sample is its first one's moment.
        if (wraps && weights[samples - 1] > 0 &&
            (smoothPush[0][0] != Vector3.Zero || smoothPush[1][0] != Vector3.Zero || smoothSwing[0][0] != 0 || smoothSwing[1][0] != 0))
        {
            Reproject(samples - 1, 0);
            (depth[samples - 1], touched[samples - 1]) = (depth[0], touched[0]);
        }


        // A surface too wide for its grid anywhere: the body can't be right, and the layer changes nothing.
        if (work.Unusable)
            return NaturalMarks.None;
        // Applied by the layer's weight; only the arms' own bones change, each on its clip rotation's hemisphere.
        var changed = new bool[samples];
        for (var i = 0; i < samples; i++)
        {
            if ((i & 15) == 0)
                token.ThrowIfCancellationRequested();
            var weight = weights[i];
            Span<Vector3> pushes = [smoothPush[0][i] * weight, smoothPush[1][i] * weight];
            Span<float> swings = [smoothSwing[0][i] * weight, smoothSwing[1][i] * weight];
            if (weight <= 0 || pushes[0] == Vector3.Zero && pushes[1] == Vector3.Zero && swings[0] == 0 && swings[1] == 0)
                continue;
            work.Read(i);
            work.Pose(pushes, swings, arms: false);
            for (var side = 0; side < 2; side++)
                if (pushes[side] != Vector3.Zero || swings[side] != 0)
                    foreach (var bone in work.Moves(side))
                    {
                        var was = clip.Get(i, bone);
                        var now = work.Local[bone];
                        if (Quaternion.Dot(was.Rotation, now.Rotation) < 0)
                            now = now with { Rotation = -now.Rotation };
                        if (now == was)
                            continue;
                        clip.Set(i, bone, now);
                        changes.Add((i, bone, now));
                        changed[i] = true;
                    }
        }

        return Spans(clip, changed, moved, depth, touched);
    }

    /// <summary>The runs of changed samples as timeline frames, a run with a sample still touching apart, each with its deepest touch.</summary>
    private static NaturalMarks Spans(MotionClip clip, bool[] changed, bool[] moved, float[] depth, int[] touched)
    {
        var spans = ImmutableArray.CreateBuilder<NaturalSpan>();
        for (var i = 0; i < changed.Length; i++)
        {
            if (!changed[i])
                continue;
            var (start, anyMoved, deepest, bone) = (i, moved[i], depth[i], touched[i]);
            while (i + 1 < changed.Length && changed[i + 1] && moved[i + 1] == anyMoved)
            {
                i++;
                if (depth[i] > deepest || bone < 0)
                    (deepest, bone) = (depth[i], touched[i] >= 0 ? touched[i] : bone);
            }
            spans.Add(new NaturalSpan((int)MathF.Round(clip.Frame(start)), (int)MathF.Round(clip.Frame(i)), anyMoved,
                bone >= 0 ? clip.Skeleton.Bones[bone].Name : "", deepest * 100, 0));
        }
        return new NaturalMarks(spans.ToImmutable());
    }

    /// <summary>One sample's checks and solves, with buffers reused from sample to sample. Side 0 is the left arm, 1 the right.</summary>
    private sealed class Work
    {
        private readonly MotionClip clip;
        private readonly SkeletonDescription skeleton;
        private readonly ClipRig rig;
        private readonly PinChain[] chains;
        private readonly int[] helpers, elbows;
        private readonly bool hands, forearms, together;
        private readonly float gap;
        // Where a forearm counts as touching: inside, or nearer the surface than the gap.
        private float Edge => Slack - gap;
        // The sample as the clip has it: local, shaped local and shaped model.
        private readonly MotionTransform[] source, shapedSource;
        private MotionTransform[] modelSource = [];
        // The sample with the corrections so far: the clip's local, the shaped local and the shaped model.
        public readonly MotionTransform[] Local;
        private readonly MotionTransform[] shaped;
        private MotionTransform[] model = [];
        // Per part, its points and normals posed on the current shaped model; per side the other arm's forearm and upper arm.
        private readonly Vector3[][] at, normals;
        private readonly Vector3[][] armAt, armNormals;
        // The arm parts posed on the sample as the clip has it, worked out once a sample; and per arm part, per side, whether its points
        // ride a bone that side's solve moves (its upper arm and everything under it).
        private readonly Vector3[][] sourceAt, sourceNormals;
        private bool sourcePosed;
        private readonly bool[][] follows;
        private readonly bool[] solvedSides = new bool[2];
        private readonly Obstacle body = new(), palm = new();
        private readonly Obstacle[] arms = [new(), new()];
        private readonly bool[] armsBuilt = new bool[2], nearBody = new bool[2], nearArm = new bool[2];
        private bool nearHands;
        // How much each side's owner pushed, so the strongest push names it.
        private readonly float[] strongest = new float[2];

        /// <summary>Per side, the bone whose surface pushed it most in the last <see cref="Settle"/>, -1 for none.</summary>
        public readonly int[] Owners = [-1, -1];

        // The body as posed at each sample the detection loaded, while kept (Keeping), for the re-tests to read rather than pose again.
        private readonly Dictionary<int, (Vector3[] At, Vector3[] Normals)> bodies = [];

        private long keptBytes;

        /// <summary>Whether <see cref="Load"/> keeps each sample's posed body for the next load of that sample, up to <see cref="KeepBudget"/> bytes a pass.</summary>
        public bool Keeping { get; set; }

        /// <summary>Lets the kept bodies go but for the samples <paramref name="needed"/> holds.</summary>
        public void Forget(Func<int, bool> needed)
        {
            foreach (var sample in bodies.Keys.Where(sample => !needed(sample)).ToArray())
                bodies.Remove(sample);
        }

        /// <summary>Whether a surface's points spread too far for its grid (<see cref="Obstacle.TooWide"/>): the pass then changes nothing.</summary>
        public bool Unusable { get; private set; }

        /// <summary>Per side, the way an elbow swing is tried first, to stay on the side the samples before took.</summary>
        public readonly float[] Prefer = [1, 1];

        /// <summary>
        /// Per side, the way an elbow swing keeps (1 or -1), 0 for none: every swing that way is tried first, up to
        /// <see cref="MaxSwing"/>, and the other way only when it alone clears.
        /// </summary>
        public readonly float[] Lock = [0, 0];

        /// <summary>Per side, how deep the forearm lay in the first round of the last recorded <see cref="Settle"/>, in metres.</summary>
        public readonly float[] Reached = [float.NegativeInfinity, float.NegativeInfinity];

        /// <summary>The deepest touch the first round of the last recorded <see cref="Settle"/> found, in metres, and the bone touched.</summary>
        public float Deepest { get; private set; }

        public int DeepestBone { get; private set; }

        public Work(MotionClip clip, ClipRig rig, PinChain[] chains, Dictionary<string, int> index, ClipChecks checks, float gap)
        {
            this.clip = clip;
            skeleton = clip.Skeleton;
            this.rig = rig;
            this.chains = chains;
            this.gap = gap;
            hands = checks.HasFlag(ClipChecks.Hands);
            forearms = checks.HasFlag(ClipChecks.Forearms);
            together = checks.HasFlag(ClipChecks.HandsTogether);
            // The wrist helpers that follow their hand's roll, as the Bones window's posing keys them (PoseEdits.WristFollow).
            helpers = [.. new[] { "n_hte_l", "n_hte_r" }.Select((name, side) => index.TryGetValue(name, out var helper) &&
                                                                                skeleton.Bones[helper].Parent == skeleton.Bones[chains[side].End].Parent ? helper : -1)];
            // The elbow helpers that keep their place halfway between the upper arm and the forearm (NaturalJoints.ElbowFollow).
            elbows = [.. new[] { "n_hhiji_l", "n_hhiji_r" }.Select((name, side) => index.TryGetValue(name, out var helper) &&
                                                                                   skeleton.Bones[helper].Parent == chains[side].Mid ? helper : -1)];
            var count = skeleton.Bones.Length;
            source = new MotionTransform[count];
            shapedSource = new MotionTransform[count];
            Local = new MotionTransform[count];
            shaped = new MotionTransform[count];
            var parts = Enum.GetValues<ClipPart>().Length;
            at = new Vector3[parts][];
            normals = new Vector3[parts][];
            for (var part = 0; part < parts; part++)
                (at[part], normals[part]) = (new Vector3[rig.Count((ClipPart)part)], new Vector3[rig.Count((ClipPart)part)]);
            armAt = [new Vector3[ArmCount(0)], new Vector3[ArmCount(1)]];
            armNormals = [new Vector3[ArmCount(0)], new Vector3[ArmCount(1)]];
            sourceAt = [.. at.Select(points => new Vector3[points.Length])];
            sourceNormals = [.. at.Select(points => new Vector3[points.Length])];
            var below = new bool[2][];
            for (var side = 0; side < 2; side++)
            {
                below[side] = new bool[count];
                for (var b = 0; b < count; b++)
                    below[side][b] = b == chains[side].Root || skeleton.Bones[b].Parent is var parent and >= 0 && parent < b && below[side][parent];
            }
            follows = new bool[parts][];
            foreach (var part in ArmParts)
                follows[(int)part] = [rig.Rides(part, below[0]), rig.Rides(part, below[1])];
        }

        private static readonly ClipPart[] ArmParts = [ClipPart.PalmL, ClipPart.PalmR, ClipPart.ForearmL, ClipPart.ForearmR, ClipPart.UpperL, ClipPart.UpperR];

        private static ClipPart Palm(int side) => side == 0 ? ClipPart.PalmL : ClipPart.PalmR;
        private static ClipPart Forearm(int side) => side == 0 ? ClipPart.ForearmL : ClipPart.ForearmR;
        private static ClipPart Upper(int side) => side == 0 ? ClipPart.UpperL : ClipPart.UpperR;

        // The obstacles from the other arm for a side: its forearm, then its upper arm.
        private int ArmCount(int side) => rig.Count(Forearm(1 - side)) + rig.Count(Upper(1 - side));

        /// <summary>The bones a side's correction changes: its chain, its hand, its wrist helper and its elbow helper.</summary>
        public IEnumerable<int> Moves(int side)
        {
            foreach (var bone in chains[side].Bones)
                yield return bone;
            yield return chains[side].End;
            if (helpers[side] >= 0)
                yield return helpers[side];
            if (elbows[side] >= 0)
                yield return elbows[side];
        }

        /// <summary>Reads sample <paramref name="sample"/> as the clip has it, shaped, with no correction.</summary>
        public void Read(int sample)
        {
            for (var b = 0; b < source.Length; b++)
                source[b] = clip.Get(sample, b);
            sourcePosed = false;
            rig.Shape(source, shapedSource);
            modelSource = MotionEvaluator.ModelSpace(skeleton, shapedSource);
        }

        /// <summary>Every bone's shaped model rotation at sample <paramref name="sample"/> as the clip has it.</summary>
        public Quaternion[] Turns(int sample)
        {
            Read(sample);
            return [.. modelSource.Select(bone => bone.Rotation)];
        }

        /// <summary>
        /// Reads sample <paramref name="sample"/> (<see cref="Read"/>) and finds what its checks need: whether each side's palm and
        /// forearm come within <see cref="Reach"/> of the body, which then is posed, or within a surface's reach of the other arm,
        /// and whether the palms meet. Whether any check has something to test.
        /// </summary>
        public bool Load(int sample)
        {
            Read(sample);
            solvedSides[0] = solvedSides[1] = false;
            PoseArms();
            var (palmL, palmR) = (Ball(Palm(0)), Ball(Palm(1)));
            var any = false;
            for (var side = 0; side < 2; side++)
            {
                var mine = Ball(Palm(side), Forearm(side));
                var other = Ball(Forearm(1 - side), Upper(1 - side));
                nearBody[side] = (hands || forearms) && mine.Any && rig.Near(modelSource, mine.Centre, mine.Radius + Reach);
                // The arms' balls hold their points exactly, so a surface's reach leaves room for the corrections' moves.
                nearArm[side] = (hands || forearms) && mine.Any && other.Any && Meets(mine, other, ClipSurface.Radius);
                any |= nearBody[side] || nearArm[side];
            }
            nearHands = together && palmL.Any && palmR.Any && Meets(palmL, palmR, 0);
            if (nearBody[0] || nearBody[1])
            {
                if (bodies.TryGetValue(sample, out var known))
                {
                    known.At.CopyTo(at[(int)ClipPart.Body], 0);
                    known.Normals.CopyTo(normals[(int)ClipPart.Body], 0);
                }
                else
                {
                    rig.Pose(modelSource, ClipPart.Body, at[(int)ClipPart.Body], normals[(int)ClipPart.Body]);
                    // Within the pass's budget: past it, later samples are posed again, to the same points.
                    var bytes = 2L * at[(int)ClipPart.Body].Length * 12;
                    if (Keeping && keptBytes + bytes <= KeepBudget)
                    {
                        bodies[sample] = ([.. at[(int)ClipPart.Body]], [.. normals[(int)ClipPart.Body]]);
                        keptBytes += bytes;
                    }
                }
                body.Build(at[(int)ClipPart.Body], normals[(int)ClipPart.Body]);
                Unusable |= body.TooWide;
            }
            return any || nearHands;
        }

        /// <summary>
        /// The loaded sample (<see cref="Load"/>) with each side's wrist brought <paramref name="push"/> (model space) further and its
        /// arm turned <paramref name="swing"/> degrees about its shoulder-to-wrist line (as far as its bend lets it), each from the
        /// clip's own pose (<see cref="ClipArm.Solve"/>): the solved turns
        /// taken back to the clip's local pose (<see cref="ClipRig.Unshape"/>), the wrist helper following the hand's roll and the elbow
        /// helper its forearm (<see cref="NaturalJoints.ElbowFollow"/>), then shaped again. A side with neither isn't solved.
        /// </summary>
        public void Pose(ReadOnlySpan<Vector3> push, ReadOnlySpan<float> swing, bool arms = true)
        {
            source.CopyTo(Local, 0);
            solvedSides[0] = solvedSides[1] = false;
            if (push[0] == Vector3.Zero && push[1] == Vector3.Zero && swing[0] == 0 && swing[1] == 0)
            {
                shapedSource.CopyTo(shaped, 0);
                model = modelSource;
            }
            else
            {
                shapedSource.CopyTo(shaped, 0);
                var solved = modelSource.ToArray();
                for (var side = 0; side < 2; side++)
                {
                    if (push[side] == Vector3.Zero && swing[side] == 0)
                        continue;
                    solvedSides[side] = true;
                    var chain = chains[side];
                    ClipArm.Solve(skeleton, shaped, solved, chain, modelSource[chain.End].Position + push[side], swing[side]);
                    foreach (var bone in chain.Bones.Append(chain.End))
                        Local[bone] = Local[bone] with { Rotation = rig.Unshape(bone, shaped[bone].Rotation) };
                    if (helpers[side] is var helper and >= 0)
                        Local[helper] = Local[helper] with
                        {
                            Rotation = PoseEdits.HelperTurn(skeleton, chain.End, source[chain.End].Rotation, Local[chain.End].Rotation, source[helper].Rotation),
                        };
                    if (elbows[side] is var elbow and >= 0 && Local[chain.Mid].Rotation != source[chain.Mid].Rotation)
                        Local[elbow] = Local[elbow] with
                        {
                            Rotation = NaturalJoints.ElbowFollow(skeleton.Bones[chain.Mid].Reference.Rotation, skeleton.Bones[elbow].Reference.Rotation,
                                source[chain.Mid].Rotation, Local[chain.Mid].Rotation, source[elbow].Rotation),
                        };
                }
                rig.Shape(Local, shaped);
                model = MotionEvaluator.ModelSpace(skeleton, shaped);
            }
            if (arms)
                PoseArms();
            armsBuilt[0] = armsBuilt[1] = false;
        }

        /// <summary>
        /// Up to <paramref name="rounds"/> rounds on the loaded sample from <paramref name="push"/> and <paramref name="swing"/>: the
        /// palms out of each other and the body, solved, then the forearms swung clear, solved; until a round finds nothing, or
        /// changes nothing. After the first round a side is tested again only when it moved, or the other arm it may touch did.
        /// Adds what it finds to both. Whether a touch was left. With <paramref name="record"/> the first round's deepest touch goes
        /// to <see cref="Deepest"/>.
        /// </summary>
        public bool Settle(Span<Vector3> push, Span<float> swing, int rounds, bool record)
        {
            Owners[0] = Owners[1] = -1;
            strongest[0] = strongest[1] = 0;
            (Deepest, DeepestBone) = (float.NegativeInfinity, -1);
            Reached[0] = Reached[1] = float.NegativeInfinity;
            Pose(push, swing);
            Span<bool> test = [true, true];
            Span<bool> touching = [false, false];
            for (var round = 0; round < rounds; round++)
            {
                var first = record && round == 0;
                for (var side = 0; side < 2; side++)
                    if (test[side])
                        touching[side] = false;
                Span<Vector3> moves = [Vector3.Zero, Vector3.Zero];
                Palms(moves, first, test, touching);
                if (moves[0] != Vector3.Zero || moves[1] != Vector3.Zero)
                {
                    push[0] += moves[0];
                    push[1] += moves[1];
                    Pose(push, swing);
                }
                Span<float> swung = [swing[0], swing[1]];
                Forearms(push, swing, first, test, touching);
                if (!touching[0] && !touching[1])
                    return false;
                Span<bool> moved = [moves[0] != Vector3.Zero || swing[0] != swung[0], moves[1] != Vector3.Zero || swing[1] != swung[1]];
                if (!moved[0] && !moved[1])
                    return true;
                for (var side = 0; side < 2; side++)
                    test[side] = moved[side] || moved[1 - side] && (nearArm[side] || nearHands);
            }
            return true;
        }

        /// <summary>
        /// The palms' pushes on the current pose into <paramref name="moves"/> for the sides in <paramref name="test"/>: with Hands
        /// together, both hands half of what parts them, opposite ways; with Hands, each palm's deepest point onto the surface plus the
        /// gap along the surface's normal there. Marks each side touched in <paramref name="touching"/>.
        /// </summary>
        private void Palms(Span<Vector3> moves, bool record, ReadOnlySpan<bool> test, Span<bool> touching)
        {
            if (nearHands && (test[0] || test[1]))
            {
                // Each palm's points against the other palm: the deeper of the two parts them.
                palm.Build(at[(int)ClipPart.PalmR], normals[(int)ClipPart.PalmR]);
                Unusable |= palm.TooWide;
                var leftIn = DeepestHit(at[(int)ClipPart.PalmL], palm, Slack);
                palm.Build(at[(int)ClipPart.PalmL], normals[(int)ClipPart.PalmL]);
                Unusable |= palm.TooWide;
                var rightIn = DeepestHit(at[(int)ClipPart.PalmR], palm, Slack);
                var (into, hit) = leftIn is { } l && (rightIn is not { } r || l.Depth >= r.Depth) ? (0, leftIn) : (1, rightIn);
                if (hit is { } deepest)
                {
                    touching[0] = touching[1] = true;
                    var half = deepest.Normal * (deepest.Depth / 2);
                    moves[into] += half;
                    moves[1 - into] -= half;
                    Own(0, chains[1].End, half.Length());
                    Own(1, chains[0].End, half.Length());
                    if (record)
                        Note(deepest.Depth, chains[1 - into].End);
                }
            }
            if (!hands)
                return;
            for (var side = 0; side < 2; side++)
            {
                var points = at[(int)Palm(side)];
                if (!test[side] || points.Length == 0)
                    continue;
                // The deepest of the palm's points within the gap of the body or the other arm.
                var line = Slack - gap;
                var (hit, bone) = ((ClipHit?)null, -1);
                if (nearBody[side] && DeepestHit(points, body, line) is { } onBody)
                    (hit, bone) = (onBody, rig.Owner(ClipPart.Body, onBody.Nearest));
                if (nearArm[side] && DeepestHit(points, Arm(side), line) is { } onArm && (hit is not { } was || onArm.Depth > was.Depth))
                    (hit, bone) = (onArm, ArmOwner(side, onArm.Nearest));
                if (hit is not { } deepest)
                    continue;
                touching[side] = true;
                var move = deepest.Normal * (deepest.Depth + gap);
                moves[side] += move;
                Own(side, bone, move.Length());
                if (record)
                    Note(deepest.Depth, bone);
            }
        }

        /// <summary>
        /// With Forearms, each forearm inside the body or the other arm, or nearer it than the gap, swung about its shoulder-to-wrist
        /// line: the smallest swing either way, up to the most its bend allows (<see cref="ClipArm.MostSwing"/>) in steps of the same
        /// share of <see cref="SwingStep"/>, that clears it by the gap, halved back toward the step before (<see cref="Halvings"/>), each
        /// read as the solve turns the arm whole about the line (<see cref="Carried"/>), the preferred way first (with a <see cref="Lock"/>, every swing its way first, the other way only to clear); none clearing, the one leaving it least deep
        /// (its way only, when locked), if shallower than none by <see cref="Better"/>. Only the sides in <paramref name="test"/>, each
        /// marked in <paramref name="touching"/> when its forearm touched. Solves again when a swing changed.
        /// </summary>
        private void Forearms(ReadOnlySpan<Vector3> push, Span<float> swing, bool record, ReadOnlySpan<bool> test, Span<bool> touching)
        {
            if (!forearms)
                return;
            var swung = false;
            for (var side = 0; side < 2; side++)
            {
                if (!test[side] || at[(int)Forearm(side)].Length == 0 || !nearBody[side] && !nearArm[side])
                    continue;
                var (now, bone) = ForearmDepth(side, Quaternion.Identity, Vector3.Zero, Vector3.Zero, float.PositiveInfinity);
                if (now <= Edge)
                    continue;
                touching[side] = true;
                if (record)
                {
                    Note(now, bone);
                    Reached[side] = now;
                }
                var chain = chains[side];
                var pivot = model[chain.Root].Position;
                var line = model[chain.End].Position - pivot;
                if (line.LengthSquared() < 1e-12f)
                    continue;
                // A swing read as ClipArm.Solve turns the arm (Carried): whole about the shoulder-to-wrist line, the elbow staying a hinge
                // (user ruling 2026-12-09). Swings are real degrees of that turn, each sample's no more than its bend lets it
                // (ClipArm.MostSwing): its search steps the same share of its most, so a nearly straight forearm's candidates all do
                // next to nothing, and a straight one has none.
                var elbow = model[chain.Mid].Position;
                var wrist = model[chain.End].Position;
                var most = ClipArm.MostSwing(pivot, elbow, wrist);
                // A swing offered by a better bent sample, or kept from before a push straightened the arm: the pose has only this much.
                swing[side] = Math.Clamp(swing[side], -most, most);
                if (most < 1e-3f)
                    continue;
                var step = SwingStep * most / MaxSwing;
                (Quaternion Turn, Vector3 To) Turned(float degrees) => Carried(pivot, elbow, wrist, degrees)!.Value;
                var (best, deepest) = (0f, now);
                // Unlocked, both ways by size, the preferred way first. Locked, every swing its way, then the other way's only if one clears.
                var locked = Lock[side];
                var cleared = false;
                for (var pass = 0; pass < (locked != 0 ? 2 : 1) && !cleared; pass++)
                    for (var k = 1; k * SwingStep <= MaxSwing + 1e-3f && !cleared; k++)
                        for (var way = 0; way < (locked != 0 ? 1 : 2) && !cleared; way++)
                        {
                            var sign = locked != 0 ? (pass == 0 ? locked : -locked) : way == 0 ? Prefer[side] : -Prefer[side];
                            var angle = sign * k * step;
                            if (MathF.Abs(swing[side] + angle) > most + 1e-3f)
                                continue;
                            // A candidate stops being read once it can't beat the best so far; one that clears is read whole.
                            var fallback = locked == 0 || pass == 0;
                            var stop = fallback ? MathF.Max(deepest - Better, Edge) : Edge;
                            var carried = Turned(angle);
                            var (depth, _) = ForearmDepth(side, carried.Turn, elbow, carried.To, stop);
                            if (depth <= Edge)
                            {
                                // The smallest swing that clears, between the step before (which didn't) and this one: a forearm a little
                                // deeper swings a little further, rather than a whole step more on some samples.
                                var (misses, clears) = (sign * (k - 1) * step, angle);
                                for (var halve = 0; halve < Halvings; halve++)
                                {
                                    var mid = (misses + clears) / 2;
                                    var halfway = Turned(mid);
                                    if (ForearmDepth(side, halfway.Turn, elbow, halfway.To, Edge).Depth <= Edge)
                                        clears = mid;
                                    else
                                        misses = mid;
                                }
                                (best, deepest, cleared) = (clears, depth, true);
                            }
                            else if (fallback && depth < deepest - Better)
                                (best, deepest) = (angle, depth);
                        }
                if (best == 0)
                    continue;
                swing[side] += best;
                swung = true;
            }
            if (swung)
                Pose(push, swing);
        }

        /// <summary>
        /// The deepest a side's forearm points lie in the body or the other arm, moved from <paramref name="from"/> to
        /// <paramref name="to"/> and turned by <paramref name="turn"/> about it, and the bone of the surface there; stops early once past
        /// <paramref name="stop"/>.
        /// </summary>
        private (float Depth, int Bone) ForearmDepth(int side, Quaternion turn, Vector3 from, Vector3 to, float stop)
        {
            var (deepest, bone) = (float.NegativeInfinity, -1);
            var points = at[(int)Forearm(side)];
            var (centre, radius) = Bound(points, turn, from, to);
            var still = turn == Quaternion.Identity && from == to;
            var onBodyToo = nearBody[side] && body.Reaches(centre, radius);
            var surface = nearArm[side] && Arm(side) is var arm && arm.Reaches(centre, radius) ? arm : null;
            (bodyCover.Count, armCover.Count) = (0, 0);
            foreach (var point in points)
            {
                var query = still ? point : to + Vector3.Transform(point - from, turn);
                if (onBodyToo && !bodyCover.Holds(query))
                {
                    var onBody = body.Probe(query);
                    bodyCover.Add(query, onBody, Edge);
                    if (onBody is { Contact: not ClipContact.Unsure, Nearest: >= 0 } && onBody.Depth > deepest)
                        (deepest, bone) = (onBody.Depth, onBody.Nearest);
                }
                if (surface != null && !armCover.Holds(query))
                {
                    var onArm = surface.Probe(query);
                    armCover.Add(query, onArm, Edge);
                    if (onArm is { Contact: not ClipContact.Unsure, Nearest: >= 0 } && onArm.Depth > deepest)
                        (deepest, bone) = (onArm.Depth, -2 - onArm.Nearest);
                }
                if (deepest > stop)
                    break;
            }
            // The arm's points are kept apart from the body's as -2 - their index until here.
            return (deepest, bone >= 0 ? rig.Owner(ClipPart.Body, bone) : bone == -1 ? -1 : ArmOwner(side, -2 - bone));
        }

        /// <summary>
        /// The ball round <paramref name="points"/> moved from <paramref name="from"/> to <paramref name="to"/> and turned by
        /// <paramref name="turn"/> about it: their mean and the farthest from it.
        /// </summary>
        private static (Vector3 Centre, float Radius) Bound(Vector3[] points, Quaternion turn, Vector3 from, Vector3 to)
        {
            if (points.Length == 0)
                return (Vector3.Zero, 0);
            var sum = Vector3.Zero;
            foreach (var point in points)
                sum += point;
            var centre = sum / points.Length;
            var radius = 0f;
            foreach (var point in points)
                radius = MathF.Max(radius, Vector3.Distance(point, centre));
            return (turn == Quaternion.Identity && from == to ? centre : to + Vector3.Transform(centre - from, turn), radius);
        }

        /// <summary>The deepest probe of <paramref name="points"/> against <paramref name="surface"/> past <paramref name="line"/>; not unsure, with points near. Null for none.</summary>
        private ClipHit? DeepestHit(Vector3[] points, Obstacle surface, float line)
        {
            ClipHit? deepest = null;
            var (centre, radius) = Bound(points, Quaternion.Identity, Vector3.Zero, Vector3.Zero);
            if (!surface.Reaches(centre, radius))
                return null;
            bodyCover.Count = 0;
            foreach (var point in points)
            {
                if (bodyCover.Holds(point))
                    continue;
                var hit = surface.Probe(point);
                bodyCover.Add(point, hit, line);
                if (hit is { Contact: not ClipContact.Unsure, Nearest: >= 0 } && hit.Depth > line && (deepest is not { } was || hit.Depth > was.Depth))
                    deepest = hit;
            }
            return deepest;
        }

        /// <summary>
        /// A <see cref="ClipSurface"/> with a grid of half its reach over its points' box, each cell marking whether a point lies in it.
        /// A query with no marked cell whose box comes within <see cref="ClipSurface.Radius"/> of it has no point within reach, so its
        /// probe is answered as the surface answers it, outside with nothing near, unread. A box too large for <see cref="MostCells"/>
        /// cells (a body that can't be right) builds no grid and is <see cref="TooWide"/>.
        /// </summary>
        internal sealed class Obstacle
        {
            /// <summary>The most cells a grid may take: 5 cm cells over a box of about 5 m a side.</summary>
            public const long MostCells = 1 << 20;

            private const float Size = ClipSurface.Radius / 2;
            // Cells this far each way can hold a point within reach; a bound shortened by Room for float rounding.
            private const int Around = 3;
            private const float Room = 1e-4f;
            private static readonly ClipHit Nothing = new(ClipContact.Outside, 0, Vector3.Zero, -1);
            private readonly ClipSurface surface = new();
            private bool[] filled = [];
            private (int X, int Y, int Z) origin, size;

            /// <summary>Whether the last build's points spread too far for a grid; it then answers nothing.</summary>
            public bool TooWide { get; private set; }

            public void Build(ReadOnlySpan<Vector3> points, ReadOnlySpan<Vector3> normals)
            {
                TooWide = false;
                size = (0, 0, 0);
                var (low, high) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
                foreach (var point in points)
                    if (float.IsFinite(point.X + point.Y + point.Z))
                        (low, high) = (Vector3.Min(low, point), Vector3.Max(high, point));
                if (low.X > high.X)
                {
                    surface.Build(points, normals);
                    return;
                }
                var extent = (high - low) / Size + Vector3.One;
                if ((double)extent.X * extent.Y * extent.Z > MostCells)
                {
                    TooWide = true;
                    return;
                }
                surface.Build(points, normals);
                origin = (Cell(low.X), Cell(low.Y), Cell(low.Z));
                size = (Cell(high.X) + 1 - origin.X, Cell(high.Y) + 1 - origin.Y, Cell(high.Z) + 1 - origin.Z);
                var count = size.X * size.Y * size.Z;
                if (filled.Length < count)
                    filled = new bool[count];
                Array.Clear(filled, 0, count);
                foreach (var point in points)
                    if (float.IsFinite(point.X + point.Y + point.Z))
                        filled[At(Cell(point.X) - origin.X, Cell(point.Y) - origin.Y, Cell(point.Z) - origin.Z)] = true;
            }

            public ClipHit Probe(Vector3 query) => Reaches(query, 0) ? surface.Probe(query) : Nothing;

            /// <summary>Whether a marked cell's box comes within <paramref name="radius"/> plus the surface's reach of <paramref name="centre"/>.</summary>
            public bool Reaches(Vector3 centre, float radius)
            {
                if (size.X == 0 || !float.IsFinite(centre.X + centre.Y + centre.Z + radius))
                    return false;
                var reach = radius + ClipSurface.Radius;
                var around = Around + (int)MathF.Ceiling(radius / Size);
                var (cx, cy, cz) = (Cell(centre.X) - origin.X, Cell(centre.Y) - origin.Y, Cell(centre.Z) - origin.Z);
                for (var x = Math.Max(0, cx - around); x <= Math.Min(size.X - 1, cx + around); x++)
                {
                    var gx = Gap(centre.X, origin.X + x);
                    if (gx > reach)
                        continue;
                    for (var y = Math.Max(0, cy - around); y <= Math.Min(size.Y - 1, cy + around); y++)
                    {
                        var gy = Gap(centre.Y, origin.Y + y);
                        if (gx * gx + gy * gy > reach * reach)
                            continue;
                        for (var z = Math.Max(0, cz - around); z <= Math.Min(size.Z - 1, cz + around); z++)
                        {
                            var gz = Gap(centre.Z, origin.Z + z);
                            if (gx * gx + gy * gy + gz * gz <= reach * reach && filled[At(x, y, z)])
                                return true;
                        }
                    }
                }
                return false;
            }

            /// <summary>How far <paramref name="value"/> lies outside cell <paramref name="cell"/> along one axis, less <see cref="Room"/>, at least 0.</summary>
            private static float Gap(float value, int cell) => MathF.Max(0, MathF.Max(cell * Size - value, value - (cell + 1) * Size) - Room);

            private int At(int x, int y, int z) => (x * size.Y + y) * size.Z + z;

            // Non-finite values land far off every grid.
            private static int Cell(float value) => float.IsFinite(value) ? (int)Math.Clamp(MathF.Floor(value / Size), -1e8f, 1e8f) : int.MinValue / 4;
        }
        private readonly Cover bodyCover = new(), armCover = new();
        /// <summary>
        /// Probed points clear of a line, each with how far round it no point reaches the line: a point's depth changes by about the
        /// distance it moves at most, so a point within that reach is clear without a probe of its own, and the deepest point past the
        /// line is always probed. A probe with no surface point near, or an unsure one, vouches for nothing: deep in the body a point can
        /// be that far from every surface point. Off while <see cref="Covering"/> is false.
        /// </summary>
        private sealed class Cover
        {
            // The share of a reach trusted and the least reach worth keeping; at most 64 points are kept.
            private const float Share = .9f, Least = .005f;
            private readonly (Vector3 At, float Reach)[] clear = new (Vector3, float)[64];

            public int Count;

            public bool Holds(Vector3 point)
            {
                if (!Covering)
                    return false;
                for (var i = 0; i < Count; i++)
                    if (Vector3.DistanceSquared(point, clear[i].At) < clear[i].Reach * clear[i].Reach)
                        return true;
                return false;
            }

            public void Add(Vector3 point, ClipHit hit, float line)
            {
                if (Count == clear.Length || hit.Nearest < 0 || hit.Contact == ClipContact.Unsure)
                    return;
                var reach = (line - hit.Depth) * Share;
                if (reach > Least)
                    clear[Count++] = (point, reach);
            }
        }

        /// <summary>A side's other arm as a surface, built on first use after each pose.</summary>
        private Obstacle Arm(int side)
        {
            if (armsBuilt[side])
                return arms[side];
            var forearm = at[(int)Forearm(1 - side)];
            forearm.CopyTo(armAt[side], 0);
            normals[(int)Forearm(1 - side)].CopyTo(armNormals[side], 0);
            at[(int)Upper(1 - side)].CopyTo(armAt[side], forearm.Length);
            normals[(int)Upper(1 - side)].CopyTo(armNormals[side], forearm.Length);
            arms[side].Build(armAt[side], armNormals[side]);
            Unusable |= arms[side].TooWide;
            armsBuilt[side] = true;
            return arms[side];
        }

        /// <summary>The bone a point of a side's other-arm surface rides most.</summary>
        private int ArmOwner(int side, int point)
        {
            var forearm = rig.Count(Forearm(1 - side));
            return point < forearm ? rig.Owner(Forearm(1 - side), point) : rig.Owner(Upper(1 - side), point - forearm);
        }

        private void Own(int side, int bone, float size)
        {
            if (size <= strongest[side])
                return;
            strongest[side] = size;
            Owners[side] = bone;
        }

        private void Note(float depth, int bone)
        {
            if (depth > Deepest)
                (Deepest, DeepestBone) = (depth, bone);
        }

        /// <summary>
        /// The arm parts on the current pose: posed again where a solved side moves a bone they ride, the rest copied from the sample as
        /// the clip has it (the same transforms give the same points).
        /// </summary>
        private void PoseArms()
        {
            if (!sourcePosed)
            {
                foreach (var part in ArmParts)
                    rig.Pose(modelSource, part, sourceAt[(int)part], sourceNormals[(int)part]);
                sourcePosed = true;
            }
            foreach (var part in ArmParts)
            {
                var p = (int)part;
                if (solvedSides[0] && follows[p][0] || solvedSides[1] && follows[p][1])
                    rig.Pose(model, part, at[p], normals[p]);
                else
                {
                    sourceAt[p].CopyTo(at[p], 0);
                    sourceNormals[p].CopyTo(normals[p], 0);
                }
            }
        }

        /// <summary>The ball around the posed points of <paramref name="parts"/>: their mean and the farthest from it.</summary>
        private (bool Any, Vector3 Centre, float Radius) Ball(params ClipPart[] parts)
        {
            var (sum, count) = (Vector3.Zero, 0);
            foreach (var part in parts)
                foreach (var point in at[(int)part])
                {
                    sum += point;
                    count++;
                }
            if (count == 0)
                return (false, Vector3.Zero, 0);
            var centre = sum / count;
            var radius = 0f;
            foreach (var part in parts)
                foreach (var point in at[(int)part])
                    radius = MathF.Max(radius, Vector3.Distance(point, centre));
            return (true, centre, radius);
        }

        private static bool Meets((bool Any, Vector3 Centre, float Radius) a, (bool Any, Vector3 Centre, float Radius) b, float margin) =>
            Vector3.Distance(a.Centre, b.Centre) <= a.Radius + b.Radius + margin;
    }
}
