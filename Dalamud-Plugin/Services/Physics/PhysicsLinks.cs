namespace InstantEdit.Services.Physics;

/// <summary> One point of a chain: its area (simulator), chain and node, from 0 (the root, which the animation places). </summary>
internal readonly record struct PhysicsPoint(int Simulator, int Chain, int Node);

/// <summary> What joins a point to something else: Spring is a simulator's attract, Tie its chain-to-chain spring. </summary>
internal enum PhysicsLinkKind
{
    Spring,
    Tie,
    Connector,
    Pin,
    PostAlignment,
}

/// <summary> A link by its place in its simulator's list of that kind. </summary>
internal readonly record struct PhysicsLink(PhysicsLinkKind Kind, int Simulator, int Index);

/// <summary> Everything on a point: its links (springs, ties, connectors, pins, alignments, each by index), the shapes it bumps into, and its twin on the other side. </summary>
internal sealed record PhysicsPointLinks(IReadOnlyList<PhysicsLink> Links, IReadOnlyList<string> Shapes, PhysicsPoint? Twin);

/// <summary>
/// What is attached to a point of a physics file, for the element panel: pure lookups over the file,
/// skipping links whose indices name a chain or point that doesn't exist (files with broken links load).
/// </summary>
internal static class PhysicsLinks
{
    private static readonly PhysicsLinkKind[] Kinds = Enum.GetValues<PhysicsLinkKind>();

    public static bool Exists(PhybFile file, PhysicsPoint point)
        => point.Simulator >= 0 && point.Simulator < file.Simulators.Count && Exists(file.Simulators[point.Simulator], point.Chain, point.Node);

    private static bool Exists(PhybSimulator simulator, int chain, int node)
        => chain >= 0 && chain < simulator.Chains.Count && node >= 0 && node < simulator.Chains[chain].Nodes.Count;

    public static PhysicsPointLinks For(PhybFile file, PhysicsPoint point)
    {
        if (!Exists(file, point))
            return new PhysicsPointLinks([], [], null);
        var simulator = file.Simulators[point.Simulator];
        var links = new List<PhysicsLink>();
        foreach (var kind in Kinds)
            for (var i = 0; i < Count(simulator, kind); i++)
            {
                var link = new PhysicsLink(kind, point.Simulator, i);
                if (Ends(file, link).Contains(point))
                    links.Add(link);
            }
        var chain = simulator.Chains[point.Chain];
        // The root is placed by the animation, so only moving points bump into shapes.
        IReadOnlyList<string> shapes = point.Node == 0
            ? []
            : PhysicsCollisions.Shapes(simulator, chain, chain.Nodes[point.Node]).Select(reference => reference.Name.Text).Distinct(StringComparer.Ordinal).ToList();
        return new PhysicsPointLinks(links, shapes, Twin(file, point));
    }

    /// <summary>
    /// The mirror chain's point of the same index; null without a mirror chain or when its length differs, since the
    /// same index would then be another place on the chain (a tip against a middle point).
    /// </summary>
    public static PhysicsPoint? Twin(PhybFile file, PhysicsPoint point)
    {
        if (!Exists(file, point) || PhysicsAreas.MirrorChain(file, point.Simulator, point.Chain) is not { } mirror ||
            file.Simulators[mirror.Simulator].Chains[mirror.Chain].Nodes.Count != file.Simulators[point.Simulator].Chains[point.Chain].Nodes.Count)
            return null;
        return new PhysicsPoint(mirror.Simulator, mirror.Chain, point.Node);
    }

    /// <summary> The points a link joins: one for a spring, pin or alignment, two for a tie or connector (its first end first); none when an index is out of range. </summary>
    public static IReadOnlyList<PhysicsPoint> Ends(PhybFile file, PhysicsLink link)
    {
        if (link.Simulator < 0 || link.Simulator >= file.Simulators.Count)
            return [];
        var simulator = file.Simulators[link.Simulator];
        if (link.Index < 0 || link.Index >= Count(simulator, link.Kind))
            return [];
        var s = link.Simulator;
        PhysicsPoint[] ends = link.Kind switch
        {
            PhysicsLinkKind.Spring => [new(s, simulator.Attracts[link.Index].Chain, simulator.Attracts[link.Index].Node)],
            PhysicsLinkKind.Tie => [new(s, simulator.Springs[link.Index].Chain1, simulator.Springs[link.Index].Node1),
                new(s, simulator.Springs[link.Index].Chain2, simulator.Springs[link.Index].Node2)],
            PhysicsLinkKind.Connector => [new(s, simulator.Connectors[link.Index].Chain1, simulator.Connectors[link.Index].Node1),
                new(s, simulator.Connectors[link.Index].Chain2, simulator.Connectors[link.Index].Node2)],
            PhysicsLinkKind.Pin => [new(s, simulator.Pins[link.Index].Chain, simulator.Pins[link.Index].Node)],
            _ => [new(s, simulator.PostAlignments[link.Index].Chain, simulator.PostAlignments[link.Index].Node)],
        };
        return ends.All(end => Exists(simulator, end.Chain, end.Node)) ? ends : [];
    }

    /// <summary> The moving points of each area that's on whose bits name <paramref name="shape"/>, per chain. </summary>
    public static IReadOnlyList<(int Simulator, int Chain, IReadOnlyList<int> Nodes)> Bumping(PhybFile file, string shape)
    {
        var result = new List<(int, int, IReadOnlyList<int>)>();
        for (var s = 0; s < file.Simulators.Count; s++)
        {
            var simulator = file.Simulators[s];
            if (simulator.Excluded)
                continue;
            for (var c = 0; c < simulator.Chains.Count; c++)
            {
                var chain = simulator.Chains[c];
                var nodes = Enumerable.Range(1, Math.Max(0, chain.Nodes.Count - 1))
                    .Where(n => PhysicsCollisions.Shapes(simulator, chain, chain.Nodes[n]).Any(reference => reference.Name.Text == shape)).ToList();
                if (nodes.Count > 0)
                    result.Add((s, c, nodes));
            }
        }
        return result;
    }

    /// <summary> The ties with both ends among <paramref name="chains"/>, grouped by their two chains, lower chain first. </summary>
    public static IReadOnlyList<(int Chain1, int Chain2, IReadOnlyList<int> Ties)> TiePairs(PhybSimulator simulator, IReadOnlyCollection<int> chains)
        => simulator.Springs.Select((tie, index) => (Tie: tie, Index: index))
            .Where(item => item.Tie.Chain1 != item.Tie.Chain2 && chains.Contains(item.Tie.Chain1) && chains.Contains(item.Tie.Chain2) &&
                           Exists(simulator, item.Tie.Chain1, item.Tie.Node1) && Exists(simulator, item.Tie.Chain2, item.Tie.Node2))
            .GroupBy(item => ((int)Math.Min(item.Tie.Chain1, item.Tie.Chain2), (int)Math.Max(item.Tie.Chain1, item.Tie.Chain2)))
            .OrderBy(group => group.Key.Item1).ThenBy(group => group.Key.Item2)
            .Select(group => (group.Key.Item1, group.Key.Item2, (IReadOnlyList<int>)group.Select(item => item.Index).ToList()))
            .ToList();

    private static int Count(PhybSimulator simulator, PhysicsLinkKind kind) => kind switch
    {
        PhysicsLinkKind.Spring => simulator.Attracts.Count,
        PhysicsLinkKind.Tie => simulator.Springs.Count,
        PhysicsLinkKind.Connector => simulator.Connectors.Count,
        PhysicsLinkKind.Pin => simulator.Pins.Count,
        _ => simulator.PostAlignments.Count,
    };
}
