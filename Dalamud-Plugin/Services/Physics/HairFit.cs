using System.Numerics;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Physics;

/// <summary>
/// Fit to my body for a hair's physics file: the hair export's body step (<see cref="HairBodyShapes"/>) on the file as it was
/// loaded. The chest and butt shapes take the measured body's values, side hair gains its side's chest shape, back hair held by
/// the back gains the butt shapes, and springs to body bones pull toward their nodes' rest places. Side hair over its chest is
/// held by the back on every node but the root, outside the chest, as the export holds it. Tuning stays as it is.
/// </summary>
internal static class HairFit
{
    private const byte BackGroup = 23, LeftGroup = 24, RightGroup = 25;
    private const int MaxDepth = 512;
    private const int MaxShapes = 32;
    private const string CrowdedNote = "Some hair has too many collision shapes to add chest or butt collision.";
    private const string NoRestCollisionNote = "Some hair points have no rest position, so their collision was left unchanged.";
    private const string NoRestSpringNote = "Some hair points have no rest position, so their springs were left unchanged.";

    /// <summary> Fits <paramref name="file"/> to <paramref name="body"/> in place; the notes say what couldn't be fitted. </summary>
    public static IReadOnlyList<string> Apply(PhybFile file, HairBody body, PhysicsSkeleton skeleton)
    {
        // A shape the file has takes the body's values where it is, so every ref to it keeps its bit.
        foreach (var shape in body.Chest.Concat(body.Butt))
        {
            var at = file.Collision.Ellipsoids.FindIndex(e => e.Name.Equals(shape.Name));
            if (at >= 0)
                file.Collision.Ellipsoids[at] = shape.Clone();
        }
        bool crowded = false, noRestCollision = false, noRestSpring = false;
        foreach (var simulator in file.Simulators)
        {
            // A turned-off area stays as it is, as the body's fit leaves it.
            if (simulator.Excluded)
                continue;
            var points = simulator.Chains.Select(chain => chain.Nodes.Select((_, node) => RestPoint(chain, node, skeleton, body.Rest)).ToList()).ToList();
            var side = simulator.Group is LeftGroup or RightGroup;
            var chest = simulator.Group == LeftGroup ? "hair_mune_l" : "hair_mune_r";
            // Side hair collides with its own side's breast; back hair with the butt only when the back holds it (a ponytail swings free).
            IEnumerable<PhybEllipsoid> wanted = side
                ? body.Chest.Where(shape => shape.Name.Text == chest)
                : simulator.Group == BackGroup && HeldByBack(simulator) ? body.Butt : [];
            var missing = wanted.Where(shape => !simulator.Collisions.Any(c => c.Name.Equals(shape.Name))).ToList();
            var shapeFlags = 0u;
            if (missing.Count > 0)
            {
                // Collision bits are a 32-bit mask over the simulator's refs, then each chain's own.
                if (simulator.Collisions.Count + missing.Count + simulator.Chains.Select(c => c.Collisions.Count).DefaultIfEmpty(0).Max() <= MaxShapes)
                    shapeFlags = HairBodyShapes.AddShapes(file, simulator, missing);
                else
                    crowded = true;
            }
            // The plane test runs whenever side hair has its chest shape, so a later fit finishes what an earlier one couldn't place.
            var plane = side && simulator.Collisions.Any(c => c.Name.Text == chest) ? HairBodyShapes.Plane(file.Collision, simulator, body.Rest) : null;
            if (shapeFlags != 0 || plane is not null)
                for (var c = 0; c < simulator.Chains.Count; c++)
                {
                    noRestCollision |= plane is not null && points[c].Any(point => point is null);
                    // A point with no rest place is NaN, which keeps its plane bit.
                    HairBodyShapes.FlagNodes(simulator.Chains[c], points[c].Select(point => point ?? new Vector3(float.NaN)).ToList(), shapeFlags, plane);
                }
            // Side hair over its chest is held by the back, outside the chest, as the export holds it.
            var chestShape = side && simulator.Collisions.Any(c => c.Name.Text == chest) ? file.Collision.Ellipsoids.FirstOrDefault(e => e.Name.Text == chest) : null;
            PhysicsFrame breast = default, upper = default;
            var anchored = chestShape is not null && body.Rest.TryGetValue(chestShape.Bone.Text, out breast) &&
                           skeleton.HasBody(HairBodyShapes.BackBone) && body.Rest.TryGetValue(HairBodyShapes.BackBone, out upper);
            foreach (var attract in simulator.Attracts)
            {
                // A negative stiffness lifts the node off its rest place on purpose.
                if (attract.Stiffness < 0 || !skeleton.HasBody(attract.Bone.Text) || !body.Rest.TryGetValue(attract.Bone.Text, out var frame))
                    continue;
                if (attract.Chain >= 0 && attract.Chain < points.Count && attract.Node >= 0 && attract.Node < points[attract.Chain].Count &&
                    points[attract.Chain][attract.Node] is { } point)
                {
                    if (anchored && attract.Bone.Text == HairBodyShapes.BackBone)
                        point = HairBodyShapes.SideTarget(point, chestShape!, breast, simulator.Chains[attract.Chain].Nodes[attract.Node].Radius);
                    attract.Offset = Vector3.Transform(point - frame.Position, Quaternion.Conjugate(frame.Rotation));
                }
                else
                    noRestSpring = true;
            }
            if (anchored)
                for (var c = 0; c < simulator.Chains.Count; c++)
                    for (var n = 1; n < simulator.Chains[c].Nodes.Count; n++)
                    {
                        if (simulator.Attracts.Any(a => a.Chain == c && a.Node == n))
                            continue;
                        if (points[c][n] is { } point)
                            simulator.Attracts.Add(HairBodyShapes.SideAnchor(point, upper, chestShape!, breast, simulator.Chains[c].Nodes[n].Radius, (short)c, (short)n));
                        else
                            noRestSpring = true;
                    }
        }
        var notes = new List<string>();
        if (crowded)
            notes.Add(CrowdedNote);
        if (noRestCollision)
            notes.Add(NoRestCollisionNote);
        if (noRestSpring)
            notes.Add(NoRestSpringNote);
        return notes;
    }

    /// <summary>
    /// Where node <paramref name="node"/> of the chain rests in model space: a named node at its bone, the unnamed tip at the
    /// chain's tip offset from the last named node before it. Null when a bone's rest place doesn't lead to a body bone.
    /// </summary>
    public static Vector3? RestPoint(PhybChain chain, int node, PhysicsSkeleton skeleton, IReadOnlyDictionary<string, PhysicsFrame> bodyRest)
    {
        if (node < 0 || node >= chain.Nodes.Count)
            return null;
        if (!chain.Nodes[node].Bone.IsEmpty)
            return Frame(chain.Nodes[node].Bone.Text, skeleton, bodyRest)?.Position;
        var last = chain.Nodes.FindLastIndex(node, n => !n.Bone.IsEmpty);
        return last >= 0 && Frame(chain.Nodes[last].Bone.Text, skeleton, bodyRest) is { } frame ? frame.Place(chain.LastBoneOffset) : null;
    }

    /// <summary> Back hair the back holds: a spring to a <c>j_sebo_*</c> bone, or the butt shapes already. </summary>
    private static bool HeldByBack(PhybSimulator simulator)
        => simulator.Attracts.Any(attract => attract.Bone.Text.StartsWith("j_sebo_", StringComparison.Ordinal)) ||
           simulator.Collisions.Any(c => c.Name.Text is "hair_shiri_l" or "hair_shiri_r");

    /// <summary>
    /// A bone's rest frame in model space: its rest places composed up its parents to the first body bone, placed on that bone's
    /// <paramref name="bodyRest"/> frame, as <see cref="PhysicsBody.RestPose"/> composes them.
    /// </summary>
    private static PhysicsFrame? Frame(string bone, PhysicsSkeleton skeleton, IReadOnlyDictionary<string, PhysicsFrame> bodyRest)
    {
        var path = new List<PhysicsBone>();
        var name = bone;
        PhysicsFrame frame;
        while (!bodyRest.TryGetValue(name, out frame))
        {
            if (path.Count >= MaxDepth || skeleton.Rest(name) is not { } rest)
                return null;
            path.Add(rest);
            name = rest.Parent;
        }
        for (var i = path.Count - 1; i >= 0; i--)
            frame = PhysicsFrame.Rest(frame.Position + Vector3.Transform(path[i].Position, frame.Rotation),
                Quaternion.Normalize(frame.Rotation * Quaternion.Normalize(path[i].Rotation)));
        return frame;
    }
}
