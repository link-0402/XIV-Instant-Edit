namespace InstantEdit.Services.Physics;

/// <summary> How many of some chains' moving points bump into a shape. </summary>
internal enum PhysicsBumps
{
    None,
    Some,
    All,
}

/// <summary>
/// Which shapes a chain's moving points bump into. Each point has a bit per shape: bit n names the
/// simulator's shape n, and the bits after the simulator's shapes name the chain's own (the game's
/// gear files set bit 2 for a chain shape after two simulator shapes). The continuous collision bits
/// copy the collision bits wherever a file uses them. Bits past both lists name nothing; presets often
/// set them (255 for two shapes), and an edit here drops them. Connectors have bits too, over the
/// simulator's shapes only (the game's skirts set bits 2 and 3 for the thighs), so they move along
/// when a simulator shape joins or leaves the list, and a shape a connector uses stays listed.
/// Ticking or unticking a shape also sets or clears it on connectors between two of the chosen chains.
/// </summary>
internal static class PhysicsCollisions
{
    /// <summary> A point has 32 bits, so a chain can bump into 32 shapes at most. </summary>
    public const int MaxShapes = 32;

    /// <summary> The shape each of a chain's collision bits names, from bit 0. </summary>
    public static IReadOnlyList<PhybCollisionRef> BitShapes(PhybSimulator simulator, PhybChain chain)
        => simulator.Collisions.Concat(chain.Collisions).Take(MaxShapes).ToList();

    /// <summary> The shapes a moving point bumps into, by its bits. </summary>
    public static IEnumerable<PhybCollisionRef> Shapes(PhybSimulator simulator, PhybChain chain, PhybNode node)
    {
        var shapes = BitShapes(simulator, chain);
        for (var bit = 0; bit < shapes.Count; bit++)
            if ((node.CollisionFlags & (1u << bit)) != 0)
                yield return shapes[bit];
    }

    /// <summary> Whether every, some or none of the chains' moving points bump into <paramref name="shape"/>. </summary>
    public static PhysicsBumps State(PhybFile file, IEnumerable<(int Simulator, int Chain)> chains, string shape)
    {
        int points = 0, bumping = 0;
        foreach (var (simulator, chain) in Valid(file, chains))
            foreach (var node in chain.Nodes.Skip(1))
            {
                points++;
                if (Shapes(simulator, chain, node).Any(reference => reference.Name.Text == shape))
                    bumping++;
            }
        return bumping == 0 ? PhysicsBumps.None : bumping == points ? PhysicsBumps.All : PhysicsBumps.Some;
    }

    /// <summary> Whether any of the chains has a moving point, so ticking or unticking a shape changes something. </summary>
    public static bool HasPoints(PhybFile file, IEnumerable<(int Simulator, int Chain)> chains) => Valid(file, chains).Any();

    /// <summary> Whether <see cref="Add"/> would succeed, without changing anything. </summary>
    public static bool CanAdd(PhybFile file, IEnumerable<(int Simulator, int Chain)> chains, string shape)
    {
        foreach (var simulator in Valid(file, chains).Select(target => target.Simulator).Distinct())
            if (!CanList(file, simulator, shape))
                return false;
        return true;
    }

    // Whether the simulator lists the shape within the 32 bits, or can list it.
    private static bool CanList(PhybFile file, PhybSimulator simulator, string shape)
    {
        var listed = simulator.Collisions.FindIndex(reference => reference.Name.Text == shape);
        return listed < MaxShapes && (listed >= 0 || NameOf(file, shape) is not null &&
            !simulator.Chains.Any(chain => simulator.Collisions.Count + chain.Collisions.Count >= MaxShapes));
    }

    // Lists the shape in the simulator when it isn't yet.
    private static void List(PhybFile file, PhybSimulator simulator, string shape)
    {
        if (simulator.Collisions.Any(reference => reference.Name.Text == shape))
            return;
        // The new shape takes the bit after the simulator's shapes, where each chain's own shapes start; they move up one.
        var at = simulator.Collisions.Count;
        Renumber(simulator, bit => bit < at ? bit : bit + 1);
        simulator.Collisions.Add(new PhybCollisionRef { Name = NameOf(file, shape)!, Type = PhybCollisionType.Outside });
    }

    // Sets a shape's bit on a point, also for continuous collision where the point uses it.
    private static void Set(PhybSimulator simulator, PhybNode node, string shape)
    {
        var bit = 1u << simulator.Collisions.FindIndex(reference => reference.Name.Text == shape);
        if (node.ContinuousCollisionFlags != 0)
            node.ContinuousCollisionFlags |= bit;
        node.CollisionFlags |= bit;
    }

    /// <summary>
    /// Makes one moving point bump into <paramref name="shape"/>, listing it in the simulator when it isn't yet; connectors
    /// are left alone. False, with nothing changed, for the root or when a chain would need a 33rd bit.
    /// </summary>
    public static bool AddPoint(PhybFile file, PhysicsPoint point, string shape)
    {
        if (!CanAddPoint(file, point, shape))
            return false;
        var simulator = file.Simulators[point.Simulator];
        List(file, simulator, shape);
        Set(simulator, simulator.Chains[point.Chain].Nodes[point.Node], shape);
        simulator.Flags |= PhybSimulatorFlags.CollisionsHandled;
        return true;
    }

    /// <summary> Whether <see cref="AddPoint"/> would succeed, without changing anything. </summary>
    public static bool CanAddPoint(PhybFile file, PhysicsPoint point, string shape)
        => point.Node >= 1 && PhysicsLinks.Exists(file, point) && CanList(file, file.Simulators[point.Simulator], shape);

    /// <summary> Stops one moving point bumping into <paramref name="shape"/>; a shape nothing bumps into any more leaves its list. </summary>
    public static void RemovePoint(PhybFile file, PhysicsPoint point, string shape)
    {
        if (point.Node < 1 || !PhysicsLinks.Exists(file, point))
            return;
        var simulator = file.Simulators[point.Simulator];
        var chain = simulator.Chains[point.Chain];
        var mask = Mask(BitShapes(simulator, chain), shape);
        chain.Nodes[point.Node].CollisionFlags &= ~mask;
        chain.Nodes[point.Node].ContinuousCollisionFlags &= ~mask;
        Unlist(simulator, [chain], shape);
    }

    /// <summary>
    /// The shape's name as the file has it, keeping its bytes (a name read from a mod may hold letters a new name can't),
    /// else a new name; null when the text can't be one.
    /// </summary>
    private static PhybName? NameOf(PhybFile file, string shape)
        => file.Collision.Names.Concat(file.Simulators.SelectMany(simulator => simulator.Collisions.Concat(simulator.Chains.SelectMany(chain => chain.Collisions))
                   .Select(reference => reference.Name)))
               .FirstOrDefault(name => name.Text == shape)
           ?? (PhybName.IsValid(shape) ? PhybName.From(shape) : null);

    /// <summary>
    /// Makes every moving point of the chains, and every connector between two of them, bump into <paramref name="shape"/>, listing it in the
    /// simulator when it isn't yet. False, with nothing changed, when a chain would need a 33rd bit.
    /// </summary>
    public static bool Add(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> chains, string shape)
    {
        if (!CanAdd(file, chains, shape))
            return false;
        var targets = Valid(file, chains).ToList();
        foreach (var simulator in targets.Select(target => target.Simulator).Distinct())
            List(file, simulator, shape);
        foreach (var (simulator, chain) in targets)
        {
            foreach (var node in chain.Nodes.Skip(1))
                Set(simulator, node, shape);
            simulator.Flags |= PhybSimulatorFlags.CollisionsHandled;
        }
        foreach (var (simulator, connector) in Linking(file, chains))
        {
            var bit = 1u << simulator.Collisions.FindIndex(reference => reference.Name.Text == shape);
            if (connector.ContinuousCollisionFlags != 0)
                connector.ContinuousCollisionFlags |= bit;
            connector.CollisionFlags |= bit;
        }
        return true;
    }

    /// <summary>
    /// Stops every moving point of the chains, and every connector between two of them, bumping into
    /// <paramref name="shape"/>. A simulator or chain shape nothing bumps into any more leaves its list,
    /// and the bits after it move down.
    /// </summary>
    public static void Remove(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> chains, string shape)
    {
        var targets = Valid(file, chains).ToList();
        foreach (var (simulator, chain) in targets)
        {
            var mask = Mask(BitShapes(simulator, chain), shape);
            foreach (var node in chain.Nodes.Skip(1))
            {
                node.CollisionFlags &= ~mask;
                node.ContinuousCollisionFlags &= ~mask;
            }
        }
        // A connector to a chain that isn't being edited keeps its bit, so the shape stays listed for it.
        foreach (var (simulator, connector) in Linking(file, chains))
        {
            var mask = Mask(simulator.Collisions.Take(MaxShapes).ToList(), shape);
            connector.CollisionFlags &= ~mask;
            connector.ContinuousCollisionFlags &= ~mask;
        }
        foreach (var simulator in targets.Select(target => target.Simulator).Distinct())
            Unlist(simulator, targets.Where(target => target.Simulator == simulator).Select(target => target.Chain), shape);
    }

    /// <summary> Takes the shape off the simulator's list once nothing bumps into it, and off the edited chains' own lists. </summary>
    private static void Unlist(PhybSimulator simulator, IEnumerable<PhybChain> edited, string shape)
    {
        for (var index = Math.Min(simulator.Collisions.Count, MaxShapes) - 1; index >= 0; index--)
        {
            if (simulator.Collisions[index].Name.Text != shape || simulator.Chains.Any(chain => Uses(chain, 1u << index)) ||
                simulator.Connectors.Any(connector => ((connector.CollisionFlags | connector.ContinuousCollisionFlags) & (1u << index)) != 0))
                continue;
            // The bits move while the lists still have their old lengths.
            var removed = index;
            Renumber(simulator, bit => bit < removed ? bit : bit == removed ? -1 : bit - 1);
            simulator.Collisions.RemoveAt(index);
        }
        // Only the chains being edited lose an own shape they no longer use.
        foreach (var chain in edited)
            for (var own = chain.Collisions.Count - 1; own >= 0; own--)
            {
                var removed = simulator.Collisions.Count + own;
                if (chain.Collisions[own].Name.Text != shape || removed >= MaxShapes || Uses(chain, 1u << removed))
                    continue;
                Renumber(chain, simulator.Collisions.Count + chain.Collisions.Count, bit => bit < removed ? bit : bit == removed ? -1 : bit - 1);
                chain.Collisions.RemoveAt(own);
            }
    }

    // A point that collides continuously with a shape uses it even without the normal bit.
    private static bool Uses(PhybChain chain, uint bit) => chain.Nodes.Skip(1).Any(node => ((node.CollisionFlags | node.ContinuousCollisionFlags) & bit) != 0);

    // The bits that name the shape.
    private static uint Mask(IReadOnlyList<PhybCollisionRef> shapes, string shape)
    {
        var mask = 0u;
        for (var bit = 0; bit < shapes.Count; bit++)
            if (shapes[bit].Name.Text == shape)
                mask |= 1u << bit;
        return mask;
    }

    /// <summary> The connectors whose two chains are both among <paramref name="chains"/>, with their simulator. </summary>
    private static IEnumerable<(PhybSimulator Simulator, PhybConnector Connector)> Linking(PhybFile file, IEnumerable<(int Simulator, int Chain)> chains)
    {
        foreach (var group in chains.Where(target => target.Simulator >= 0 && target.Simulator < file.Simulators.Count).GroupBy(target => target.Simulator))
        {
            var simulator = file.Simulators[group.Key];
            var edited = group.Select(target => target.Chain).ToHashSet();
            foreach (var connector in simulator.Connectors)
                if (edited.Contains(connector.Chain1) && edited.Contains(connector.Chain2))
                    yield return (simulator, connector);
        }
    }

    private static IEnumerable<(PhybSimulator Simulator, PhybChain Chain)> Valid(PhybFile file, IEnumerable<(int Simulator, int Chain)> chains)
    {
        foreach (var (s, c) in chains.Distinct())
            if (s >= 0 && s < file.Simulators.Count && c >= 0 && c < file.Simulators[s].Chains.Count && file.Simulators[s].Chains[c].Nodes.Count > 1)
                yield return (file.Simulators[s], file.Simulators[s].Chains[c]);
    }

    /// <summary> Moves every chain's and connector's bits by <paramref name="map"/> (-1 drops a bit), over the bits its lists had. </summary>
    private static void Renumber(PhybSimulator simulator, Func<int, int> map)
    {
        foreach (var chain in simulator.Chains)
            Renumber(chain, simulator.Collisions.Count + chain.Collisions.Count, map);
        foreach (var connector in simulator.Connectors)
        {
            connector.CollisionFlags = Map(connector.CollisionFlags, simulator.Collisions.Count, map);
            connector.ContinuousCollisionFlags = Map(connector.ContinuousCollisionFlags, simulator.Collisions.Count, map);
        }
    }

    private static void Renumber(PhybChain chain, int named, Func<int, int> map)
    {
        foreach (var node in chain.Nodes)
        {
            node.CollisionFlags = Map(node.CollisionFlags, named, map);
            node.ContinuousCollisionFlags = Map(node.ContinuousCollisionFlags, named, map);
        }
    }

    // Bits past the named shapes name nothing and are dropped.
    private static uint Map(uint flags, int named, Func<int, int> map)
    {
        var result = 0u;
        for (var bit = 0; bit < Math.Min(named, MaxShapes); bit++)
            if ((flags & (1u << bit)) != 0 && map(bit) is var moved and >= 0 and < MaxShapes)
                result |= 1u << moved;
        return result;
    }
}
