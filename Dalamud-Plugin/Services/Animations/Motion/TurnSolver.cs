using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// What a Turn with IK keeps from one frame to the next: the elbow's or knee's swing the frame before picked and the turn it solved
/// for, so the next frame's swing follows on from it and the limb never jumps sides. One per gizmo or ball turn.
/// </summary>
internal sealed class TurnIkState
{
    /// <summary>The swing about the line from the upper limb to the hand or foot the last solve picked, in degrees; null before the first.</summary>
    public float? Bend { get; set; }

    /// <summary>The model rotation the last solve turned the hand or foot toward; null before the first.</summary>
    public Quaternion? Last { get; set; }

    /// <summary>The bones any frame of this turn keyed, so a frame that no longer turns one keys it back.</summary>
    public HashSet<int> Keyed { get; } = [];

    /// <summary>What a hip turn holds (<see cref="HipSolver.Turn"/>), found on its first frame; null before it.</summary>
    public ImmutableArray<HipAnchor>? Anchors { get; set; }

    /// <summary>The back base's move (model space) a hip turn has keyed so far, so each frame keys only the step since.</summary>
    public Vector3 BackMove { get; set; }
}

/// <summary>
/// Where a gizmo or ball turn began, so each of its frames solves from there: the pose the layers through the edited one gave, the
/// whole turn since (character space) and what Turn with IK carries. A step outside a drag (a wheel notch), or on another layer, frame
/// or skeleton, starts over from the pose it's given.
/// </summary>
internal sealed class TurnStart
{
    private bool dragging;
    private string? layerKey;
    private int frame;

    /// <summary>The pose the turn began on; null before the first step.</summary>
    public MotionTransform[]? From { get; private set; }

    /// <summary>The whole turn since it began.</summary>
    public Quaternion Turn { get; private set; } = Quaternion.Identity;

    public TurnIkState Ik { get; private set; } = new();

    /// <summary>A drag starts: its steps add up until <see cref="End"/>.</summary>
    public void Begin()
    {
        Reset();
        dragging = true;
    }

    public void End()
    {
        Reset();
        dragging = false;
    }

    /// <summary>Adds <paramref name="turn"/> (this frame's) to the turn, starting over from <paramref name="through"/> when the turn can't go on; returns <see cref="From"/>.</summary>
    public MotionTransform[] Step(string layerKey, int frame, ReadOnlySpan<MotionTransform> through, Quaternion turn)
    {
        if (!dragging || From is not { } from || from.Length != through.Length || this.layerKey != layerKey || this.frame != frame)
        {
            Reset();
            From = through.ToArray();
            this.layerKey = layerKey;
            this.frame = frame;
        }
        Turn = Quaternion.Normalize(turn * Turn);
        return From!;
    }

    private void Reset()
    {
        From = null;
        Turn = Quaternion.Identity;
        Ik = new();
        layerKey = null;
    }
}

/// <summary>
/// Turn with IK on one pose: turns a bone toward a model rotation while the joints IK moves for it stay inside their ranges
/// (<see cref="JointLimits"/>, counted from the rest turn, never pushing back a joint the pose has past it). Any bone but a hand, a foot,
/// the head or the back turns exactly as asked, past its range too. A hand or a foot keeps
/// its spot: what the wrist or ankle can't take goes to the forearm's roll, then to the elbow or knee swinging about the line from
/// the upper limb to it. The swing follows the last frame's (<see cref="TurnIkState"/>), a few degrees for each degree the bone turned
/// since, so the elbow or knee never jumps to the other side: the hand or foot stops short instead, and how far depends on how fast
/// the gizmo turns. Works on local transforms and their model space side by side, as <see cref="PinSolver"/> does. Pure.
/// </summary>
internal static class TurnSolver
{
    /// <summary>How far the swing may move in one frame, in degrees for each degree the bone turned since the last, and at least.</summary>
    public const float SwingPerDegree = 4, MinWindow = 2;
    /// <summary>The step of the swing search, in degrees.</summary>
    public const float SwingStep = .25f;
    /// <summary>How many degrees outside its range still count as inside: float noise.</summary>
    private const float Inside = 1e-3f;

    /// <summary>
    /// Turns <paramref name="bone"/> so its model rotation comes as near <paramref name="target"/> as its joints allow. <paramref name="local"/>
    /// and <paramref name="model"/> start as copies of <paramref name="start"/> (the pose the layers through the edited one gave when the turn
    /// began) and its model space. Returns the bones whose local turn changed, ascending.
    /// </summary>
    public static int[] Solve(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Quaternion target,
        ReadOnlySpan<MotionTransform> start, TurnIkState state)
    {
        target = Quaternion.Normalize(target);
        var name = skeleton.Bones[bone].Name;
        var end = name is "j_te_l" or "j_te_r" or PinChains.FootL or PinChains.FootR;
        if (end && PinChains.Chain(skeleton, MotionEvaluator.Index(skeleton), new MotionPin(name)) is { Shape: PinChainShape.Limb } chain)
        {
            Limb(skeleton, local, model, chain, target, start, state);
            return Changed(local, start, [.. chain.Bones, chain.End]);
        }
        PinSolver.HoldTurn(skeleton, local, model, bone, target);
        // Any other bone turned on its own turns as asked: its range only limits what IK moves for the user.
        var from = Array.IndexOf(Back, name);
        if (from < 0 && !end)
            return Changed(local, start, [bone]);
        ClampBone(skeleton, local, model, bone, start);
        if (from >= 0)
            return Changed(local, start, [bone, .. CarryDown(skeleton, local, model, bone, target, start, from)]);
        return Changed(local, start, [bone]);
    }

    /// <summary>The head, the neck and the back, top first: what one can't turn the next one down takes.</summary>
    private static readonly string[] Back = [PinChains.Head, "j_kubi", "j_sebo_c", "j_sebo_b", "j_sebo_a"];

    /// <summary>
    /// Carries what <paramref name="bone"/> (the <paramref name="from"/>th of <see cref="Back"/>) fell short of <paramref name="target"/> down
    /// the back: each next bone below it turns about its own joint by the turn left over, in character space, and is clamped in turn, the
    /// bones above keeping their local turns. Stops at the back's base; what is left then is dropped. Returns the bones it turned.
    /// </summary>
    private static List<int> CarryDown(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, Quaternion target,
        ReadOnlySpan<MotionTransform> start, int from)
    {
        var index = MotionEvaluator.Index(skeleton);
        var turned = new List<int>();
        for (var i = from + 1; i < Back.Length; i++)
        {
            var left = Quaternion.Normalize(target * Quaternion.Inverse(Quaternion.Normalize(model[bone].Rotation)));
            if (!Turned(Quaternion.Identity, left) || !index.TryGetValue(Back[i], out var next) || !PinChains.IsBelow(skeleton, bone, next))
                break;
            PinSolver.HoldTurn(skeleton, local, model, next, Quaternion.Normalize(left * Quaternion.Normalize(model[next].Rotation)));
            ClampBone(skeleton, local, model, next, start);
            turned.Add(next);
        }
        return turned;
    }

    private static void Limb(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, Quaternion target,
        ReadOnlySpan<MotionTransform> start, TurnIkState state)
    {
        // The search tries hundreds of swings, so it runs on the limb alone: the bone above it, fixed where the pose has it, then the
        // limb's bones down to its end. Their limits and rest turns are the skeleton's.
        var top = chain.Bones[0];
        var above = skeleton.Bones[top].Parent;
        var path = new List<int>();
        for (var b = chain.End; b != above; b = skeleton.Bones[b].Parent)
            path.Add(b);
        path.Reverse();
        var bones = ImmutableArray.CreateBuilder<SkeletonBone>(path.Count + 1);
        bones.Add(skeleton.Bones[above] with { Parent = -1 });
        for (var i = 0; i < path.Count; i++)
            bones.Add(skeleton.Bones[path[i]] with { Parent = (short)i });
        var limb = new SkeletonDescription(skeleton.Name, skeleton.Fingerprint, bones.MoveToImmutable(), [], [], []);
        int At(int bone) => path.IndexOf(bone) + 1;
        var reach = new PinChain(At(chain.End), PinChainShape.Limb, [.. chain.Bones.Select(At)], At(chain.Root), At(chain.Mid));
        var startLocal = new MotionTransform[limb.Bones.Length];
        startLocal[0] = model[above];
        for (var i = 0; i < path.Count; i++)
            startLocal[i + 1] = start[path[i]];
        var startModel = MotionEvaluator.ModelSpace(limb, startLocal);

        var end = reach.End;
        var aim = startModel[end].Position;
        // The limb alone has no frame bone: its turn is read from the whole skeleton's pose, before the search.
        var rest = PinSolver.Rest(skeleton, chain);
        rest = rest with { FixedTurn = rest.FrameTurn(model) };
        // A hand's leftover roll goes to the forearm right above it; the shin has no roll of its own.
        var forearm = skeleton.Bones[chain.End].Name.StartsWith("j_te_", StringComparison.Ordinal) && skeleton.Bones[chain.End].Parent == chain.Mid ? reach.Mid : -1;
        var endLimit = JointLimits.For(skeleton, chain.End);
        var upperLimit = JointLimits.For(skeleton, chain.Root);
        var forearmLimit = forearm >= 0 ? JointLimits.For(skeleton, chain.Mid) : null;
        var endRest = limb.Bones[end].Reference.Rotation;
        var upperRest = limb.Bones[reach.Root].Reference.Rotation;
        var endStart = JointLimits.Angles(endRest, startLocal[end].Rotation);
        var upperStart = JointLimits.Angles(upperRest, startLocal[reach.Root].Rotation);
        var forearmStart = forearm >= 0 ? JointLimits.Angles(limb.Bones[forearm].Reference.Rotation, startLocal[forearm].Rotation) : Vector3.Zero;
        var (l, m) = (new MotionTransform[startLocal.Length], new MotionTransform[startLocal.Length]);

        // How far the end stays outside its range with the limb swung bend degrees (none: no swing at all); infinite when the upper limb leaves its own.
        float Try(float? bend, MotionTransform[] toLocal, MotionTransform[] toModel)
        {
            startLocal.CopyTo(toLocal, 0);
            startModel.CopyTo(toModel, 0);
            if (bend is { } swing)
                PinSolver.Reach(limb, toLocal, toModel, reach, aim, rest, 1, swing);
            if (forearm >= 0 && endLimit is { } wrist && forearmLimit is { } roll)
                RollForearm(limb, toLocal, toModel, forearm, end, target, wrist, endStart, roll, forearmStart);
            PinSolver.HoldTurn(limb, toLocal, toModel, end, target);
            if (upperLimit is { } upper && JointLimits.Excess(upper, JointLimits.Angles(upperRest, toLocal[reach.Root].Rotation), upperStart) > Inside)
                return float.PositiveInfinity;
            return endLimit is { } limit ? JointLimits.Excess(limit, JointLimits.Angles(endRest, toLocal[end].Rotation), endStart) : 0;
        }

        // The swing follows the last frame's: it moves at most a few degrees for each degree the bone turned since, toward no swing where
        // that fits, else toward the least left outside. It never jumps to the limb's other side; the hand or foot stops short instead.
        var since = Quaternion.Normalize(Quaternion.Inverse(state.Last ?? Quaternion.Normalize(startModel[end].Rotation)) * target);
        var turned = 2 * MathF.Acos(Math.Clamp(MathF.Abs(since.W), 0, 1)) * 180 / MathF.PI;
        var picked = Search(state.Bend ?? 0, Math.Max(MinWindow, SwingPerDegree * turned));
        state.Bend = picked ?? 0;
        state.Last = target;

        float? Search(float previous, float window)
        {
            var first = (int)MathF.Ceiling(Math.Max(-180, previous - window) / SwingStep);
            var final = (int)MathF.Floor(Math.Min(180, previous + window) / SwingStep);
            // Nearest no swing first, the negative one first on a tie: the first that fits is what trying them all picks, so stop there.
            var costs = new float[final - first + 1];
            for (var k = 0; k <= Math.Max(Math.Abs(first), Math.Abs(final)); k++)
                for (var i = -k; i <= k; i += Math.Max(1, 2 * k))
                    if (i >= first && i <= final && (costs[i - first] = Try(i == 0 ? null : i * SwingStep, l, m)) <= Inside)
                        return i == 0 ? null : i * SwingStep;
            var (best, bestCost) = (previous, float.PositiveInfinity);
            for (var i = first; i <= final; i++)
            {
                var (swing, c) = (i * SwingStep, costs[i - first]);
                if (c < bestCost - Inside || c < bestCost + Inside && Math.Abs(swing - previous) < Math.Abs(best - previous))
                    (best, bestCost) = (swing, c);
            }
            return best == 0 ? null : best;
        }

        Try(picked, l, m);
        for (var i = 0; i < path.Count; i++)
            local[path[i]] = local[path[i]] with { Rotation = l[i + 1].Rotation };
        PinSolver.Refresh(skeleton, local, model, top);
        ClampBone(skeleton, local, model, chain.End, start);
    }

    /// <summary>
    /// Rolls the forearm about its own length by the twist the wrist can't take on the way to <paramref name="target"/>, as far as the
    /// forearm's own range allows.
    /// </summary>
    private static void RollForearm(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int forearm, int hand,
        Quaternion target, JointLimit wrist, Vector3 wristStart, JointLimit roll, Vector3 rollStart)
    {
        var wanted = Quaternion.Normalize(Quaternion.Inverse(Quaternion.Normalize(model[forearm].Rotation)) * target);
        var twist = JointLimits.Angles(skeleton.Bones[hand].Reference.Rotation, wanted).X;
        var leftover = twist - wrist.Twist.Taking(wristStart.X).Clamp(twist);
        if (Math.Abs(leftover) < 1e-4f)
            return;
        var now = JointLimits.Angles(skeleton.Bones[forearm].Reference.Rotation, local[forearm].Rotation).X;
        var by = roll.Twist.Taking(rollStart.X).Clamp(now + leftover) - now;
        if (Math.Abs(by) < 1e-4f)
            return;
        local[forearm] = local[forearm] with
        {
            Rotation = Quaternion.Normalize(local[forearm].Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitX, by * MathF.PI / 180)),
        };
        PinSolver.Refresh(skeleton, local, model, forearm);
    }

    /// <summary>Brings <paramref name="bone"/>'s local turn inside its range, the range taking in where <paramref name="start"/> has it, and refreshes model space.</summary>
    private static bool ClampBone(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, ReadOnlySpan<MotionTransform> start)
    {
        if (JointLimits.For(skeleton, bone) is not { } limit)
            return false;
        var rest = skeleton.Bones[bone].Reference.Rotation;
        var angles = JointLimits.Angles(rest, local[bone].Rotation);
        var from = JointLimits.Angles(rest, start[bone].Rotation);
        if (JointLimits.Excess(limit, angles, from) <= Inside)
            return false;
        local[bone] = local[bone] with { Rotation = JointLimits.FromAngles(rest, JointLimits.Clamp(limit, angles, from)) };
        PinSolver.Refresh(skeleton, local, model, bone);
        return true;
    }

    /// <summary>Which of <paramref name="bones"/> turned from <paramref name="start"/> by more than float noise, ascending, each once.</summary>
    private static int[] Changed(MotionTransform[] local, ReadOnlySpan<MotionTransform> start, int[] bones)
    {
        var changed = new SortedSet<int>();
        foreach (var b in bones)
            if (Turned(start[b].Rotation, local[b].Rotation))
                changed.Add(b);
        return [.. changed];
    }

    /// <summary>Whether <paramref name="to"/> differs from <paramref name="from"/> by more than float noise (about 0.016 degrees), as PoseEdits.KeyTurns reads it.</summary>
    private static bool Turned(Quaternion from, Quaternion to)
    {
        var moved = Quaternion.Inverse(Quaternion.Normalize(from)) * Quaternion.Normalize(to);
        return new Vector3(moved.X, moved.Y, moved.Z).LengthSquared() >= 2e-8f;
    }
}
