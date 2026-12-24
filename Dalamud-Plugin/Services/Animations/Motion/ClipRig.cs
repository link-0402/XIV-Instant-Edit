using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A Fix clipping layer's measured body on a clip's skeleton: the skeleton shaped as the game draws it (the measured Customize+
/// profile and bust applied to the clip's pose) and the measured points posed on that shaped skeleton. Bones match by name; a
/// measured bone the skeleton lacks rides its nearest stored ancestor the skeleton has.
/// </summary>
internal sealed class ClipRig
{
    private static readonly string[] Arms = ["j_ude_a_l", "j_ude_b_l", "j_te_l", "j_ude_a_r", "j_ude_b_r", "j_te_r"];
    private static readonly string[] Breasts = ["j_mune_l", "j_mune_r"];
    private const int Slots = 4;

    /// <summary>A point's influence: the skeleton bone it rides (-1 for none), the point and its normal in that bone's measured frame, and its weight.</summary>
    private readonly record struct Influence(int Bone, Vector3 Local, Vector3 Normal, float Weight);

    private readonly SkeletonDescription skeleton;
    // Per skeleton bone: the profile's change, its turn, and the parent's turn this bone's local turn takes back out
    // (a parent whose change doesn't carry its turn leaves its children's model turns where they were).
    private readonly PhysicsPlusBone?[] changes;
    private readonly Quaternion[] turns;
    private readonly Quaternion[] parentTurns;
    // The bones with a change, parents first, and for each one that carries, the bones under it.
    private readonly int[] changed;
    private readonly int[]?[] carries;
    private readonly int[] breasts;
    private readonly Vector3 bust;
    private readonly bool shapes;
    // Per part: its points, and their influences, Slots each.
    private readonly ClipPoint[][] points;
    private readonly Influence[][] influences;
    // The body's points grouped by the bone they ride most: each group's ball in that bone's measured frame (-1: model space).
    private readonly (int Bone, Vector3 Centre, float Radius)[] balls;

    private ClipRig(SkeletonDescription skeleton, Dictionary<string, int> index, ClipBody body)
    {
        this.skeleton = skeleton;
        var count = skeleton.Bones.Length;
        changes = new PhysicsPlusBone?[count];
        turns = new Quaternion[count];
        parentTurns = new Quaternion[count];
        Array.Fill(turns, Quaternion.Identity);
        Array.Fill(parentTurns, Quaternion.Identity);
        var children = new List<int>[count];
        for (var b = 0; b < count; b++)
        {
            children[b] = [];
            if (body.Plus != null && body.Plus.TryGetValue(skeleton.Bones[b].Name, out var change))
            {
                changes[b] = change;
                turns[b] = PhysicsPose.Turn(change.Rotation);
            }
        }
        for (var b = 0; b < count; b++)
            if (skeleton.Bones[b].Parent is var parent and >= 0 && parent < count && parent != b)
            {
                children[parent].Add(b);
                if (changes[parent] is { PropagateRotation: false })
                    parentTurns[b] = turns[parent];
            }
        changed = [.. Enumerable.Range(0, count).Where(b => changes[b] != null)];
        carries = new int[]?[count];
        foreach (var b in changed)
            if (changes[b]!.Propagates)
                carries[b] = Below(b, children);
        breasts = [.. Breasts.Where(index.ContainsKey).Select(breast => index[breast])];
        bust = body.Bust;
        shapes = changed.Length > 0 || breasts.Length > 0 && bust != Vector3.One;

        // Each measured bone rides the skeleton bone of its name or of its nearest stored ancestor's, from that ancestor's measured place.
        var stored = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < body.Bones.Length; i++)
            stored.TryAdd(body.Bones[i].Name, i);
        var rides = new (int Bone, PhysicsFrame Measured)[body.Bones.Length];
        for (var i = 0; i < body.Bones.Length; i++)
        {
            rides[i] = (-1, default);
            // A step cap against stored parents that go round.
            for (var (at, steps) = (i, 0); steps <= body.Bones.Length; steps++)
            {
                var bone = body.Bones[at];
                if (index.TryGetValue(bone.Name, out var drawn))
                {
                    rides[i] = (drawn, new PhysicsFrame(bone.Position, bone.Rotation, bone.Scale));
                    break;
                }
                if (!stored.TryGetValue(bone.Parent, out at))
                    break;
            }
        }

        var all = ClipBodies.Points(body);
        var parts = Enum.GetValues<ClipPart>().Length;
        points = new ClipPoint[parts][];
        influences = new Influence[parts][];
        for (var part = 0; part < parts; part++)
        {
            points[part] = [.. all.Where(point => (int)point.Part == part)];
            influences[part] = new Influence[points[part].Length * Slots];
            for (var p = 0; p < points[part].Length; p++)
                Bind(points[part][p], rides, influences[part].AsSpan(p * Slots, Slots));
        }

        var groups = new Dictionary<int, List<Vector3>>();
        for (var p = 0; p < points[(int)ClipPart.Body].Length; p++)
        {
            var heaviest = Heaviest(influences[(int)ClipPart.Body].AsSpan(p * Slots, Slots));
            var bone = heaviest >= 0 ? influences[(int)ClipPart.Body][p * Slots + heaviest].Bone : -1;
            var at = heaviest >= 0 ? influences[(int)ClipPart.Body][p * Slots + heaviest].Local : points[(int)ClipPart.Body][p].Position;
            if (!groups.TryGetValue(bone, out var list))
                groups[bone] = list = [];
            list.Add(at);
        }
        balls = [.. groups.Select(group =>
        {
            var centre = group.Value.Aggregate(Vector3.Zero, (sum, at) => sum + at) / group.Value.Count;
            return (group.Key, centre, group.Value.Max(at => Vector3.Distance(at, centre)));
        })];
    }

    /// <summary>
    /// The rig of <paramref name="body"/> on <paramref name="skeleton"/>, or null when the skeleton lacks an upper arm, forearm
    /// or hand on either side.
    /// </summary>
    public static ClipRig? For(SkeletonDescription skeleton, ClipBody body)
    {
        var index = Index(skeleton);
        return Arms.All(index.ContainsKey) ? new ClipRig(skeleton, index, body) : null;
    }

    /// <summary>The rig of <paramref name="body"/> on <paramref name="skeleton"/>, whatever bones it has: a partner's, whose arms are only in the way.</summary>
    public static ClipRig On(SkeletonDescription skeleton, ClipBody body) => new(skeleton, Index(skeleton), body);

    private static Dictionary<string, int> Index(SkeletonDescription skeleton)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var b = 0; b < skeleton.Bones.Length; b++)
            index.TryAdd(skeleton.Bones[b].Name, b);
        return index;
    }

    /// <summary>How many of the measured points lie on <paramref name="part"/>.</summary>
    public int Count(ClipPart part) => (int)part < points.Length ? points[(int)part].Length : 0;

    /// <summary>Whether any point of <paramref name="part"/> rides a bone <paramref name="moved"/> holds (indexed by skeleton bone).</summary>
    public bool Rides(ClipPart part, ReadOnlySpan<bool> moved)
    {
        if ((int)part >= influences.Length)
            return false;
        foreach (var slot in influences[(int)part])
            if (slot.Bone >= 0 && moved[slot.Bone])
                return true;
        return false;
    }

    /// <summary>The skeleton bone point <paramref name="point"/> of <paramref name="part"/> (in <see cref="Count"/>'s order) rides most; -1 for none.</summary>
    public int Owner(ClipPart part, int point)
    {
        if (point < 0 || point >= Count(part))
            return -1;
        var slots = influences[(int)part].AsSpan(point * Slots, Slots);
        var heaviest = Heaviest(slots);
        return heaviest >= 0 ? slots[heaviest].Bone : -1;
    }

    /// <summary>
    /// Whether a ball of <paramref name="radius"/> about <paramref name="centre"/> reaches a ball around the body's points on the
    /// shaped skeleton (<paramref name="shapedModel"/>): the body's points in groups by the bone they ride most, each group's ball
    /// riding that bone. Blended points stray a little from their bone's ball, so a caller leaves some room.
    /// </summary>
    public bool Near(ReadOnlySpan<MotionTransform> shapedModel, Vector3 centre, float radius)
    {
        foreach (var (bone, local, size) in balls)
        {
            var (at, scale) = (local, 1f);
            if (bone >= 0)
            {
                var shaped = shapedModel[bone];
                at = new PhysicsFrame(shaped.Position, shaped.Rotation, shaped.Scale).ToModel(local);
                scale = MathF.Max(MathF.Abs(shaped.Scale.X), MathF.Max(MathF.Abs(shaped.Scale.Y), MathF.Abs(shaped.Scale.Z)));
            }
            if (Vector3.Distance(at, centre) <= size * scale + radius)
                return true;
        }
        return false;
    }

    /// <summary>The slot with the most weight on a bone, -1 for none.</summary>
    private static int Heaviest(ReadOnlySpan<Influence> slots)
    {
        var heaviest = -1;
        for (var i = 0; i < slots.Length; i++)
            if (slots[i].Bone >= 0 && (heaviest < 0 || slots[i].Weight > slots[heaviest].Weight))
                heaviest = i;
        return heaviest;
    }

    /// <summary>
    /// The clip's local pose <paramref name="local"/> with the profile applied as <see cref="PhysicsPose.Shape"/> applies it (in
    /// model space, parents first, each change carried as its flags say), then the bust's scale on the breasts, back in local space.
    /// </summary>
    public void Shape(ReadOnlySpan<MotionTransform> local, MotionTransform[] shapedLocal)
    {
        var bones = skeleton.Bones;
        if (local.Length != bones.Length || shapedLocal.Length != bones.Length)
            throw new ArgumentException("The pose does not match the skeleton.");
        if (!shapes)
        {
            local.CopyTo(shapedLocal);
            return;
        }
        var model = MotionEvaluator.ModelSpace(skeleton, local);
        foreach (var bone in changed)
        {
            var change = changes[bone]!;
            var initial = model[bone];
            var rotation = Quaternion.Normalize(initial.Rotation * turns[bone]);
            var after = new MotionTransform(initial.Position + Vector3.Transform(change.Translation, rotation), rotation, initial.Scale * change.Scaling);
            model[bone] = after;
            if (carries[bone] is not { } below)
                continue;
            var (spreadScale, deltaScale, spreadTurn, deltaTurn) = PhysicsPose.Spread(change, Frame(initial), Frame(after));
            var deltaMove = after.Position - initial.Position;
            foreach (var under in below)
            {
                var child = model[under];
                var offset = child.Position - after.Position;
                var scale = child.Scale;
                var turn = child.Rotation;
                if (spreadScale)
                {
                    scale *= deltaScale;
                    offset *= deltaScale;
                }
                if (spreadTurn)
                {
                    turn = Quaternion.Normalize(deltaTurn * turn);
                    offset = Vector3.Transform(offset, deltaTurn);
                }
                model[under] = new MotionTransform(deltaMove + after.Position + offset, turn, scale);
            }
        }
        foreach (var breast in breasts)
            model[breast] = model[breast] with { Scale = model[breast].Scale * bust };
        for (var b = 0; b < bones.Length; b++)
            shapedLocal[b] = bones[b].Parent is var parent and >= 0 ? MotionEvaluator.Relative(model[parent], model[b]) : model[b];
    }

    /// <summary>
    /// The clip's local rotation of <paramref name="bone"/> from its shaped one (<see cref="Shape"/>): the bone's own turn and the
    /// parent's turn it took back out undone. Turns don't depend on moves or scales, so this holds for any pose.
    /// </summary>
    public Quaternion Unshape(int bone, Quaternion shapedLocalRotation)
        => Quaternion.Normalize(parentTurns[bone] * shapedLocalRotation * Quaternion.Inverse(turns[bone]));

    /// <summary>
    /// The points of <paramref name="part"/> on the shaped skeleton (<paramref name="shapedModel"/> in model space), in the order
    /// <see cref="Count"/> counts them: each influence carries the point from its bone's measured place to the shaped one, blended
    /// by weight, and turns its normal the same way. A point with no bone the skeleton has stays where it was measured.
    /// </summary>
    public void Pose(ReadOnlySpan<MotionTransform> shapedModel, ClipPart part, Span<Vector3> positions, Span<Vector3> normals)
    {
        if (shapedModel.Length != skeleton.Bones.Length)
            throw new ArgumentException("The pose does not match the skeleton.");
        var count = Count(part);
        if (positions.Length < count || normals.Length < count)
            throw new ArgumentException("There is no room for the part's points.");
        if (count == 0)
            return;
        var mine = points[(int)part];
        var slots = influences[(int)part];
        for (var p = 0; p < count; p++)
        {
            var at = Vector3.Zero;
            var normal = Vector3.Zero;
            var any = false;
            for (var i = p * Slots; i < (p + 1) * Slots; i++)
            {
                var slot = slots[i];
                if (slot.Bone < 0)
                    continue;
                var shaped = shapedModel[slot.Bone];
                at += new PhysicsFrame(shaped.Position, shaped.Rotation, shaped.Scale).ToModel(slot.Local) * slot.Weight;
                normal += Vector3.Transform(slot.Normal, shaped.Rotation) * slot.Weight;
                any = true;
            }
            positions[p] = any ? at : mine[p].Position;
            normals[p] = any && normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : mine[p].Normal;
        }
    }

    /// <summary>A point's influences on bones the skeleton has, weights scaled to add up to 1, the rest left empty.</summary>
    private static void Bind(ClipPoint point, (int Bone, PhysicsFrame Measured)[] rides, Span<Influence> slots)
    {
        Span<int> bones = [point.B0, point.B1, point.B2, point.B3];
        Span<float> weights = [point.W0, point.W1, point.W2, point.W3];
        var total = 0f;
        for (var i = 0; i < Slots; i++)
        {
            if (weights[i] <= 0 || bones[i] >= rides.Length || rides[bones[i]].Bone < 0)
                weights[i] = 0;
            total += weights[i];
        }
        for (var i = 0; i < Slots; i++)
        {
            if (weights[i] <= 0)
            {
                slots[i] = new Influence(-1, default, default, 0);
                continue;
            }
            var (bone, measured) = rides[bones[i]];
            slots[i] = new Influence(bone, measured.ToLocal(point.Position), Vector3.Transform(point.Normal, Quaternion.Conjugate(measured.Rotation)),
                weights[i] / total);
        }
    }

    /// <summary>Every bone under <paramref name="bone"/>.</summary>
    private static int[] Below(int bone, List<int>[] children)
    {
        var below = new List<int>();
        var seen = new HashSet<int> { bone };
        var stack = new Stack<int>(children[bone]);
        while (stack.Count > 0)
        {
            var next = stack.Pop();
            if (!seen.Add(next))
                continue;
            below.Add(next);
            foreach (var child in children[next])
                stack.Push(child);
        }
        return [.. below];
    }

    private static PhysicsFrame Frame(MotionTransform transform) => new(transform.Position, transform.Rotation, transform.Scale);
}
