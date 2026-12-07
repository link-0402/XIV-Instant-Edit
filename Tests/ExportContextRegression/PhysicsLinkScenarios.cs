using InstantEdit.Services.Physics;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// What the element panel finds on a point: the springs, ties, connectors and pins on it, the shapes it
/// bumps into, its twin on the other side, and ticking a shape on that one point only.
/// </summary>
internal static class PhysicsLinkScenarios
{
    public static void Run()
    {
        CheckLinks();
        CheckPointTicks();
        CheckLinkEdits();
        CheckSelection();
    }

    /// <summary> A click on the character becomes the point or shape the panel opens, and the panel clears when that goes. </summary>
    private static void CheckSelection()
    {
        var file = Fixture();
        var tie = new PhysicsLink(PhysicsLinkKind.Tie, 0, 0);
        Require(PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Link, 0, 0, Node: 2, Link: tie)) ==
                new PhysicsSelection(new PhysicsPoint(0, 0, 2), null, tie),
            "physics selection: a click on a tie opens its first point at that row");
        Require(PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Link, 0, 1, Link: new PhysicsLink(PhysicsLinkKind.Tie, 0, 1))) ==
                new PhysicsSelection(new PhysicsPoint(0, 1, 2), null, new PhysicsLink(PhysicsLinkKind.Tie, 0, 1)) &&
                PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Spring, 0, 0, Node: 2, Link: new PhysicsLink(PhysicsLinkKind.Spring, 0, 0)))
                    ?.Point == new PhysicsPoint(0, 0, 2),
            "physics selection: a click on a tie's second end or a spring opens the link's own first point");
        Require(PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Cone, 0, 1, Node: 0))?.Point == new PhysicsPoint(0, 1, 0),
            "physics selection: a click on the cone opens the root");
        Require(PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.OtherArea, 1, 0, Node: 1))?.Point == new PhysicsPoint(1, 0, 1),
            "physics selection: another area's chain opens that point");
        Require(PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.OtherShape, Shape: "arm_l")) == new PhysicsSelection(null, "arm_l", null) &&
                PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Chain, 0, 0)) is null &&
                PhysicsSelections.FromHit(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Link, 0, 0, Link: new PhysicsLink(PhysicsLinkKind.Tie, 0, 2))) is null,
            "physics selection: a shape opens the shape; a part without a point or a broken link opens nothing");

        file.Collision.Spheres.Add(new PhybSphere { Name = PhybName.From("arm_l"), Bone = PhybName.From("j_kao") });
        var point = new PhysicsSelection(new PhysicsPoint(0, 1, 2), null, null);
        var gone = file.Clone();
        gone.Simulators[0].Chains.RemoveAt(1);
        var shorter = file.Clone();
        shorter.Simulators[0].Chains[0].Nodes.RemoveAt(3);
        var off = file.Clone();
        off.Simulators[0].Excluded = true;
        Require(PhysicsSelections.Valid(gone, point) is null && PhysicsSelections.Valid(shorter, new PhysicsSelection(new PhysicsPoint(0, 0, 3), null, null)) is null &&
                PhysicsSelections.Valid(off, point) == point && PhysicsSelections.Valid(file, point) == point &&
                PhysicsSelections.Valid(file, new PhysicsSelection(null, "arm_l", null)) is not null && PhysicsSelections.Valid(file, new PhysicsSelection(null, "leg_l", null)) is null,
            "physics selection: a point or shape that no longer exists clears, an unticked area keeps it");
        var row = new PhysicsSelection(new PhysicsPoint(0, 0, 3), null, new PhysicsLink(PhysicsLinkKind.Pin, 0, 0));
        var unpinned = file.Clone();
        unpinned.Simulators[0].Pins.Clear();
        Require(PhysicsSelections.Valid(unpinned, row) == row with { Row = null } && PhysicsSelections.Valid(file, row) == row,
            "physics selection: a removed row is dropped, the point kept");
        Require(PhysicsSelections.Step(file, new PhysicsPoint(0, 0, 0), -1) is null && PhysicsSelections.Step(file, new PhysicsPoint(0, 0, 3), 1) is null &&
                PhysicsSelections.Step(file, new PhysicsPoint(0, 0, 1), 1) == new PhysicsPoint(0, 0, 2),
            "physics selection: stepping stops at the chain's ends");
    }

    /// <summary> The fixture with a second chain on area 1 (j_ex_b_r, 3 points), so both left chains have twins. </summary>
    private static PhybFile Mirrored()
    {
        var file = Fixture();
        file.Simulators[1].Chains.Add(Chain("j_ex_b_r", 3));
        return file;
    }

    private static bool Tied(PhybSimulator simulator, PhysicsPoint a, PhysicsPoint b)
        => simulator.Springs.Any(tie => tie.Chain1 == a.Chain && tie.Node1 == a.Node && tie.Chain2 == b.Chain && tie.Node2 == b.Node ||
                                        tie.Chain1 == b.Chain && tie.Node1 == b.Node && tie.Chain2 == a.Chain && tie.Node2 == a.Node);

    private static void CheckLinkEdits()
    {
        var file = Mirrored();
        var (a, b) = (new PhysicsPoint(0, 0, 1), new PhysicsPoint(0, 1, 2));
        Require(PhysicsLinkEdits.AddTie(file, a, b, false) && file.Simulators[0].Springs[^1] is var added &&
                added.StretchStiffness == InstantEdit.Services.Skeletons.HairPhysicsBuilder.LinkStiffness &&
                added.CompressStiffness == InstantEdit.Services.Skeletons.HairPhysicsBuilder.LinkStiffness && file.Simulators[1].Springs.Count == 0,
            "physics link edits: a new tie uses the hair export's stiffness");

        var both = Mirrored();
        Require(PhysicsLinkEdits.AddTie(both, a, b, true) && Tied(both.Simulators[1], new PhysicsPoint(1, 0, 1), new PhysicsPoint(1, 1, 2)),
            "physics link edits: both sides adds the twin tie in the mirror area");

        var short_ = Mirrored();
        short_.Simulators[1].Chains[1].Nodes.RemoveAt(2);
        Require(PhysicsLinkEdits.AddTie(short_, a, b, true) && short_.Simulators[1].Springs.Count == 0 && Tied(short_.Simulators[0], a, b),
            "physics link edits: no twin tie when an end has no twin");

        var refused = Mirrored();
        var ties = refused.Simulators[0].Springs.Count;
        Require(!PhysicsLinkEdits.AddTie(refused, new PhysicsPoint(0, 0, 2), new PhysicsPoint(0, 1, 1), false) &&
                !PhysicsLinkEdits.AddTie(refused, new PhysicsPoint(0, 1, 1), new PhysicsPoint(0, 0, 2), false) &&
                !PhysicsLinkEdits.AddTie(refused, a, a, false) &&
                !PhysicsLinkEdits.AddTie(refused, a, new PhysicsPoint(1, 0, 1), false) &&
                !PhysicsLinkEdits.AddTie(refused, new PhysicsPoint(0, 0, 0), b, false) &&
                refused.Simulators[0].Springs.Count == ties && refused.Simulators[1].Springs.Count == 0,
            "physics link edits: a duplicate, cross-area or root tie is refused");

        var removing = Mirrored();
        PhysicsLinkEdits.AddTie(removing, a, b, true);
        var tie = new PhysicsLink(PhysicsLinkKind.Tie, 0, removing.Simulators[0].Springs.Count - 1);
        Require(PhysicsLinkEdits.TwinLink(removing, tie) == new PhysicsLink(PhysicsLinkKind.Tie, 1, 0), "physics link edits: a tie's twin is the tie between the twin points");
        var oneSide = removing.Clone();
        PhysicsLinkEdits.Remove(oneSide, tie, false);
        PhysicsLinkEdits.Remove(removing, tie, true);
        Require(removing.Simulators[0].Springs.Count == ties && removing.Simulators[1].Springs.Count == 0 &&
                oneSide.Simulators[0].Springs.Count == ties && oneSide.Simulators[1].Springs.Count == 1,
            "physics link edits: removing with both sides removes the twin too");

        var pinned = Mirrored();
        pinned.Simulators[1].Pins.Add(new PhybPin { Bone = PhybName.From("j_kao"), Chain = 0, Node = 3 });
        PhysicsLinkEdits.Remove(pinned, new PhysicsLink(PhysicsLinkKind.Pin, 0, 0), true);
        Require(pinned.Simulators[0].Pins.Count == 0 && pinned.Simulators[1].Pins.Count == 0, "physics link edits: a pin's twin goes with it");

        // Two springs on each side's point: the second's twin is the other side's second, not its first.
        var springs = Mirrored();
        springs.Simulators[1].Attracts.Add(new PhybAttract { Bone = PhybName.From("j_sebo_c"), Chain = 0, Node = 2, Stiffness = 0.02f });
        springs.Simulators[0].Attracts.Add(new PhybAttract { Bone = PhybName.From("j_kao"), Chain = 0, Node = 2, Stiffness = 0.5f });
        springs.Simulators[1].Attracts.Add(new PhybAttract { Bone = PhybName.From("j_kao"), Chain = 0, Node = 2, Stiffness = 0.5f });
        Require(PhysicsLinkEdits.TwinLink(springs, new PhysicsLink(PhysicsLinkKind.Spring, 0, 1)) == new PhysicsLink(PhysicsLinkKind.Spring, 1, 1) &&
                PhysicsLinkEdits.TwinLink(springs, new PhysicsLink(PhysicsLinkKind.Spring, 0, 0)) == new PhysicsLink(PhysicsLinkKind.Spring, 1, 0),
            "physics link edits: with two springs on a point, each one's twin is the other side's spring in the same place");
        PhysicsLinkEdits.Remove(springs, new PhysicsLink(PhysicsLinkKind.Spring, 0, 1), true);
        Require(springs.Simulators[1].Attracts.Count == 1 && springs.Simulators[1].Attracts[0].Stiffness == 0.02f,
            "physics link edits: removing the second spring with both sides keeps the other side's first");

        var set = Mirrored();
        PhysicsLinkEdits.AddTie(set, a, b, true);
        var setTie = new PhysicsLink(PhysicsLinkKind.Tie, 0, set.Simulators[0].Springs.Count - 1);
        PhysicsLinkEdits.SetTie(set, setTie, 0.2f, null, true);
        Require(set.Simulators[0].Springs[setTie.Index] is { StretchStiffness: 0.2f, CompressStiffness: 0.1f } &&
                set.Simulators[1].Springs[0].StretchStiffness == 0.2f,
            "physics link edits: a tie's stretch changes on both sides and its compress stays");
        PhysicsLinkEdits.SetTiePair(set.Simulators[0], [0, 1], 0.3f);
        Require(set.Simulators[0].Springs.Take(2).All(spring => spring.StretchStiffness == 0.3f && spring.CompressStiffness == 0.3f),
            "physics link edits: a tie pair's slider sets stretch and compress of each tie");

        var before = Mirrored();
        var after = before.Clone();
        PhysicsLinkEdits.AddTie(after, a, b, false);
        var changed = after.Clone();
        PhysicsLinkEdits.SetTie(changed, new PhysicsLink(PhysicsLinkKind.Tie, 0, 0), 0.2f, null, false);
        Require(PhysicsChanges.Describe(before, after).Any(line => line.Contains("3 ties to 4 ties")) &&
                PhysicsChanges.Describe(after, changed).Any(line => line.Contains("Stretch 0.1000 to 0.2000")),
            "physics history: ties added and changed are named");
        var unpinned = before.Clone();
        unpinned.Simulators[0].Pins.Clear();
        Require(PhysicsChanges.Describe(before, unpinned).Any(line => line.Contains("1 pin to 0 pins")), "physics history: a removed pin is named");
    }

    private static PhybChain Chain(string root, int nodes)
    {
        var chain = new PhybChain();
        chain.Nodes.Add(new PhybNode { Bone = PhybName.From(root) });
        for (var n = 1; n < nodes; n++)
            chain.Nodes.Add(new PhybNode { Bone = PhybName.From($"{root}_{(char)('a' + n)}"), Radius = 0.01f });
        return chain;
    }

    /// <summary>
    /// Area 0: chains 0 (j_ex_a_l, 4 points) and 1 (j_ex_b_l, 3 points), listing arm_l and chest_l, point (0,0,2) on arm_l;
    /// a spring on (0,0,2), ties (0,0,2)-(0,1,1) and (0,1,2)-(0,0,3), a connector (0,0,1)-(0,1,1), a pin on (0,0,3) and a
    /// broken tie to a chain that doesn't exist. Area 1: chain 0 (j_ex_a_r, 4 points).
    /// </summary>
    internal static PhybFile Fixture()
    {
        var left = new PhybSimulator();
        left.Chains.Add(Chain("j_ex_a_l", 4));
        left.Chains.Add(Chain("j_ex_b_l", 3));
        left.Collisions.Add(new PhybCollisionRef { Name = PhybName.From("arm_l") });
        left.Collisions.Add(new PhybCollisionRef { Name = PhybName.From("chest_l") });
        left.Chains[0].Nodes[2].CollisionFlags = 1;
        left.Attracts.Add(new PhybAttract { Bone = PhybName.From("j_sebo_c"), Chain = 0, Node = 2, Stiffness = 0.02f });
        left.Springs.Add(new PhybSpring { Chain1 = 0, Node1 = 2, Chain2 = 1, Node2 = 1, StretchStiffness = 0.1f, CompressStiffness = 0.1f });
        left.Springs.Add(new PhybSpring { Chain1 = 1, Node1 = 2, Chain2 = 0, Node2 = 3, StretchStiffness = 0.1f, CompressStiffness = 0.1f });
        left.Springs.Add(new PhybSpring { Chain1 = 5, Node1 = 1, Chain2 = 0, Node2 = 1, StretchStiffness = 0.1f, CompressStiffness = 0.1f });
        left.Connectors.Add(new PhybConnector { Chain1 = 0, Node1 = 1, Chain2 = 1, Node2 = 1, CollisionRadius = 0.01f });
        left.Pins.Add(new PhybPin { Bone = PhybName.From("j_kao"), Chain = 0, Node = 3 });
        var right = new PhybSimulator();
        right.Chains.Add(Chain("j_ex_a_r", 4));
        var file = new PhybFile();
        file.Simulators.Add(left);
        file.Simulators.Add(right);
        return file;
    }

    private static PhysicsLink L(PhysicsLinkKind kind, int index, int simulator = 0) => new(kind, simulator, index);

    private static void CheckLinks()
    {
        var file = Fixture();
        Require(PhysicsLinks.For(file, new PhysicsPoint(0, 0, 2)).Links.SequenceEqual([L(PhysicsLinkKind.Spring, 0), L(PhysicsLinkKind.Tie, 0)]) &&
                PhysicsLinks.For(file, new PhysicsPoint(0, 0, 3)).Links.SequenceEqual([L(PhysicsLinkKind.Tie, 1), L(PhysicsLinkKind.Pin, 0)]) &&
                PhysicsLinks.For(file, new PhysicsPoint(0, 1, 1)).Links.SequenceEqual([L(PhysicsLinkKind.Tie, 0), L(PhysicsLinkKind.Connector, 0)]),
            "physics links: a point lists the springs, ties, connectors and pins on it");
        Require(PhysicsLinks.For(file, new PhysicsPoint(0, 0, 2)).Shapes.SequenceEqual(["arm_l"]) && PhysicsLinks.For(file, new PhysicsPoint(0, 0, 1)).Shapes.Count == 0,
            "physics links: a point lists the shapes its bits name");
        Require(PhysicsLinks.For(file, new PhysicsPoint(0, 0, 2)).Twin == new PhysicsPoint(1, 0, 2) && PhysicsLinks.Twin(file, new PhysicsPoint(0, 1, 1)) is null,
            "physics links: the twin is the mirror chain's point of the same index");
        var longer = Fixture();
        longer.Simulators[1].Chains[0].Nodes.Add(new PhybNode { Bone = PhybName.From("j_ex_a_r_e") });
        Require(PhysicsLinks.Twin(longer, new PhysicsPoint(0, 0, 3)) is null, "physics links: a mirror chain of another length has no twins");
        Require(PhysicsLinks.Ends(file, L(PhysicsLinkKind.Tie, 2)).Count == 0 &&
                Enumerable.Range(0, 4).All(n => !PhysicsLinks.For(file, new PhysicsPoint(0, 0, n)).Links.Contains(L(PhysicsLinkKind.Tie, 2))),
            "physics links: a broken tie names no ends and no point lists it");
        Require(PhysicsLinks.Ends(file, L(PhysicsLinkKind.Tie, 1)).SequenceEqual([new PhysicsPoint(0, 1, 2), new PhysicsPoint(0, 0, 3)]) &&
                PhysicsLinks.Ends(file, L(PhysicsLinkKind.Pin, 0)).SequenceEqual([new PhysicsPoint(0, 0, 3)]),
            "physics links: a tie has two ends, a pin one");
        var pairs = PhysicsLinks.TiePairs(file.Simulators[0], [0, 1]);
        Require(pairs.Count == 1 && pairs[0].Chain1 == 0 && pairs[0].Chain2 == 1 && pairs[0].Ties.SequenceEqual([0, 1]) &&
                PhysicsLinks.TiePairs(file.Simulators[0], [0]).Count == 0,
            "physics links: tie pairs group ties by their two chains");
        var bumping = PhysicsLinks.Bumping(file, "arm_l");
        Require(bumping.Count == 1 && bumping[0].Simulator == 0 && bumping[0].Chain == 0 && bumping[0].Nodes.SequenceEqual([2]),
            "physics links: bumping lists the points with the shape's bit");
        Require(PhysicsLinks.Exists(file, new PhysicsPoint(0, 1, 2)) && !PhysicsLinks.Exists(file, new PhysicsPoint(0, 1, 3)) &&
                !PhysicsLinks.Exists(file, new PhysicsPoint(2, 0, 0)),
            "physics links: a point exists only inside its chain");
    }

    private static void CheckPointTicks()
    {
        var file = Fixture();
        var simulator = file.Simulators[0];
        Require(PhysicsCollisions.AddPoint(file, new PhysicsPoint(0, 1, 2), "chest_l") &&
                PhysicsLinks.For(file, new PhysicsPoint(0, 1, 2)).Shapes.SequenceEqual(["chest_l"]) &&
                PhysicsLinks.For(file, new PhysicsPoint(0, 1, 1)).Shapes.Count == 0,
            "physics links: ticking one point sets only its bit");
        Require(PhysicsCollisions.AddPoint(file, new PhysicsPoint(0, 1, 1), "hand_l") && simulator.Collisions.Any(c => c.Name.Text == "hand_l") &&
                PhysicsLinks.For(file, new PhysicsPoint(0, 1, 1)).Shapes.SequenceEqual(["hand_l"]) &&
                PhysicsLinks.For(file, new PhysicsPoint(0, 0, 2)).Shapes.SequenceEqual(["arm_l"]),
            "physics links: ticking a new shape on a point lists it and keeps the other points' bits");
        PhysicsCollisions.RemovePoint(file, new PhysicsPoint(0, 1, 1), "hand_l");
        Require(!simulator.Collisions.Any(c => c.Name.Text == "hand_l") && PhysicsLinks.For(file, new PhysicsPoint(0, 0, 2)).Shapes.SequenceEqual(["arm_l"]),
            "physics links: unticking the last point unlists the shape");
        Require(!PhysicsCollisions.AddPoint(file, new PhysicsPoint(0, 0, 0), "chest_l"), "physics links: the root point takes no shapes");

        var full = Fixture();
        var crowded = full.Simulators[0];
        for (var i = crowded.Collisions.Count; i < PhysicsCollisions.MaxShapes; i++)
            crowded.Collisions.Add(new PhybCollisionRef { Name = PhybName.From($"shape_{i}") });
        var before = crowded.Chains.SelectMany(chain => chain.Nodes).Select(node => node.CollisionFlags).ToList();
        Require(!PhysicsCollisions.CanAddPoint(full, new PhysicsPoint(0, 0, 1), "extra") && PhysicsCollisions.CanAddPoint(full, new PhysicsPoint(0, 0, 1), "arm_l") &&
                !PhysicsCollisions.AddPoint(full, new PhysicsPoint(0, 0, 1), "extra") && crowded.Collisions.Count == PhysicsCollisions.MaxShapes &&
                crowded.Chains.SelectMany(chain => chain.Nodes).Select(node => node.CollisionFlags).SequenceEqual(before),
            "physics links: a point can't take a 33rd shape");
    }
}
