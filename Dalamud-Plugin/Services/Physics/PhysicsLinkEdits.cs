using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Physics;

/// <summary>
/// Adding, removing and changing a point's links from the element panel. With both sides, the twin
/// link changes too: the link of the same kind whose ends are the mirror points of this one's ends.
/// When an end has no mirror point, or no such link exists, only this side changes.
/// </summary>
internal static class PhysicsLinkEdits
{
    /// <summary> The link of the same kind between the twins of this link's ends; null when an end has no twin or no such link exists. </summary>
    public static PhysicsLink? TwinLink(PhybFile file, PhysicsLink link)
    {
        var ends = PhysicsLinks.Ends(file, link);
        if (ends.Count == 0)
            return null;
        var twins = ends.Select(end => PhysicsLinks.Twin(file, end)).ToList();
        if (twins.Any(twin => twin is null) || twins.Select(twin => twin!.Value.Simulator).Distinct().Count() != 1)
            return null;
        var simulator = twins[0]!.Value.Simulator;
        var wanted = twins.Select(twin => twin!.Value).ToList();
        // A link with one end (a spring, pin or alignment) pairs by its place among its point's links of that kind, so a
        // point's second spring pairs with the twin point's second.
        if (ends.Count == 1)
        {
            var place = PhysicsLinks.For(file, ends[0]).Links.Where(other => other.Kind == link.Kind).ToList().IndexOf(link);
            var mirrored = PhysicsLinks.For(file, wanted[0]).Links.Where(other => other.Kind == link.Kind && other != link).ToList();
            return place >= 0 && place < mirrored.Count ? mirrored[place] : null;
        }
        for (var i = 0; ; i++)
        {
            var candidate = new PhysicsLink(link.Kind, simulator, i);
            var other = PhysicsLinks.Ends(file, candidate);
            if (other.Count == 0 && !InRange(file, candidate))
                return null;
            if (candidate != link && other.Count == wanted.Count && (other.SequenceEqual(wanted) || other.Reverse().SequenceEqual(wanted)))
                return candidate;
        }
    }

    /// <summary>
    /// Ties two moving points of one area with the hair export's stiffness, and with both sides their twins when both
    /// exist in one area and aren't tied yet. False, with nothing changed, for the same point, a root, points of two
    /// areas or points already tied.
    /// </summary>
    public static bool AddTie(PhybFile file, PhysicsPoint a, PhysicsPoint b, bool bothSides)
    {
        if (!CanTie(file, a, b))
            return false;
        Tie(file, a, b);
        if (bothSides && PhysicsLinks.Twin(file, a) is { } ta && PhysicsLinks.Twin(file, b) is { } tb && CanTie(file, ta, tb))
            Tie(file, ta, tb);
        return true;
    }

    /// <summary> Removes a link, and with both sides its twin. </summary>
    public static void Remove(PhybFile file, PhysicsLink link, bool bothSides)
    {
        if (!InRange(file, link))
            return;
        var twin = bothSides ? TwinLink(file, link) : null;
        // The higher index first, so the other's index still names it.
        foreach (var gone in new[] { link, twin }.OfType<PhysicsLink>().Distinct().OrderByDescending(item => item.Index))
        {
            var simulator = file.Simulators[gone.Simulator];
            switch (gone.Kind)
            {
                case PhysicsLinkKind.Spring: simulator.Attracts.RemoveAt(gone.Index); break;
                case PhysicsLinkKind.Tie: simulator.Springs.RemoveAt(gone.Index); break;
                case PhysicsLinkKind.Connector: simulator.Connectors.RemoveAt(gone.Index); break;
                case PhysicsLinkKind.Pin: simulator.Pins.RemoveAt(gone.Index); break;
                default: simulator.PostAlignments.RemoveAt(gone.Index); break;
            }
        }
    }

    /// <summary> Sets a tie's stretch and or compress stiffness, and with both sides its twin's. </summary>
    public static void SetTie(PhybFile file, PhysicsLink tie, float? stretch, float? compress, bool bothSides)
    {
        if (tie.Kind != PhysicsLinkKind.Tie || !InRange(file, tie))
            return;
        var twin = bothSides ? TwinLink(file, tie) : null;
        foreach (var item in new[] { tie, twin }.OfType<PhysicsLink>())
        {
            var spring = file.Simulators[item.Simulator].Springs[item.Index];
            if (stretch is { } s)
                spring.StretchStiffness = s;
            if (compress is { } c)
                spring.CompressStiffness = c;
        }
    }

    /// <summary> Sets stretch and compress of every tie of a pair of chains to one stiffness. </summary>
    public static void SetTiePair(PhybSimulator simulator, IReadOnlyList<int> ties, float stiffness)
    {
        foreach (var index in ties.Where(index => index >= 0 && index < simulator.Springs.Count))
        {
            simulator.Springs[index].StretchStiffness = stiffness;
            simulator.Springs[index].CompressStiffness = stiffness;
        }
    }

    private static bool CanTie(PhybFile file, PhysicsPoint a, PhysicsPoint b)
        => a != b && a.Simulator == b.Simulator && a.Node >= 1 && b.Node >= 1 && PhysicsLinks.Exists(file, a) && PhysicsLinks.Exists(file, b) &&
           !file.Simulators[a.Simulator].Springs.Any(tie =>
               tie.Chain1 == a.Chain && tie.Node1 == a.Node && tie.Chain2 == b.Chain && tie.Node2 == b.Node ||
               tie.Chain1 == b.Chain && tie.Node1 == b.Node && tie.Chain2 == a.Chain && tie.Node2 == a.Node);

    private static void Tie(PhybFile file, PhysicsPoint a, PhysicsPoint b)
        => file.Simulators[a.Simulator].Springs.Add(new PhybSpring
        {
            Chain1 = (short)a.Chain, Node1 = (short)a.Node, Chain2 = (short)b.Chain, Node2 = (short)b.Node,
            StretchStiffness = HairPhysicsBuilder.LinkStiffness, CompressStiffness = HairPhysicsBuilder.LinkStiffness,
        });

    private static bool InRange(PhybFile file, PhysicsLink link)
    {
        if (link.Simulator < 0 || link.Simulator >= file.Simulators.Count || link.Index < 0)
            return false;
        var simulator = file.Simulators[link.Simulator];
        return link.Index < link.Kind switch
        {
            PhysicsLinkKind.Spring => simulator.Attracts.Count,
            PhysicsLinkKind.Tie => simulator.Springs.Count,
            PhysicsLinkKind.Connector => simulator.Connectors.Count,
            PhysicsLinkKind.Pin => simulator.Pins.Count,
            _ => simulator.PostAlignments.Count,
        };
    }
}
