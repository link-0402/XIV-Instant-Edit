using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Skeletons;

/// <summary>
/// The physics file of a custom hair skeleton: one simulator per chain kind (side hair per side), each
/// chain's bones as nodes followed by an unnamed tip, values from the kind's preset, and the collision
/// shapes vanilla hair of that kind uses, copied from the race's h0182 physics.
/// </summary>
internal static class HairPhysicsBuilder
{
    // Simulator order; Left only matters for side hair.
    private static readonly (string Kind, bool Left)[] Simulators =
        [("bangs", true), ("back", true), ("ponytail", true), ("bun", true), ("side", true), ("side", false)];

    /// <summary><c>chara/human/c0801/skeleton/hair/h4321/phy_c0801h4321.phyb</c>; the mod holds it under <see cref="PenumbraMods.HairSkeletonFiles.ContentPath"/>.</summary>
    public static string PhysicsPath(int genderRace, int skeletonId)
        => $"chara/human/c{genderRace:D4}/skeleton/hair/h{skeletonId:D4}/phy_c{genderRace:D4}h{skeletonId:D4}.phyb";

    /// <summary>
    /// Builds the physics for a validated rig. <paramref name="bones"/> is <see cref="HairSkeletonLayout.Bones"/>'s
    /// output. Without chains the file turns physics off. Without <paramref name="donor"/> nothing collides;
    /// a shape the donor lacks is left out with a note. <paramref name="previous"/> is the file the last export
    /// wrote: a chain over the same bones in the same group keeps its tuning (axes and tip offset are rebuilt),
    /// its simulator keeps that simulator's settings, and a copied shape keeps the previous file's shape of
    /// the same name and type. <paramref name="previousKinds"/> are the chain kinds that export recorded, by
    /// first bone; when given, a chain keeps its tuning only if its kind is unchanged. The previous file counts
    /// only when <paramref name="previousVersion"/> is <see cref="HairPhysicsPresets.Version"/>, so older tuning
    /// takes the current presets.
    /// With <paramref name="body"/>, back chains (not ponytails) are pulled toward <c>j_sebo_b</c>, side hair collides
    /// with its chest shapes and back hair with its butt shapes. Side hair with chest shapes stops colliding with
    /// <c>sidehair_nplane</c> on nodes that rest behind it, and is pulled toward <c>j_sebo_b</c> outside the chest.
    /// Neighbouring ponytail chains, and neighbouring side chains on each side, are tied together by soft springs
    /// (<see cref="LinkNeighbours"/>), with or without a body; back chains are not.
    /// Back hair and ponytails collide with the donor's shoulders; with a body that has a back yoke (<see cref="HairBodyFit.Yoke"/>)
    /// the right shoulder is the left one mirrored and the yoke lies between them. Buns collide with nothing and get no anchors or springs.
    /// Anchors, springs, body shapes and the back shoulders are always rebuilt.
    /// A node whose hair reaches past it toward the body (<see cref="HairSkeletonChainRequest.Reach"/>) is as big as that reach, up to
    /// <see cref="HairPhysicsPresets.MaxRadius"/> and to the room it has at rest (<see cref="HairBodyShapes.Room"/>), and never smaller
    /// than its preset; so what is kept out of the body is the hair, not the bone inside it. <paramref name="radii"/> takes these sizes by
    /// first bone, root to tip, for the record. <paramref name="previousRadii"/> are the sizes that record holds for the previous
    /// file (the presets' without one): a node that has another size now was sized by the user and keeps it.
    /// </summary>
    public static PhybFile Build(HairSkeletonRequest rig, ImmutableArray<SkeletonBone> bones, PhybFile? donor, PhybFile? previous,
        int? previousVersion, ICollection<string> notes, IReadOnlyDictionary<string, string>? previousKinds = null, HairBody? body = null,
        IReadOnlyDictionary<string, float[]>? previousRadii = null, IDictionary<string, float[]>? radii = null)
    {
        if (rig.Chains is not { Count: > 0 } chains)
            return new PhybFile { Version = 0, DataType = 0 };
        if (previousVersion != HairPhysicsPresets.Version)
            previous = null;
        var model = HairSkeletonLayout.ModelSpace(bones);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < bones.Length; i++)
            index[bones[i].Name] = i;
        // Game +X is the character's left.
        bool IsLeft(HairSkeletonChainRequest chain) => model[index[chain.Bones![0]]].Position.X >= 0;

        var file = new PhybFile();
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var kept = 0;
        foreach (var (kind, left) in Simulators)
        {
            var members = chains.Where(chain => chain.Kind == kind && (kind != "side" || IsLeft(chain) == left)).ToList();
            if (members.Count == 0)
                continue;
            var simulator = new PhybSimulator { Group = HairPhysicsPresets.Group(kind, left) };
            if (donor is not null)
                foreach (var name in HairPhysicsPresets.Shapes(kind, left))
                {
                    // Mirrored shoulders need the yoke between them, or the back hair slides into a seam (seen in game, 2026-11-13).
                    if (BackShoulders.Contains(name) ? CopyShoulder(donor.Collision, file.Collision, name, body?.Yoke is not null ? body.Rest : null)
                            : CopyShape(donor.Collision, previous?.Collision, file.Collision, name))
                        simulator.Collisions.Add(new PhybCollisionRef { Name = PhybName.From(name), Type = PhybCollisionType.Outside });
                    else if (missing.Add(name))
                        notes.Add($"The game's hair physics has no {name}, so the hair doesn't collide with it.");
                }
            var flags = (1u << simulator.Collisions.Count) - 1;
            // The body's shapes come after the copied ones, on every node but the root, which the animation places.
            IReadOnlyList<PhybEllipsoid> shapes = kind switch
            {
                // Each side's lock collides with its own side's breast, as tested in game.
                "side" => body?.Chest.Where(shape => shape.Name.Text.EndsWith(left ? "_l" : "_r", StringComparison.Ordinal)).ToList() ?? [],
                "back" => body?.Butt ?? [],
                _ => [],
            };
            var shapeFlags = HairBodyShapes.AddShapes(file, simulator, shapes);
            // Back hair and ponytails share the shoulders, so both get the yoke between them.
            if (kind is "back" or "ponytail" && body?.Yoke is { } yoke)
                shapeFlags |= HairBodyShapes.AddCapsule(file, simulator, yoke);
            var plane = kind == "side" && shapes.Count > 0 ? HairBodyShapes.Plane(file.Collision, simulator, body!.Rest) : null;
            var preset = HairPhysicsPresets.For(kind);
            PhybSimulator? tuned = null;
            var rests = new List<List<Vector3>>();
            foreach (var chain in members)
            {
                var built = Chain(chain, preset, bones, model, index, flags);
                var points = RestPoints(chain, model, index);
                rests.Add(points);
                HairBodyShapes.FlagNodes(built, points, shapeFlags, plane);
                var presets = built.Nodes.Select(node => node.Radius).ToArray();
                var written = presets;
                if (Previous(previous, simulator.Group, chain, previousKinds) is (var owner, var old))
                {
                    // Collision bits index the simulator's refs, so they only carry over to the same refs.
                    var sameRefs = owner.Collisions.Select(c => c.Name).SequenceEqual(simulator.Collisions.Select(c => c.Name));
                    Keep(old, built, sameRefs);
                    if (previousRadii is not null && previousRadii.TryGetValue(chain.Bones![0], out var recorded) && recorded.Length == presets.Length)
                        written = recorded;
                    tuned ??= owner;
                    kept++;
                }
                var fitted = Radii(chain, presets, file.Collision, simulator, built, points, body, kind == "side" ? shapes.FirstOrDefault() : null);
                for (var i = 0; i < fitted.Length; i++)
                    if (MathF.Abs(built.Nodes[i].Radius - written[i]) <= SameRadius)
                        built.Nodes[i].Radius = fitted[i];
                radii?.TryAdd(chain.Bones![0], fitted);
                simulator.Chains.Add(built);
                // Back hair hangs from the back as well as the head, as vanilla back hair does.
                if (kind == "back" && body is not null && body.Rest.TryGetValue(HairBodyShapes.BackBone, out var back))
                    foreach (var node in new[] { built.Nodes.Count - 2, built.Nodes.Count - 1 })
                        simulator.Attracts.Add(HairBodyShapes.BackAnchor(points[node], back, (short)(simulator.Chains.Count - 1), (short)node));
                // Side hair over a chest is held by the back too, on every node but the root, outside the chest.
                if (kind == "side" && shapes.Count > 0 && body!.Rest.TryGetValue(HairBodyShapes.BackBone, out var upper) &&
                    body.Rest.TryGetValue(shapes[0].Bone.Text, out var breast))
                    for (var node = 1; node < built.Nodes.Count; node++)
                        simulator.Attracts.Add(HairBodyShapes.SideAnchor(points[node], upper, shapes[0], breast, built.Nodes[node].Radius,
                            (short)(simulator.Chains.Count - 1), (short)node));
            }
            // Ponytail and side strands stay together; back hair swings free.
            if (kind is "ponytail" or "side")
                LinkNeighbours(simulator, rests);
            if (tuned is not null)
            {
                simulator.Gravity = tuned.Gravity;
                simulator.Wind = tuned.Wind;
                simulator.ConstraintLoop = tuned.ConstraintLoop;
                simulator.CollisionLoop = tuned.CollisionLoop;
                simulator.Flags = tuned.Flags;
            }
            file.Simulators.Add(simulator);
        }
        if (kept > 0)
            notes.Add($"Kept your physics settings for {kept} of {file.Simulators.Sum(s => s.Chains.Count)} chains.");
        file.DataType = file.Collision.IsEmpty ? 2u : 3u;
        return file;
    }

    /// <summary>Two radii this close are the same one, read back.</summary>
    private const float SameRadius = 1e-6f;

    /// <summary>
    /// The sizes of a chain's nodes: the <paramref name="presets"/>, grown to the hair's reach where there is room (<see cref="Build"/>).
    /// The root keeps its preset, as the animation places it, and without a body there is no telling how much room there is.
    /// <paramref name="chest"/> is the shape side hair's anchors keep clear of.
    /// </summary>
    private static float[] Radii(HairSkeletonChainRequest chain, float[] presets, PhybCollision shapes, PhybSimulator simulator, PhybChain built,
        List<Vector3> points, HairBody? body, PhybEllipsoid? chest)
    {
        var result = presets.ToArray();
        if (chain.Reach is { } reach && body is not null && simulator.Collisions.Count > 0)
            for (var i = 1; i < result.Length; i++)
            {
                var room = HairBodyShapes.Room(shapes, simulator, built.Nodes[i], points[i], body.Rest, chest);
                result[i] = MathF.Max(presets[i], MathF.Min(MathF.Min(reach[i], HairPhysicsPresets.MaxRadius), room));
            }
        return result;
    }

    /// <summary>Chains farther apart than this (mean gap of their moving nodes) aren't tied, so two tails stay apart.</summary>
    public const float LinkReach = 0.08f;

    /// <summary>
    /// Stretch and compress stiffness of the springs between chains: soft, so the strands still flow a little.
    /// Picked in game on 2026-11-12 (side locks over a dance): 0.1 cut the spread of tied chains by a quarter and
    /// their worst stray from 9 to 5.5 cm; vanilla's 8 (c1601 h0202) made the hair feel static.
    /// </summary>
    public const float LinkStiffness = 0.1f;

    /// <summary>
    /// Ties chains within <see cref="LinkReach"/> of each other into one group, closest pairs first and each
    /// group joined once (a spanning tree, so a wide tail doesn't split into two untied halves). For each tied
    /// pair every moving node (not the root) gets a spring to the nearest moving node of the other chain, both
    /// ways, so chains of different lengths pair by place. <paramref name="rests"/> are the chains' rest places
    /// in simulator order. Connectors don't hold chains together (measured in game), so none are written.
    /// </summary>
    private static void LinkNeighbours(PhybSimulator simulator, List<List<Vector3>> rests)
    {
        float OneWay(int a, int b) => rests[a].Skip(1).Average(p => rests[b].Skip(1).Min(q => Vector3.Distance(p, q)));
        float Gap(int a, int b) => (OneWay(a, b) + OneWay(b, a)) / 2;
        int Nearest(List<Vector3> chain, Vector3 point)
            => Enumerable.Range(1, chain.Count - 1).MinBy(node => Vector3.Distance(chain[node], point));
        var group = Enumerable.Range(0, rests.Count).ToArray();
        int Group(int chain) => group[chain] == chain ? chain : group[chain] = Group(group[chain]);
        var pairs = new List<(int A, int B)>();
        var candidates = Enumerable.Range(0, rests.Count)
            .SelectMany(a => Enumerable.Range(a + 1, rests.Count - a - 1).Select(b => (A: a, B: b, Gap: Gap(a, b))))
            .Where(pair => pair.Gap <= LinkReach).OrderBy(pair => pair.Gap).ThenBy(pair => pair.A).ThenBy(pair => pair.B);
        foreach (var (a, b, _) in candidates)
            if (Group(a) != Group(b))
            {
                group[Group(a)] = Group(b);
                pairs.Add((a, b));
            }
        foreach (var (a, b) in pairs)
        {
            var links = new List<(int A, int B)>();
            for (var node = 1; node < rests[a].Count; node++)
                links.Add((node, Nearest(rests[b], rests[a][node])));
            for (var node = 1; node < rests[b].Count; node++)
                if (!links.Contains((Nearest(rests[a], rests[b][node]), node)))
                    links.Add((Nearest(rests[a], rests[b][node]), node));
            foreach (var (nodeA, nodeB) in links)
                simulator.Springs.Add(new PhybSpring
                {
                    Chain1 = (short)a, Node1 = (short)nodeA, Chain2 = (short)b, Node2 = (short)nodeB,
                    StretchStiffness = LinkStiffness, CompressStiffness = LinkStiffness,
                });
        }
    }

    /// <summary>
    /// The previous file's chain over the same bones in a simulator of that group, with its simulator; none
    /// when <paramref name="kinds"/> are recorded and name another kind for the chain's first bone.
    /// </summary>
    private static (PhybSimulator Simulator, PhybChain Chain)? Previous(PhybFile? previous, byte group,
        HairSkeletonChainRequest request, IReadOnlyDictionary<string, string>? kinds)
    {
        if (previous is null)
            return null;
        // Back, ponytail and bun share a group, so only the recorded kind tells a changed kind apart.
        if (kinds is not null && (!kinds.TryGetValue(request.Bones![0], out var kind) || kind != request.Kind))
            return null;
        foreach (var simulator in previous.Simulators.Where(s => s.Group == group))
            foreach (var chain in simulator.Chains)
                if (chain.Nodes.Where(n => !n.Bone.IsEmpty).Select(n => n.Bone.Text).SequenceEqual(request.Bones!, StringComparer.Ordinal))
                    return (simulator, chain);
        return null;
    }

    /// <summary>
    /// Copies the tuning of a previous chain over the same bones; axes and the tip offset stay the rig's,
    /// and collision bits stay the fresh ones unless <paramref name="sameRefs"/>.
    /// </summary>
    private static void Keep(PhybChain old, PhybChain chain, bool sameRefs)
    {
        chain.Dampening = old.Dampening;
        chain.MaxSpeed = old.MaxSpeed;
        chain.Friction = old.Friction;
        chain.CollisionDampening = old.CollisionDampening;
        chain.RepulsionStrength = old.RepulsionStrength;
        chain.Type = old.Type;
        var named = old.Nodes.Where(n => !n.Bone.IsEmpty).ToList();
        for (var i = 0; i < named.Count; i++)
            Keep(named[i], chain.Nodes[i], sameRefs);
        if (old.Nodes[^1].Bone.IsEmpty)
            Keep(old.Nodes[^1], chain.Nodes[^1], sameRefs);
    }

    private static void Keep(PhybNode old, PhybNode node, bool sameRefs)
    {
        node.Radius = old.Radius;
        node.AttractByAnimation = old.AttractByAnimation;
        node.WindScale = old.WindScale;
        node.GravityScale = old.GravityScale;
        node.ConeMaxAngle = old.ConeMaxAngle;
        node.ConstraintPlaneNormal = old.ConstraintPlaneNormal;
        if (!sameRefs)
            return;
        node.CollisionFlags = old.CollisionFlags;
        node.ContinuousCollisionFlags = old.ContinuousCollisionFlags;
    }

    /// <summary>
    /// Nodes for the chain's bones, each with its cone axis pointing at the next node in its parent's
    /// space, then the tip. Cones narrow on chains longer than the preset's reference length, unless the node's preset keeps them.
    /// </summary>
    private static PhybChain Chain(HairSkeletonChainRequest request, HairPhysicsPreset preset, ImmutableArray<SkeletonBone> bones,
        IReadOnlyList<(Vector3 Position, Quaternion Rotation)> model, Dictionary<string, int> index, uint flags)
    {
        var path = request.Bones!.Select(name => index[name]).ToList();
        var points = RestPoints(request, model, index);
        var tip = points[^1];
        var length = 0f;
        for (var i = 1; i < points.Count; i++)
            length += Vector3.Distance(points[i - 1], points[i]);
        var scale = Math.Clamp(preset.ReferenceLength / length, 0.5f, 1f);

        var last = model[path[^1]];
        var chain = new PhybChain
        {
            Dampening = preset.Dampening,
            MaxSpeed = HairPhysicsPresets.MaxSpeed,
            Friction = preset.Friction,
            CollisionDampening = HairPhysicsPresets.CollisionDampening,
            RepulsionStrength = HairPhysicsPresets.RepulsionStrength,
            LastBoneOffset = Vector3.Transform(tip - last.Position, Quaternion.Conjugate(last.Rotation)),
            Type = 0,
        };
        for (var i = 0; i < path.Count; i++)
        {
            var bone = bones[path[i]];
            var axis = Vector3.Transform(points[i + 1] - points[i], Quaternion.Conjugate(model[bone.Parent].Rotation));
            // Validation keeps chain bones 1 mm apart; a shorter step has no direction, and Normalize would give NaN.
            axis = axis.Length() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(axis);
            chain.Nodes.Add(Node(PhybName.From(bone.Name), i == 0 ? preset.Root : preset.Middle, scale, axis, flags));
        }
        chain.Nodes.Add(Node(PhybName.Empty, preset.Tip, scale, Vector3.UnitX, flags));
        return chain;
    }

    /// <summary>Each node's rest place in model space: the chain's bones, then its tip.</summary>
    private static List<Vector3> RestPoints(HairSkeletonChainRequest request, IReadOnlyList<(Vector3 Position, Quaternion Rotation)> model,
        Dictionary<string, int> index)
        => request.Bones!.Select(name => model[index[name]].Position).Append(new Vector3(request.Tip![0], request.Tip[1], request.Tip[2])).ToList();

    private static PhybNode Node(PhybName bone, HairNodePreset preset, float scale, Vector3 axis, uint flags) => new()
    {
        Bone = bone,
        Radius = preset.Radius,
        AttractByAnimation = preset.AttractByAnimation,
        WindScale = preset.WindScale,
        GravityScale = preset.GravityScale,
        // A 180 degree cone is a free swing and stays one.
        ConeMaxAngle = preset.ConeDegrees >= 180 ? MathF.PI : PhysicsTemplates.Radians(preset.ConeDegrees * (preset.Narrows ? scale : 1)),
        ConeAxisOffset = axis,
        CollisionFlags = flags,
        ContinuousCollisionFlags = 0,
    };

    /// <summary>Back hair's shoulders, always rebuilt from the donor so a re-export doesn't keep a lopsided right one.</summary>
    private static readonly string[] BackShoulders = ["hair_capsule_sako_l", "hair_capsule_sako_r"];

    /// <summary>
    /// Copies the donor's back shoulder of that name once, never the previous file's. With <paramref name="rest"/>, the right one is the left
    /// one mirrored (<see cref="HairBodyShapes.MirrorShoulder"/>); the donor's right one when it can't be. False when the donor has none.
    /// </summary>
    private static bool CopyShoulder(PhybCollision donor, PhybCollision target, string name, IReadOnlyDictionary<string, PhysicsFrame>? rest)
    {
        if (target.Names.Any(shape => shape.Text == name))
            return true;
        if (name == BackShoulders[1] && rest is not null &&
            target.Capsules.FirstOrDefault(s => s.Name.Text == BackShoulders[0]) is { } left &&
            HairBodyShapes.MirrorShoulder(left, rest) is { } mirrored)
        {
            target.Capsules.Add(mirrored);
            return true;
        }
        return CopyShape(donor, null, target, name);
    }

    /// <summary>
    /// Copies the donor's capsule, sphere or plane of that name once, or the previous file's shape of that
    /// name and type when it has one; false when the donor has none.
    /// </summary>
    private static bool CopyShape(PhybCollision donor, PhybCollision? previous, PhybCollision target, string name)
    {
        bool Named(PhybName shape) => shape.Text == name;
        if (target.Names.Any(Named))
            return true;
        if (donor.Capsules.FirstOrDefault(s => Named(s.Name)) is { } capsule)
            target.Capsules.Add((previous?.Capsules.FirstOrDefault(s => Named(s.Name)) ?? capsule).Clone());
        else if (donor.Spheres.FirstOrDefault(s => Named(s.Name)) is { } sphere)
            target.Spheres.Add((previous?.Spheres.FirstOrDefault(s => Named(s.Name)) ?? sphere).Clone());
        else if (donor.NormalPlanes.FirstOrDefault(s => Named(s.Name)) is { } plane)
            target.NormalPlanes.Add((previous?.NormalPlanes.FirstOrDefault(s => Named(s.Name)) ?? plane).Clone());
        else
            return false;
        return true;
    }
}
