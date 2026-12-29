using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// How a balance layer keeps the body's weight over the feet: along the character's X (<paramref name="Sideways"/>) and Z
/// (<paramref name="FrontBack"/>), the hips' move averaged over <paramref name="Smooth"/> frames and at most
/// <paramref name="MaxShift"/> metres, a foot counting as down up to <paramref name="Sensitivity"/>'s height over the floor.
/// </summary>
internal sealed record MotionBalance(bool Sideways = true, bool FrontBack = true, int Smooth = 6, PinSensitivity Sensitivity = PinSensitivity.Normal,
    float MaxShift = 0.15f);

/// <summary>
/// Balance layers: their settings checked, the body's centre of mass, what the body stands on, and the hips moved where its weight
/// would fall off that, the feet on the floor held. A balanced pose stays as it is. Pure managed code: the bake and Live use it alike.
/// </summary>
internal static class MotionBalances
{
    /// <summary>The widest smoothing (frames), and the least and most the hips may move (metres).</summary>
    public const int MaxSmooth = 30;
    public const float MinShift = 0.01f, MaxShiftLimit = 0.5f;

    /// <summary>
    /// The body's segments by bone name: the bone, the bone its segment ends at (null: the bone's own position) and its share of
    /// the body's mass, after Dempster. A segment's centre is halfway along it.
    /// </summary>
    private static readonly (string Bone, string? End, float Share)[] Segments =
    [
        (PinChains.Head, null, .081f),
        ("j_sebo_c", "j_kubi", .150f),
        ("j_sebo_b", "j_sebo_c", .140f),
        (HipSolver.BackBase, "j_sebo_b", .130f),
        (PinChains.Hips, null, .142f),
        ("j_ude_a_l", "j_ude_b_l", .028f), ("j_ude_a_r", "j_ude_b_r", .028f),
        ("j_ude_b_l", "j_te_l", .016f), ("j_ude_b_r", "j_te_r", .016f),
        ("j_te_l", null, .006f), ("j_te_r", null, .006f),
        ("j_asi_a_l", "j_asi_c_l", .100f), ("j_asi_a_r", "j_asi_c_r", .100f),
        ("j_asi_c_l", PinChains.FootL, .0465f), ("j_asi_c_r", PinChains.FootR, .0465f),
        (PinChains.FootL, null, .0145f), (PinChains.FootR, null, .0145f),
    ];

    /// <summary>The bones a balance layer changes: the hips, the back they carry, and each leg's thigh, knee and foot.</summary>
    public static readonly ImmutableArray<string> Moved =
        [PinChains.Hips, HipSolver.BackBase, "j_asi_a_l", "j_asi_b_l", PinChains.FootL, "j_asi_a_r", "j_asi_b_r", PinChains.FootR];

    /// <summary>Throws <see cref="InvalidDataException"/> when a setting is out of range; <paramref name="name"/> names the layer.</summary>
    public static void Validate(MotionBalance balance, string name)
    {
        if (balance.Smooth is < 0 or > MaxSmooth || !float.IsFinite(balance.MaxShift) || balance.MaxShift < MinShift || balance.MaxShift > MaxShiftLimit ||
            !Enum.IsDefined(balance.Sensitivity))
            throw new InvalidDataException($"{name} has a balance setting out of range.");
    }

    /// <summary>Whether a skeleton has what a balance works on: the hips and both feet.</summary>
    public static bool HasBones(IReadOnlyDictionary<string, int> index) =>
        index.ContainsKey(PinChains.Hips) && index.ContainsKey(PinChains.FootL) && index.ContainsKey(PinChains.FootR);

    /// <summary>
    /// The body's centre of mass in model space: the segments' centres weighed by their shares. A segment whose bones the skeleton
    /// lacks is left out and the rest share its weight. Null without any of them.
    /// </summary>
    public static Vector3? Centre(SkeletonDescription skeleton, ReadOnlySpan<MotionTransform> model, Dictionary<string, int> index)
    {
        var sum = Vector3.Zero;
        var total = 0f;
        foreach (var (bone, endBone, share) in Segments)
        {
            if (!index.TryGetValue(bone, out var b) || b >= model.Length)
                continue;
            var at = model[b].Position;
            if (endBone != null)
            {
                if (!index.TryGetValue(endBone, out var e) || e >= model.Length)
                    continue;
                at = (at + model[e].Position) / 2;
            }
            sum += at * share;
            total += share;
        }
        return total > 0 ? sum / total : null;
    }

    /// <summary>
    /// Where each foot is down over the samples inside the layer while the body stands on its feet, in the motion as
    /// <paramref name="clip"/> has it. Null without a balance, without the hips or a foot, or with no sample in the layer.
    /// </summary>
    public static (PlantedPath Left, PlantedPath Right)? Support(MotionClip clip, MotionLayer layer, Dictionary<string, int> index)
    {
        if (layer.Balance is not { } balance || !HasBones(index) || clip.Samples < 2)
            return null;
        var end = clip.Frame(clip.Samples - 1);
        if (Span(clip, layer, end) is not ({ } span))
            return null;
        var stance = new Stance(clip.Skeleton, index, balance, Models(clip, CancellationToken.None), span.First, span.Last);
        var wraps = MotionEvaluator.Wraps(layer, clip.Loops ? end : 0);
        PlantedPath Path(bool left) => Runs(i => stance.Stands(i) && stance.Down(i, left), clip.Samples, span.First, span.Last, wraps);
        return (Path(true), Path(false));
    }

    /// <summary>
    /// Moves the hips over the samples inside the layer where the body would fall over, and only as far as it takes. The body
    /// stands on the soles that touch the floor (<see cref="Stance"/>), and its weight, momentum counted
    /// (<see cref="Weights"/>), belongs over them: a sample whose weight is over them asks for nothing, nor does one in a jump or
    /// one where the body sits, kneels or lies. A shift of the body moves its weight by the shift less what its own speeding up
    /// throws back, so the shifts that bring every sample's weight just over the soles are the excesses spread by
    /// <see cref="Spread"/>, which starts moving before a step as a person does. They run along the floor and on the ticked axes
    /// only, reach the balance's Max shift at most, are averaged on a tent over Smooth frames (narrowing at the layer's edges,
    /// round the seam on a loop the layer covers) and scaled by the layer's weight. <see cref="HipSolver"/> then bends the legs: a
    /// foot on the floor keeps its own path, the hips dipping where a straight leg wouldn't reach it, one that lifts rides more and more with the hips. Every value is read from the
    /// motion before the layer. A skeleton without the hips or a foot is left alone. With <paramref name="hipsOnHara"/>
    /// <see cref="MotionEvaluator.Apply"/> moves the hips' move onto <c>n_hara</c> after this layer, which carries the back too, so the
    /// back keeps its own position.
    /// </summary>
    internal static void Apply(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float loop, float end, bool hipsOnHara, CancellationToken token)
    {
        if (layer.Balance is not { } balance || clip.Samples < 2 || !HasBones(index) || Span(clip, layer, end) is not ({ } span))
            return;
        var (first, last) = span;
        var step = clip.Frame(1) - clip.Frame(0);
        if (step <= 0)
            return;
        var skeleton = clip.Skeleton;
        var models = Models(clip, token);
        var stance = new Stance(skeleton, index, balance, models, first, last);
        var centres = new Vector3[clip.Samples];
        for (var i = 0; i < clip.Samples; i++)
            centres[i] = Centre(skeleton, models[i], index)!.Value;
        var wraps = MotionEvaluator.Wraps(layer, loop);
        var seconds = step / TimelineDocument.Fps;
        var weight = Weights(centres, stance.Floor, seconds, wraps);

        // How far each sample's weight is off the soles, before the shifts are spread.
        var excess = new Vector3[clip.Samples];
        var height = 0f;
        var standing = 0;
        var any = false;
        for (var i = first; i <= last; i++)
        {
            if ((i & 15) == 0)
                token.ThrowIfCancellationRequested();
            if (!stance.Stands(i))
                continue;
            height += centres[i].Y - stance.Floor;
            standing++;
            var off = Along(stance.Nearest(i, weight[i]) - weight[i], balance);
            if (off.Length() > balance.MaxShift)
                off *= balance.MaxShift / off.Length();
            excess[i] = off;
            any |= off.LengthSquared() > 1e-8f;
        }
        if (!any)
            return;
        var shifts = Spread(excess, first, last, MathF.Sqrt(Math.Max(height / standing, .1f) / Gravity) / seconds, wraps);
        shifts = Smoothed(shifts, first, last, (int)MathF.Floor(balance.Smooth / 2f / step + 1e-4f), wraps);

        // A layer narrower than the clip eases its shift in and out at its edges.
        var ease = Math.Max(1, (int)MathF.Round(EdgeFrames / step));
        float Edge(int i) => AnimationPoseRules.SmoothStep(Math.Clamp(Math.Min(first == 0 ? 1 : (float)(i - first) / ease,
            last == clip.Samples - 1 ? 1 : (float)(last - i) / ease), 0, 1));

        int hips = index[PinChains.Hips], left = index[PinChains.FootL], right = index[PinChains.FootR];
        var anchors = HipSolver.Anchors(skeleton, [PinChains.FootL, PinChains.FootR]);
        var buffers = new SolveBuffers(clip.Bones);
        var changed = new SortedSet<int>(HipSolver.Turned(anchors.AsSpan())) { hips };
        // On n_hara the hips' move carries the back once more after this layer, so the back keeps its own position.
        if (HipSolver.Carried(skeleton) is var carried and >= 0 && !hipsOnHara)
            changed.Add(carried);
        for (var i = first; i <= last; i++)
        {
            if ((i & 15) == 0)
                token.ThrowIfCancellationRequested();
            var shift = shifts[i] * MotionEvaluator.Weight(layer, clip.Frame(i), end) * Edge(i);
            if (shift.LengthSquared() < 1e-10f)
                continue;
            float holdLeft = stance.Hold(i, true), holdRight = stance.Hold(i, false);
            var local = Local(clip, i);
            var before = models[i];
            // The hips dip by what a straight leg needs to still reach its foot, or the foot would slip along.
            Vector3 Lowered(Vector3 along)
            {
                var drop = 0f;
                foreach (var anchor in anchors)
                    drop = Math.Max(drop, Drop(before, anchor, along) * (anchor.Bone == left ? holdLeft : holdRight));
                return along with { Y = -drop };
            }
            // The held legs stay behind, so the hips move a little farther than the centre of mass.
            var move = shift;
            for (var pass = 0; pass < 2; pass++)
            {
                var solved = Solved(buffers, skeleton, local, before, hips, Lowered(move), anchors, left, right, holdLeft, holdRight).Model;
                move += Along(centres[i] + shift - Centre(skeleton, solved, index)!.Value, balance);
            }
            if (move.Length() > balance.MaxShift)
                move *= balance.MaxShift / move.Length();
            var after = Solved(buffers, skeleton, local, before, hips, Lowered(move), anchors, left, right, holdLeft, holdRight).Local;
            foreach (var b in changed)
                if (after[b] != local[b])
                    clip.Set(i, b, after[b]);
        }
    }

    /// <summary>
    /// How far the hips have to come down, moved <paramref name="along"/> the floor, for a leg to reach its foot where it was: to the
    /// leg's soft reach, or as long as the pose had it when that is longer. None for a leg bent enough.
    /// </summary>
    private static float Drop(MotionTransform[] model, HipAnchor leg, Vector3 along)
    {
        var line = model[leg.Chain.Root].Position - model[leg.Bone].Position;
        var reach = Math.Max(line.Length(), PinSolver.SoftReach(model, leg.Chain));
        var flat = new Vector2(line.X + along.X, line.Z + along.Z).LengthSquared();
        return Math.Max(0, line.Y - MathF.Sqrt(Math.Max(0, reach * reach - flat)));
    }

    private const float Gravity = 9.81f;

    /// <summary>Timeline frames a layer narrower than the clip eases its shift over at each edge.</summary>
    private const float EdgeFrames = 8;

    /// <summary>
    /// Where the body's weight presses on the floor at each sample (the zero moment point, Y 0): under the centre of mass, less its
    /// height over gravity times its acceleration, so a dancer swinging back over the feet isn't off them. The acceleration is read
    /// over about a tenth of a second, round the seam on a loop that closes, and is none where the clip ends.
    /// </summary>
    private static Vector3[] Weights(Vector3[] centres, float floor, float seconds, bool wraps)
    {
        var period = centres.Length - 1;
        var reach = Math.Max(1, (int)MathF.Round(.05f / seconds));
        wraps &= period > 2 * reach && Vector3.Distance(centres[0], centres[period]) < PinPlanting.SeamGap;
        var points = new Vector3[centres.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var speeding = Vector3.Zero;
            if (wraps || i >= reach && i + reach <= period)
            {
                int behind = wraps ? (i - reach + period) % period : i - reach, ahead = wraps ? (i + reach) % period : i + reach;
                speeding = (centres[ahead] - 2 * centres[i] + centres[behind]) / (reach * seconds * reach * seconds);
            }
            // A body dropping almost freely presses on nothing; its lever stays bounded.
            var lever = (centres[i].Y - floor) / Math.Max(Gravity + speeding.Y, Gravity / 3);
            points[i] = new Vector3(centres[i].X - lever * speeding.X, 0, centres[i].Z - lever * speeding.Z);
        }
        return points;
    }

    /// <summary>
    /// The shifts whose weight moves by <paramref name="excess"/> at each sample: d - t² d'' = excess, with t the time in samples
    /// (<paramref name="time"/>) a body its height falls in, solved by a kernel falling off by e each t. The first and last sample's
    /// excess goes on past a clip's end, none past a narrower layer's edge, and a loop reads round its seam.
    /// </summary>
    private static Vector3[] Spread(Vector3[] excess, int first, int last, float time, bool wraps)
    {
        var period = excess.Length - 1;
        var reach = (int)MathF.Ceiling(time * 7);
        var kernel = new float[reach + 1];
        var total = 0f;
        for (var k = 0; k <= reach; k++)
        {
            kernel[k] = MathF.Exp(-k / time);
            total += k == 0 ? kernel[k] : 2 * kernel[k];
        }
        var shifts = new Vector3[excess.Length];
        for (var i = first; i <= last; i++)
        {
            var sum = Vector3.Zero;
            for (var k = -reach; k <= reach; k++)
                sum += kernel[Math.Abs(k)] * excess[wraps ? ((i + k) % period + period) % period : Math.Clamp(i + k, 0, period)];
            shifts[i] = sum / total;
        }
        return shifts;
    }

    /// <summary>
    /// What the body stands on at each sample. A foot is down while its heel or ball is as near the floor as the balance's sensitivity
    /// allows, whether it stands still, turns or slides; the floor is the lowest either sole gets inside the layer. Sizes go by the
    /// skeleton's hip height, so a Lalafell's soles are smaller.
    /// </summary>
    private sealed class Stance
    {
        // On a body whose hips stand 1.07 m high (a male Midlander): how far the sole goes behind the heel's point, past the ball's
        // and to each side, less a finger's width so the weight ends inside it; and how far a foot lifts until it rides with the hips.
        private const float MeasuredHips = 1.07f, Behind = .03f, Ahead = .05f, Beside = .03f, RideHeight = .12f;

        // The body rests on more than its feet with the hips this low (a share of their standing height), or a knee or hand this near the floor.
        private const float LowHips = .35f, LowKnee = .11f, LowHand = .07f;

        // Thighs that drop less than this share of their length are level: a seat's, where the weight is off the feet.
        private const float LevelThigh = .5f;

        private readonly MotionTransform[][] models;
        private readonly FootSole leftSole, rightSole;
        private readonly int left, right, hips;
        private readonly (int Thigh, int Knee) leftLeg, rightLeg;
        private readonly int[] hands;
        private readonly float size, standingHips, lift;
        private readonly bool[] stands;

        public Stance(SkeletonDescription skeleton, Dictionary<string, int> index, MotionBalance balance, MotionTransform[][] models, int first, int last)
        {
            this.models = models;
            (hips, left, right) = (index[PinChains.Hips], index[PinChains.FootL], index[PinChains.FootR]);
            (leftSole, rightSole) = (PinPlanting.Sole(skeleton, left)!.Value, PinPlanting.Sole(skeleton, right)!.Value);
            int Bone(string name) => index.GetValueOrDefault(name, -1);
            (leftLeg, rightLeg) = ((Bone("j_asi_a_l"), Bone("j_asi_b_l")), (Bone("j_asi_a_r"), Bone("j_asi_b_r")));
            hands = [.. new[] { Bone("j_te_l"), Bone("j_te_r") }.Where(b => b >= 0)];
            standingHips = MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))])[hips].Position.Y;
            size = Math.Max(standingHips, .1f) / MeasuredHips;
            lift = PinPlanting.Limits(balance.Sensitivity).Height * size;
            Floor = float.MaxValue;
            for (var i = first; i <= last; i++)
                Floor = Math.Min(Floor, Math.Min(Low(i, true), Low(i, false)));
            stands = new bool[models.Length];
            for (var i = first; i <= last; i++)
                stands[i] = (Down(i, true) || Down(i, false)) && !Rests(i);
        }

        /// <summary>The height of the floor.</summary>
        public float Floor { get; }

        /// <summary>Whether the body stands on its feet at <paramref name="sample"/>: false in a jump, and while it sits, kneels or lies.</summary>
        public bool Stands(int sample) => stands[sample];

        /// <summary>Whether a foot touches the floor.</summary>
        public bool Down(int sample, bool leftFoot) => Low(sample, leftFoot) - Floor < lift;

        /// <summary>How far a foot keeps its own path as the hips move: whole on the floor, less the higher it is, none once it is well off.</summary>
        public float Hold(int sample, bool leftFoot) =>
            1 - AnimationPoseRules.SmoothStep(Math.Clamp((Low(sample, leftFoot) - Floor - lift) / (RideHeight * size), 0, 1));

        /// <summary><paramref name="point"/> itself while it is over the soles that touch the floor, else the nearest spot that is, at Y 0.</summary>
        public Vector3 Nearest(int sample, Vector3 point)
        {
            var hull = Hull(sample);
            var at = new Vector2(point.X, point.Z);
            var inside = true;
            var best = at;
            var nearest = float.MaxValue;
            for (var i = 0; i < hull.Count; i++)
            {
                var from = hull[i];
                var side = hull[(i + 1) % hull.Count] - from;
                inside &= Cross(side, at - from) >= 0;
                var spot = from + side * Math.Clamp(Vector2.Dot(at - from, side) / side.LengthSquared(), 0, 1);
                if (Vector2.DistanceSquared(spot, at) is var distance && distance < nearest)
                    (nearest, best) = (distance, spot);
            }
            return inside ? point : new Vector3(best.X, 0, best.Y);
        }

        private bool Rests(int sample)
        {
            var model = models[sample];
            float High(int bone) => model[bone].Position.Y - Floor;
            if (High(hips) < LowHips * standingHips || hands.Any(hand => High(hand) < LowHand * size))
                return true;
            // A leg without its thigh or knee says nothing.
            bool Leg((int Thigh, int Knee) leg, Func<int, int, bool> found, bool missing) => leg.Thigh < 0 || leg.Knee < 0 ? missing : found(leg.Thigh, leg.Knee);
            bool Kneels(int thigh, int knee) => High(knee) < LowKnee * size;
            bool Level(int thigh, int knee) =>
                model[thigh].Position.Y - model[knee].Position.Y < LevelThigh * Vector3.Distance(model[thigh].Position, model[knee].Position);
            if (Leg(leftLeg, Kneels, false) || Leg(rightLeg, Kneels, false))
                return true;
            // A squat's thighs are level too, but over the feet, where nothing needs moving.
            return (!Down(sample, true) || Leg(leftLeg, Level, false)) && (!Down(sample, false) || Leg(rightLeg, Level, false));
        }

        private (Vector3 Heel, Vector3 Ball) Points(int sample, bool leftFoot)
        {
            var foot = models[sample][leftFoot ? left : right];
            var sole = leftFoot ? leftSole : rightSole;
            var turn = Quaternion.Normalize(foot.Rotation);
            return (foot.Position + Vector3.Transform(sole.Heel, turn), foot.Position + Vector3.Transform(sole.Ball, turn));
        }

        /// <summary>The height of the lower of a foot's heel and ball.</summary>
        private float Low(int sample, bool leftFoot)
        {
            var (heel, ball) = Points(sample, leftFoot);
            return Math.Min(heel.Y, ball.Y);
        }

        /// <summary>The outline of the soles' touching parts, counterclockwise: a foot on its toes has only its front, one on its heel its back.</summary>
        private List<Vector2> Hull(int sample)
        {
            var corners = new List<Vector2>();
            foreach (var foot in (ReadOnlySpan<bool>)[true, false])
            {
                if (!Down(sample, foot))
                    continue;
                var (heel, ball) = Points(sample, foot);
                Vector2 back = new(heel.X, heel.Z), front = new(ball.X, ball.Z);
                // A foot without its toe bone, or one straight on its toes, points along the character.
                var ahead = Vector2.Distance(back, front) > 1e-3f ? Vector2.Normalize(front - back) : Vector2.UnitY;
                var side = new Vector2(-ahead.Y, ahead.X) * Beside * size;
                void Add(Vector2 at) => corners.AddRange([at + side, at - side]);
                if (heel.Y - Floor < lift)
                {
                    Add(back - ahead * Behind * size);
                    Add(back);
                }
                if (ball.Y - Floor < lift)
                {
                    Add(front);
                    Add(front + ahead * Ahead * size);
                }
            }
            corners.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var hull = Chain(corners);
            corners.Reverse();
            hull.AddRange(Chain(corners));
            return hull;
        }

        /// <summary>One side of the outline of <paramref name="sorted"/> corners, less its last corner, which starts the other side.</summary>
        private static List<Vector2> Chain(List<Vector2> sorted)
        {
            var chain = new List<Vector2>();
            foreach (var corner in sorted)
            {
                while (chain.Count > 1 && Cross(chain[^1] - chain[^2], corner - chain[^2]) <= 0)
                    chain.RemoveAt(chain.Count - 1);
                chain.Add(corner);
            }
            chain.RemoveAt(chain.Count - 1);
            return chain;
        }

        private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    }

    /// <summary>The stretches from <paramref name="first"/> to <paramref name="last"/> where <paramref name="down"/>, one over a loop's seam joined; for the facts, so without held spots.</summary>
    private static PlantedPath Runs(Func<int, bool> down, int samples, int first, int last, bool wraps)
    {
        var runs = new List<PlantedStretch>();
        for (var i = first; i <= last; i++)
        {
            if (!down(i))
                continue;
            var from = i;
            while (i < last && down(i + 1))
                i++;
            runs.Add(new PlantedStretch(from, i, MotionTransform.Identity));
        }
        if (wraps && runs.Count > 1 && runs[0].First == first && runs[^1].Last == last)
        {
            runs[0] = runs[0] with { First = runs[^1].First };
            runs.RemoveAt(runs.Count - 1);
        }
        return new PlantedPath([.. runs], samples, wraps, 1);
    }

    /// <summary>The first and last samples inside the layer; null for none.</summary>
    private static (int First, int Last)? Span(MotionClip clip, MotionLayer layer, float end)
    {
        int first = -1, last = -1;
        for (var i = 0; i < clip.Samples; i++)
            if (MotionEvaluator.Inside(layer, clip.Frame(i), end))
            {
                if (first < 0) first = i;
                last = i;
            }
        return first < 0 ? null : (first, last);
    }

    private static MotionTransform[] Local(MotionClip clip, int sample)
    {
        var local = new MotionTransform[clip.Bones];
        for (var b = 0; b < local.Length; b++)
            local[b] = clip.Get(sample, b);
        return local;
    }

    /// <summary>Every sample's pose in model space.</summary>
    private static MotionTransform[][] Models(MotionClip clip, CancellationToken token)
    {
        var models = new MotionTransform[clip.Samples][];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            models[i] = MotionEvaluator.ModelSpace(clip.Skeleton, Local(clip, i));
        }
        return models;
    }

    /// <summary><paramref name="away"/> along the floor, on the ticked axes only.</summary>
    private static Vector3 Along(Vector3 away, MotionBalance balance) =>
        new(balance.Sideways ? away.X : 0, 0, balance.FrontBack ? away.Z : 0);

    /// <summary>The poses <see cref="Solved"/> works in. Each <see cref="Apply"/> makes its own, so bakes on two threads never share them.</summary>
    private sealed class SolveBuffers(int bones)
    {
        public readonly MotionTransform[] Local = new MotionTransform[bones], Model = new MotionTransform[bones], Start = new MotionTransform[bones];
    }

    /// <summary>
    /// The pose with the hips moved by <paramref name="move"/>, the feet held as far as they are down: a foot that isn't rides
    /// with the hips, one easing in or out of a hold goes part of the way. Both poses given are <paramref name="buffers"/>' own, good until
    /// the next call with them.
    /// </summary>
    private static (MotionTransform[] Local, MotionTransform[] Model) Solved(SolveBuffers buffers, SkeletonDescription skeleton, MotionTransform[] local,
        MotionTransform[] model, int hips, Vector3 move, ImmutableArray<HipAnchor> anchors, int left, int right, float holdLeft, float holdRight)
    {
        var (solvedLocal, solvedModel, start) = (buffers.Local, buffers.Model, buffers.Start);
        local.CopyTo(solvedLocal, 0);
        model.CopyTo(solvedModel, 0);
        model.CopyTo(start, 0);
        start[left] = start[left] with { Position = model[left].Position + (1 - holdLeft) * move };
        start[right] = start[right] with { Position = model[right].Position + (1 - holdRight) * move };
        HipSolver.Solve(skeleton, solvedLocal, solvedModel, hips, model[hips].Position + move, anchors.AsSpan(), start);
        return (solvedLocal, solvedModel);
    }

    /// <summary>
    /// <paramref name="moves"/> averaged on a tent <paramref name="reach"/> samples each side, from running sums as Smooth motion
    /// averages; off a loop the tent narrows to what lies inside samples <paramref name="first"/> to <paramref name="last"/> on both
    /// sides, round a loop it reads over the seam by <c>Samples - 1</c> (the last sample is the first one's moment).
    /// </summary>
    private static Vector3[] Smoothed(Vector3[] moves, int first, int last, int reach, bool wraps)
    {
        var smoothed = (Vector3[])moves.Clone();
        if (reach <= 0)
            return smoothed;
        var samples = moves.Length;
        var period = samples - 1;
        var pad = wraps ? reach : 0;
        var count = samples + 2 * pad;
        // Running sums of X and Z, and of those sums: a tent's sum is three of the second.
        var once = new double[(count + 1) * 2];
        var twice = new double[(count + 2) * 2];
        for (var e = 0; e < count; e++)
        {
            var value = moves[wraps ? ((e - pad) % period + period) % period : e];
            once[(e + 1) * 2] = once[e * 2] + value.X;
            once[(e + 1) * 2 + 1] = once[e * 2 + 1] + value.Z;
            for (var c = 0; c < 2; c++)
                twice[(e + 1) * 2 + c] = twice[e * 2 + c] + once[e * 2 + c];
        }
        for (var c = 0; c < 2; c++)
            twice[(count + 1) * 2 + c] = twice[count * 2 + c] + once[count * 2 + c];
        for (var i = first; i <= last; i++)
        {
            var r = wraps ? reach : Math.Min(reach, Math.Min(i - first, last - i));
            if (r == 0)
                continue;
            // The tent of half-width r round e0 weighs sample e0 + k by r + 1 - |k|, (r + 1)² in all.
            var e0 = i + pad;
            double total = (r + 1) * (r + 1);
            double Sum(int c) => (twice[(e0 + r + 2) * 2 + c] - 2 * twice[(e0 + 1) * 2 + c] + twice[(e0 - r) * 2 + c]) / total;
            smoothed[i] = new Vector3((float)Sum(0), 0, (float)Sum(1));
        }
        return smoothed;
    }

    /// <summary>
    /// The panel's facts on each foot, "Left held 0-40, 72-119", on <paramref name="clip"/> with <paramref name="before"/> (the
    /// layers before the balance) baked over it, link layers following <paramref name="links"/>; why there are none when a layer
    /// can't be baked. Reads the clip only; for a worker.
    /// </summary>
    public static IReadOnlyList<string> Facts(MotionClip clip, IReadOnlyList<MotionLayer> before, MotionLayer layer, MotionLinkSet? links, CancellationToken token)
    {
        try
        {
            var baked = new MotionClip(clip.Skeleton, clip.Duration, clip.Samples) { Loops = clip.Loops, SourceTracks = clip.SourceTracks, HipsOnHara = clip.HipsOnHara };
            baked.CopyFrom(clip);
            MotionEvaluator.Apply(baked, before, token, links);
            if (Support(baked, layer, MotionEvaluator.Index(baked.Skeleton)) is not { } support)
                return [];
            if (support.Left.Stretches.IsEmpty && support.Right.Stretches.IsEmpty)
                return ["The body doesn't stand on its feet."];
            static string Lower(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];
            return ["Left " + Lower(PinPlanting.Facts(support.Left, baked)), "Right " + Lower(PinPlanting.Facts(support.Right, baked))];
        }
        catch (InvalidDataException e)
        {
            return [e.Message];
        }
    }
}
