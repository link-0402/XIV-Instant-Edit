using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// How a tail layer swings the tail: each tail bone trails the body's motion, behind the bone above it, and swings on when the body
/// stops. <paramref name="Trail"/> (0 to 1) is how far the tail lags behind; <paramref name="Settle"/> (0 to 1) how soon the swing dies
/// down without changing how far it trails: at 0 it swings on, at 1 it settles without swinging past. The layer's amount is how much the tail bends. Journals written before
/// it load with none.
/// </summary>
internal sealed record MotionTail(float Trail = MotionTails.DefaultTrail, float Settle = MotionTails.DefaultSettle);

/// <summary>
/// Tail layers: their settings checked, and their swing played onto a whole clip. The layer finds its bones itself: every bone named
/// <see cref="Prefix"/>. A chain starts at a tail bone whose parent isn't one and takes the tail bones under it. Each bone's tip is a
/// weight on a spring, pulled toward where the bone's goal turn puts it: the top bone's goal is its turn in the motion, a lower bone's
/// its own turn in the motion under its parent as swung. The whole chain is as stiff as its bone count makes it, so a tail of many short
/// bones trails about as far behind as one of a few long ones. Only turns are written. Needs the motion before and after a frame, so the
/// single-pose evaluation leaves it out.
/// </summary>
internal static class MotionTails
{
    /// <summary>The Trail and Settle a new layer starts with.</summary>
    public const float DefaultTrail = .5f, DefaultSettle = .5f;

    /// <summary>What every tail bone's name starts with.</summary>
    public const string Prefix = "n_sippo_";

    /// <summary>The most a tip lags off where its goal puts it, and the most a joint bends whatever the amount (degrees).</summary>
    public const float MaxLag = 60, MaxBend = 75;

    // The longest substep, in seconds, and the most of the stiffest bone's own turn rate, or of its damping, one may take: small enough
    // that the springs give what they would at any finer step, so Settle and the bone count change the swing only as they should.
    private const float MaxStep = 1 / 120f, MaxStiffStep = .125f;

    // The damping ratio the chain's rates are set for: each rate scales with ζ over it, so the slow-motion lag 2ζ/ω stays as Trail says
    // and Settle only calms the swing. Settle 0's ratio, so there the rates are as Trail sets them.
    private const float LagDamping = .55f;

    // A looping clip runs laps until every tip at the seam moves less than this between laps (metres), at least and at most so many.
    private const float SeamSettled = .05e-3f;
    private const int MinLaps = 2, MaxLaps = 32;

    /// <summary>Throws <see cref="InvalidDataException"/> when a setting is out of range; <paramref name="name"/> names the layer.</summary>
    internal static void Validate(MotionTail tail, string name)
    {
        if (!In(tail.Trail) || !In(tail.Settle))
            throw new InvalidDataException($"{name} has a tail setting out of range.");
    }

    private static bool In(float value) => float.IsFinite(value) && value >= 0 && value <= 1;

    /// <summary>Whether two tails hold the same settings.</summary>
    public static bool Same(MotionTail? a, MotionTail? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Trail.Equals(b.Trail) && a.Settle.Equals(b.Settle);

    /// <summary><paramref name="tail"/> kept valid: trail and settle in range, one that isn't a number at its default. The same record when it already is.</summary>
    public static MotionTail Fitted(MotionTail tail)
    {
        static float Fit(float value, float fallback) => float.IsFinite(value) ? Math.Clamp(value, 0, 1) : fallback;
        var (trail, settle) = (Fit(tail.Trail, DefaultTrail), Fit(tail.Settle, DefaultSettle));
        return trail.Equals(tail.Trail) && settle.Equals(tail.Settle) ? tail : tail with { Trail = trail, Settle = settle };
    }

    /// <summary>The chain's swing rate for <paramref name="trail"/>, in swings a second: 3 × 0.2^(0.5 + Trail / 2), from about 1.34 at Trail 0 to 0.6 at 1.</summary>
    public static float Frequency(float trail) => 3 * MathF.Pow(.2f, .5f + .5f * Math.Clamp(trail, 0, 1));

    /// <summary>
    /// The springs' damping ratio for <paramref name="settle"/>: from 0.55, the calmest that still swings past, to 1, which never swings past.
    /// </summary>
    public static float Damping(float settle) => .55f + .45f * Math.Clamp(settle, 0, 1);

    /// <summary>The skeleton's tail bones, by index, ascending: every bone named <see cref="Prefix"/>. None on a skeleton without a tail.</summary>
    public static int[] Plan(SkeletonDescription skeleton) =>
        [.. Enumerable.Range(0, skeleton.Bones.Length).Where(bone => skeleton.Bones[bone].Name.StartsWith(Prefix, StringComparison.Ordinal))];

    /// <summary>The bones tail layer <paramref name="layer"/> writes, by index, ascending (<see cref="Plan"/>). None for other layers.</summary>
    public static ImmutableArray<int> Moved(SkeletonDescription skeleton, MotionLayer layer) =>
        layer.Kind == MotionLayerKind.Tail ? [.. Plan(skeleton)] : [];

    /// <summary>
    /// A tail layer over the whole clip, on the motion as it comes in; only the tail bones' turns are written. Each bone's segment runs
    /// from it to its tip: its tail child, else its first child, else as far on along its own direction as it is from its parent. Each
    /// tip is pulled toward where the bone's goal puts it, ω² times the gap less 2ζω times its speed, in substeps of at most 1/120 s,
    /// parents first: the top bone's head rides the bone it hangs from as the motion has it, a lower bone's its parent as swung. A bone
    /// at depth k of a chain N bones deep has ω = 2π f N (1 + k / 2(N - 1)) ζ / <see cref="LagDamping"/>, f from Trail
    /// (<see cref="Frequency"/>), ζ from Settle (<see cref="Damping"/>): the chain trails about as far whatever its bone count, stiffer
    /// toward the tip so the upper joints carry the bend, and as far whatever Settle; a tip at most <see cref="MaxLag"/> off its goal.
    /// A clip that plays once starts with every tip on its goal, moving with it; a looping clip runs laps, carrying the tips over the
    /// seam, until every tip there moves less than 0.05 mm between laps, and keeps its last. The layer's weight (fades, weight points and
    /// amount) then scales each joint's own bend, at most <see cref="MaxBend"/>; a bone left where it was keeps its sample, so no track
    /// is made from rounding.
    /// </summary>
    public static void Apply(MotionClip clip, MotionLayer layer, float loop, float end, CancellationToken token)
    {
        if (layer.Tail is not { } settings || clip.Samples < 2)
            return;
        var skeleton = clip.Skeleton;
        var bones = skeleton.Bones;
        var tails = Plan(skeleton);
        if (tails.Length == 0)
            return;
        var samples = clip.Samples;
        var weights = new float[samples];
        var any = false;
        for (var i = 0; i < samples; i++)
        {
            weights[i] = MotionEvaluator.Weight(layer, clip.Frame(i), end);
            any |= weights[i] > 0;
        }
        if (!any)
            return;

        var count = tails.Length;
        // Which slot each bone has, -1 for one that isn't a tail bone; each slot's tail parent, its tip bone, its chain's top and its depth there.
        var slot = Enumerable.Repeat(-1, bones.Length).ToArray();
        for (var s = 0; s < count; s++)
            slot[tails[s]] = s;
        var parentSlot = new int[count];
        var depth = new int[count];
        var top = new int[count];
        for (var s = 0; s < count; s++)
        {
            var parent = bones[tails[s]].Parent;
            parentSlot[s] = parent >= 0 ? slot[parent] : -1;
            depth[s] = parentSlot[s] < 0 ? 0 : depth[parentSlot[s]] + 1;
            top[s] = parentSlot[s] < 0 ? s : top[parentSlot[s]];
        }
        // A tail child is the tip; else the first child.
        var tip = Enumerable.Repeat(-1, count).ToArray();
        var tailTip = new bool[count];
        for (var c = 0; c < bones.Length; c++)
            if (bones[c].Parent is var p and >= 0 && slot[p] is var ps and >= 0 && !tailTip[ps] && (tip[ps] < 0 || slot[c] >= 0))
            {
                tip[ps] = c;
                tailTip[ps] = slot[c] >= 0;
            }
        var deepest = new int[count];
        for (var s = 0; s < count; s++)
            deepest[top[s]] = Math.Max(deepest[top[s]], depth[s]);
        var omega = 2 * MathF.PI * Frequency(settings.Trail);
        var zeta = Damping(settings.Settle);
        // N bones deep, the top bone N times the chain's rate and the deepest half as much again: stiffer toward the tip, so the upper
        // joints carry the bend and the end doesn't whip (the game's own physics loosens the lower bones and plays the upper ones' turns
        // almost as keyed); all scaled with the damping, so Settle doesn't change the trail.
        var rate = Enumerable.Range(0, count)
            .Select(s => omega * (deepest[top[s]] + 1) * (1 + .5f * depth[s] / Math.Max(1, deepest[top[s]])) * (zeta / LagDamping)).ToArray();
        // A substep takes at most MaxStiffStep of the stiffest bone's rate and of its damping, 2ζω, so a firm Settle stays as smooth.
        var fastest = rate.Max() * Math.Max(1, 2 * zeta);
        int[][] chains = [.. Enumerable.Range(0, count).Where(s => top[s] == s).Select(t => Enumerable.Range(t, count - t).Where(s => top[s] == t).ToArray())];

        // A bone without a child carries on the line its rest place takes from its parent, fixed in its own frame, so its own turn swings it.
        var rest = new Vector3[count];
        for (var s = 0; s < count; s++)
        {
            var reference = bones[tails[s]].Reference;
            rest[s] = Vector3.Transform(reference.Position, Quaternion.Inverse(Quaternion.Normalize(reference.Rotation)));
        }

        // The motion as it comes in: each tail bone's own turn and position, its segment, and its head and turn in model space.
        var localRot = new Quaternion[samples * count];
        var localPos = new Vector3[samples * count];
        var segment = new Vector3[samples * count];
        var head = new Vector3[samples * count];
        var turn = new Quaternion[samples * count];
        var last = tails[^1];
        var model = new MotionTransform[last + 1];
        for (var i = 0; i < samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            for (var b = 0; b <= last; b++)
            {
                var parent = bones[b].Parent;
                var local = clip.Get(i, b);
                model[b] = parent < 0 ? local with { Rotation = Quaternion.Normalize(local.Rotation) } : MotionEvaluator.Compose(model[parent], local);
            }
            for (var s = 0; s < count; s++)
            {
                var at = i * count + s;
                var value = clip.Get(i, tails[s]);
                localRot[at] = Quaternion.Normalize(value.Rotation);
                localPos[at] = value.Position;
                segment[at] = tip[s] >= 0 ? clip.Get(i, tip[s]).Position : rest[s];
                head[at] = model[tails[s]].Position;
                turn[at] = model[tails[s]].Rotation;
            }
        }

        // Each tip from its head and its speed in model space, each bone's swung turn and head, and its goal and bend as the last substep left them.
        var (offset, velocity, swungRot, swungHead) = (new Vector3[count], new Vector3[count], new Quaternion[count], new Vector3[count]);
        var (goal, bend) = (new Quaternion[count], new Quaternion[count]);
        // Each sample's goal and bend, the bend in model space: the bone's swung turn is its bend times its goal.
        var goals = new Quaternion[samples * count];
        var bends = new Quaternion[samples * count];
        Vector3[]? seam = null;
        var laps = loop > 0 ? MaxLaps : 1;
        for (var lap = 0; lap < laps; lap++)
        {
            for (var i = 0; i < samples; i++)
            {
                if ((i & 63) == 0)
                    token.ThrowIfCancellationRequested();
                if (i == 0)
                {
                    // The first lap starts with each tip on its goal, moving with it; round a loop each lap carries on from the last,
                    // its heads put back on the first sample.
                    foreach (var chain in chains)
                        foreach (var s in chain)
                        {
                            var p = parentSlot[s];
                            swungHead[s] = p < 0 ? head[s] : swungHead[p] + Vector3.Transform(localPos[s], swungRot[p]);
                            if (lap > 0)
                                continue;
                            goal[s] = Goal(s, p, 0, 0, 1);
                            (swungRot[s], bend[s]) = (goal[s], Quaternion.Identity);
                            offset[s] = Vector3.Transform(segment[s], goal[s]);
                            // Differences taken apart, so a still tip starts exactly still.
                            var seconds = clip.Time(1) - clip.Time(0);
                            velocity[s] = seconds > 1e-6f
                                ? (head[count + s] - head[s] + (Vector3.Transform(segment[count + s], turn[count + s]) - Vector3.Transform(segment[s], turn[s]))) / seconds
                                : Vector3.Zero;
                        }
                }
                else
                {
                    // Rounding in the sample times mustn't add a substep now and then: the springs' rest under steady motion moves with it.
                    var seconds = clip.Time(i) - clip.Time(i - 1);
                    var steps = seconds > 0
                        ? Math.Max(1, Math.Max((int)MathF.Ceiling(seconds / MaxStep - 1e-3f), (int)MathF.Ceiling(fastest * seconds / MaxStiffStep - 1e-3f)))
                        : 0;
                    for (var k = 1; k <= steps; k++)
                    {
                        var t = (float)k / steps;
                        foreach (var chain in chains)
                            foreach (var s in chain)
                            {
                                var p = parentSlot[s];
                                var (from, to) = ((i - 1) * count + s, i * count + s);
                                var at = p < 0 ? Between(head[from], head[to], t)
                                    : swungHead[p] + Vector3.Transform(Between(localPos[from], localPos[to], t), swungRot[p]);
                                goal[s] = Goal(s, p, i - 1, i, t);
                                bend[s] = Step(ref offset[s], ref velocity[s], ref swungRot[s], ref swungHead[s], at, goal[s],
                                    Between(segment[from], segment[to], t), rate[s], zeta, seconds / steps);
                            }
                    }
                }
                for (var s = 0; s < count; s++)
                    (goals[i * count + s], bends[i * count + s]) = (goal[s], bend[s]);
            }
            if (loop <= 0)
                break;
            // Round the loop the tips at the seam carry into the next lap; once they settle the last lap is kept.
            if (seam != null && lap + 1 >= MinLaps && seam.Zip(offset).All(pair => Vector3.Distance(pair.First, pair.Second) < SeamSettled))
                break;
            seam = [.. offset];
        }

        // Each joint's own bend, its goal's frame: the swung turn under the swung parent less the motion's own turn.
        var most = MaxBend * MathF.PI / 180;
        for (var i = 0; i < samples; i++)
        {
            if (weights[i] <= 0)
                continue;
            for (var s = 0; s < count; s++)
            {
                var bent = bends[i * count + s];
                var across = new Vector3(bent.X, bent.Y, bent.Z);
                if (across == Vector3.Zero)
                    continue;
                var own = new Quaternion(Vector3.Transform(across, Quaternion.Inverse(goals[i * count + s])), bent.W);
                var angle = Angle(Quaternion.Identity, own);
                var share = angle * weights[i] > most ? most / angle : weights[i];
                var value = clip.Get(i, tails[s]);
                var output = Quaternion.Normalize(Quaternion.Normalize(value.Rotation) * MotionEvaluator.Pow(own, share));
                if (Angle(value.Rotation, output) > 1e-6f)
                    clip.Set(i, tails[s], value with { Rotation = MotionEvaluator.Align(output, value.Rotation) });
            }
        }

        // A bone's goal turn between samples <paramref name="a"/> and <paramref name="b"/> at t: the top bone's turn in the motion, a lower
        // one's own turn in the motion under its parent as swung.
        Quaternion Goal(int s, int p, int a, int b, float t) => Quaternion.Normalize(p < 0
            ? Between(turn[a * count + s], turn[b * count + s], t)
            : swungRot[p] * Between(localRot[a * count + s], localRot[b * count + s], t));
    }

    /// <summary>
    /// One substep of <paramref name="dt"/> seconds of one bone, semi-implicit Euler: its head moves to <paramref name="head"/>, which
    /// leaves the tip behind, and the tip is pulled toward where <paramref name="goal"/> puts the segment, ω² times the gap less 2ζω
    /// times its speed; then the segment keeps its length, the tip's speed along it is dropped, and a tip more than <see cref="MaxLag"/>
    /// off its goal goes back onto that cone's edge at half its speed. The bone turns the short way from its goal to the tip, so its
    /// twist stays the motion's. Returns that bend, in model space; exactly none while the tip sits on its goal.
    /// </summary>
    private static Quaternion Step(ref Vector3 offset, ref Vector3 velocity, ref Quaternion rot, ref Vector3 swungHead, Vector3 head, Quaternion goal,
        Vector3 segment, float omega, float zeta, float dt)
    {
        var length = segment.Length();
        if (length < 1e-6f)
        {
            // A bone without a segment has no tip to swing: it keeps its goal.
            (offset, velocity, rot, swungHead) = (Vector3.Zero, Vector3.Zero, goal, head);
            return Quaternion.Identity;
        }
        var aim = Vector3.Transform(segment, goal);
        var from = offset - (head - swungHead);
        velocity += dt * (omega * omega * (aim - from) - 2 * zeta * omega * velocity);
        from += dt * velocity;
        var reach = from.Length();
        var along = reach > 1e-9f ? from / reach : aim / length;
        // Only a segment that changed length is set back, so a still bone isn't moved by rounding.
        if (MathF.Abs(reach - length) > 1e-6f * length)
            from = along * length;
        velocity -= Vector3.Dot(velocity, along) * along;
        var bend = PinSolver.Between(aim, from);
        var angle = Angle(Quaternion.Identity, bend);
        var cone = MaxLag * MathF.PI / 180;
        if (angle > cone)
        {
            bend = MotionEvaluator.Pow(bend, cone / angle);
            from = Vector3.Transform(aim, bend);
            velocity *= .5f;
        }
        (offset, swungHead) = (from, head);
        if (bend.X == 0 && bend.Y == 0 && bend.Z == 0)
        {
            rot = goal;
            return Quaternion.Identity;
        }
        rot = Quaternion.Normalize(bend * goal);
        return bend;
    }

    /// <summary>From <paramref name="from"/> to <paramref name="to"/> at <paramref name="t"/>, exactly <paramref name="to"/> when they are the same.</summary>
    private static Vector3 Between(Vector3 from, Vector3 to, float t) => from == to ? to : from + (to - from) * t;

    private static Quaternion Between(Quaternion from, Quaternion to, float t) => from == to ? to : MotionEvaluator.Slerp(from, to, t);

    /// <summary>The angle between two turns, in radians, the short way; read from the turn's vector part, which floats keep precise near 0.</summary>
    private static float Angle(Quaternion a, Quaternion b)
    {
        var turn = Quaternion.Inverse(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        return 2 * MathF.Atan2(new Vector3(turn.X, turn.Y, turn.Z).Length(), Math.Abs(turn.W));
    }
}
