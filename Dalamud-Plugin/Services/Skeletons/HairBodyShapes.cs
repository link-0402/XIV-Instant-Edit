using System.Numerics;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Skeletons;

/// <summary>
/// The body's part of a hair's physics, which the hair export and Fit to my body share: the chest and butt
/// shapes a simulator collides with, the side plane that nodes resting behind it skip, and the back and side anchors.
/// </summary>
internal static class HairBodyShapes
{
    /// <summary>Each back chain's last bone and tip are pulled toward this bone (tested in game, 2026-11-07).</summary>
    public const string BackBone = "j_sebo_b";
    private const float BackStiffness = 0.01f;
    private const string SidePlane = "sidehair_nplane";

    /// <summary>
    /// Side hair over a chest is held on <see cref="BackBone"/> too, as vanilla's long side locks are; without it the lock slides
    /// apart over the chest shape (tested in game, 2026-11-12).
    /// </summary>
    private const float SideStiffness = 0.04f;

    /// <summary>How far past a node's radius a side anchor sits outside the chest shape.</summary>
    private const float ChestClearance = 0.005f;

    /// <summary>
    /// Adds the shapes the file lacks, and an Outside ref to each on the simulator after its others; the refs' bits
    /// in the simulator. The chains' own shapes move up a bit per ref; the caller keeps every bit within 32.
    /// </summary>
    public static uint AddShapes(PhybFile file, PhybSimulator simulator, IReadOnlyList<PhybEllipsoid> shapes)
    {
        var shapeFlags = 0u;
        foreach (var shape in shapes)
        {
            if (!file.Collision.Ellipsoids.Any(e => e.Name.Equals(shape.Name)))
                file.Collision.Ellipsoids.Add(shape.Clone());
            shapeFlags |= AddRef(simulator, shape.Name);
        }
        return shapeFlags;
    }

    /// <summary>As <see cref="AddShapes"/> for one capsule: added to the file if it lacks it, referenced after the simulator's others; its bit.</summary>
    public static uint AddCapsule(PhybFile file, PhybSimulator simulator, PhybCapsule shape)
    {
        if (!file.Collision.Capsules.Any(c => c.Name.Equals(shape.Name)))
            file.Collision.Capsules.Add(shape.Clone());
        return AddRef(simulator, shape.Name);
    }

    /// <summary>An Outside ref to <paramref name="name"/> after the simulator's others; its bit.</summary>
    private static uint AddRef(PhybSimulator simulator, PhybName name)
    {
        var at = simulator.Collisions.Count;
        // Each chain's own shapes take the bits after the simulator's, so the new one pushes them up.
        foreach (var chain in simulator.Chains.Where(chain => chain.Collisions.Count > 0))
            foreach (var node in chain.Nodes)
            {
                node.CollisionFlags = MoveUp(node.CollisionFlags, at, chain.Collisions.Count);
                node.ContinuousCollisionFlags = MoveUp(node.ContinuousCollisionFlags, at, chain.Collisions.Count);
            }
        simulator.Collisions.Add(new PhybCollisionRef { Name = name, Type = PhybCollisionType.Outside });
        return 1u << at;
    }

    /// <summary>
    /// The right back shoulder <c>hair_capsule_sako_r</c> as the mirror of <paramref name="left"/> across the body's middle, placed
    /// through <paramref name="rest"/>. The game's h0182 right shoulder sits 4 cm further back than its left, because its offsets
    /// aren't mirrored for the half-turned <c>j_sako_r</c>; the user chose the mirrored pair in game (2026-11-13). Null when a bone of
    /// <paramref name="left"/> doesn't end in <c>_l</c> or a rest frame is missing.
    /// </summary>
    public static PhybCapsule? MirrorShoulder(PhybCapsule left, IReadOnlyDictionary<string, PhysicsFrame> rest)
    {
        static string? Right(string bone) => bone.EndsWith("_l", StringComparison.Ordinal) ? bone[..^2] + "_r" : null;
        if (Right(left.StartBone.Text) is not { } startBone || Right(left.EndBone.Text) is not { } endBone ||
            !rest.TryGetValue(left.StartBone.Text, out var leftStart) || !rest.TryGetValue(left.EndBone.Text, out var leftEnd) ||
            !rest.TryGetValue(startBone, out var rightStart) || !rest.TryGetValue(endBone, out var rightEnd))
            return null;
        static Vector3 Mirror(Vector3 point) => new(-point.X, point.Y, point.Z);
        var right = left.Clone();
        right.Name = PhybName.From("hair_capsule_sako_r");
        right.StartBone = PhybName.From(startBone);
        right.EndBone = PhybName.From(endBone);
        right.StartOffset = rightStart.ToLocal(Mirror(leftStart.Place(left.StartOffset)));
        right.EndOffset = rightEnd.ToLocal(Mirror(leftEnd.Place(left.EndOffset)));
        return right;
    }

    /// <summary>Moves the <paramref name="count"/> bits from <paramref name="at"/> up one; the others stay.</summary>
    private static uint MoveUp(uint flags, int at, int count)
    {
        var moved = ((1u << count) - 1) << at;
        return (flags & ~moved) | ((flags & moved) << 1);
    }

    /// <summary>
    /// The side plane as this file has it, placed on its bone's rest frame, with its bit in the simulator; null when the
    /// simulator doesn't use it or the body lacks its bone.
    /// </summary>
    public static (Vector3 Point, Vector3 Normal, uint Bit)? Plane(PhybCollision shapes, PhybSimulator simulator,
        IReadOnlyDictionary<string, PhysicsFrame> rest)
    {
        var at = simulator.Collisions.FindIndex(c => c.Name.Text == SidePlane);
        if (at < 0 || shapes.NormalPlanes.FirstOrDefault(p => p.Name.Text == SidePlane) is not { } plane ||
            !rest.TryGetValue(plane.Bone.Text, out var frame))
            return null;
        return (frame.Place(plane.Offset), Vector3.Normalize(frame.Turn(plane.Normal)), 1u << at);
    }

    /// <summary>
    /// Every node but the root, which the animation places, collides with <paramref name="shapeFlags"/>; a node whose
    /// rest place in <paramref name="points"/> is behind <paramref name="plane"/> stops colliding with it, and one whose
    /// place is NaN (not known) keeps the plane as it is. Nodes that collide continuously get the same bits for it.
    /// </summary>
    public static void FlagNodes(PhybChain chain, IReadOnlyList<Vector3> points, uint shapeFlags, (Vector3 Point, Vector3 Normal, uint Bit)? plane)
    {
        for (var i = 0; i < chain.Nodes.Count; i++)
        {
            var node = chain.Nodes[i];
            if (i > 0)
            {
                node.CollisionFlags |= shapeFlags;
                if (node.ContinuousCollisionFlags != 0)
                    node.ContinuousCollisionFlags |= shapeFlags;
            }
            // A lock resting behind the plane would be shoved through the chest to get in front of it.
            if (plane is { } behind && Vector3.Dot(points[i] - behind.Point, behind.Normal) < 0)
            {
                node.CollisionFlags &= ~behind.Bit;
                node.ContinuousCollisionFlags &= ~behind.Bit;
            }
        }
    }

    /// <summary>A spring pulling a back chain's node toward its rest place <paramref name="point"/>, held on <paramref name="back"/>.</summary>
    public static PhybAttract BackAnchor(Vector3 point, PhysicsFrame back, short chain, short node) => new()
    {
        Bone = PhybName.From(BackBone),
        Offset = Vector3.Transform(point - back.Position, Quaternion.Conjugate(back.Rotation)),
        Chain = chain,
        Node = node,
        Stiffness = BackStiffness,
    };

    /// <summary>
    /// A spring pulling a side chain's node toward its rest place <paramref name="point"/>, held on <paramref name="back"/>. A rest
    /// place inside the chest shape, or within the node's <paramref name="radius"/> of it, moves out first, so the spring doesn't
    /// pull the lock into the breast.
    /// </summary>
    public static PhybAttract SideAnchor(Vector3 point, PhysicsFrame back, PhybEllipsoid chest, PhysicsFrame chestBone, float radius, short chain, short node)
    {
        var anchor = BackAnchor(SideTarget(point, chest, chestBone, radius), back, chain, node);
        anchor.Stiffness = SideStiffness;
        return anchor;
    }

    /// <summary>Where a side anchor for a node of <paramref name="radius"/> resting at <paramref name="point"/> pulls: see <see cref="SideAnchor"/>.</summary>
    public static Vector3 SideTarget(Vector3 point, PhybEllipsoid chest, PhysicsFrame chestBone, float radius)
        => OutOf(chest, chestBone, point, radius + ChestClearance);

    /// <summary>
    /// How far <paramref name="point"/> rests from the nearest shape that <paramref name="node"/> of <paramref name="simulator"/>
    /// collides with, all of them on the body's rest frames: the largest radius the node can have without being pushed at rest.
    /// Infinity when it collides with nothing, 0 when a shape can't be placed. Negative inside a shape or behind a plane. For an
    /// ellipsoid it is never more than the true distance. Beside <paramref name="chest"/>, the shape a side node's anchor keeps
    /// clear of, there is <see cref="ChestClearance"/> less, so a node grown to its room keeps its anchor at its rest place.
    /// </summary>
    public static float Room(PhybCollision shapes, PhybSimulator simulator, PhybNode node, Vector3 point, IReadOnlyDictionary<string, PhysicsFrame> rest,
        PhybEllipsoid? chest = null)
    {
        var room = float.PositiveInfinity;
        for (var i = 0; i < simulator.Collisions.Count; i++)
            if ((node.CollisionFlags & (1u << i)) != 0)
            {
                var name = simulator.Collisions[i].Name;
                var clearance = chest is not null && name.Equals(chest.Name) ? ChestClearance : 0;
                room = MathF.Min(room, (Distance(shapes, name, point, rest) ?? 0) - clearance);
            }
        return room;
    }

    /// <summary>How far <paramref name="point"/> is outside the shape of that name, or null when it can't be placed.</summary>
    private static float? Distance(PhybCollision shapes, PhybName name, Vector3 point, IReadOnlyDictionary<string, PhysicsFrame> rest)
    {
        if (shapes.Capsules.FirstOrDefault(s => s.Name.Equals(name)) is { } capsule)
        {
            if (!rest.TryGetValue(capsule.StartBone.Text, out var start) || !rest.TryGetValue(capsule.EndBone.Text, out var end))
                return null;
            var from = start.Place(capsule.StartOffset);
            var axis = end.Place(capsule.EndOffset) - from;
            var t = axis.LengthSquared() < 1e-12f ? 0 : Math.Clamp(Vector3.Dot(point - from, axis) / axis.LengthSquared(), 0, 1);
            return Vector3.Distance(point, from + t * axis) - capsule.Radius;
        }
        if (shapes.Spheres.FirstOrDefault(s => s.Name.Equals(name)) is { } sphere)
            return rest.TryGetValue(sphere.Bone.Text, out var on) ? Vector3.Distance(point, on.Place(sphere.Offset)) - sphere.Thickness : null;
        if (shapes.NormalPlanes.FirstOrDefault(s => s.Name.Equals(name)) is { } plane)
            return rest.TryGetValue(plane.Bone.Text, out var on) && plane.Normal.LengthSquared() > 1e-12f
                ? Vector3.Dot(point - on.Place(plane.Offset), Vector3.Normalize(on.Turn(plane.Normal))) - plane.Thickness : null;
        if (shapes.Ellipsoids.FirstOrDefault(s => s.Name.Equals(name)) is { } ellipsoid && rest.TryGetValue(ellipsoid.Bone.Text, out var bone))
        {
            var (reach, shortest) = Reach(ellipsoid, bone.OffsetTo(point) - ellipsoid.Offset4);
            return shortest > 0 ? (reach - 1) * shortest : null;
        }
        return null;
    }

    /// <summary>How far out <paramref name="local"/> (from the shape's centre, in its bone's space) is, 1 on the surface, and the shortest half-axis.</summary>
    private static (float Reach, float Shortest) Reach(PhybEllipsoid shape, Vector3 local)
    {
        Vector3[] axes = [shape.Offset1 * shape.Radius, shape.Offset2 * shape.Radius, shape.Offset3 * shape.Radius];
        return (MathF.Sqrt(axes.Sum(axis => MathF.Pow(Vector3.Dot(local, axis) / axis.LengthSquared(), 2))), axes.Min(axis => axis.Length()));
    }

    /// <summary>
    /// <paramref name="point"/> moved straight out from the centre of <paramref name="shape"/>, which sits on <paramref name="bone"/>,
    /// until it is <paramref name="clearance"/> clear of it, counted along the shortest half-axis; as it is when already that clear.
    /// </summary>
    private static Vector3 OutOf(PhybEllipsoid shape, PhysicsFrame bone, Vector3 point, float clearance)
    {
        var local = bone.ToLocal(point) - shape.Offset4;
        var (reach, shortest) = Reach(shape, local);
        if (!(shortest > 0))
            return point;
        var needed = 1 + clearance / shortest;
        // A point at the very centre has no way out to move along.
        if (reach >= needed || !(reach > 1e-6f))
            return point;
        return bone.ToModel(local * (needed / reach) + shape.Offset4);
    }
}
