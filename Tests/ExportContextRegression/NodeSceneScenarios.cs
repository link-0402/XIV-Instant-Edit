using System.Numerics;
using InstantEdit.Studio.Models.Nodes;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The node view's core: which nodes show, which sockets start a
/// wire and where it may be dropped.
/// </summary>
internal static class NodeSceneScenarios
{
    private static readonly NodeMetrics M = NodeMetrics.At(1f, 170f);
    private static readonly NodePlace Long = new("opt:sleeves/long", "Sleeves › Long", "Long");
    private static readonly NodePlace Rolled = new("opt:sleeves/rolled", "Sleeves › Rolled", "Rolled");

    public static void Run()
    {
        CopiesShowTheOneInUse();
        WholeChainTickHidesFilesFromElsewhere();
        FilterNarrowsTheChains();
        NodesNothingPointsAtStayInView();
        ArrowKeysMoveAlongColumnsAndWires();
        SocketsDragOnlyFromOwnUnsharedFiles();
        WiresDropOnTheRightKindInTheNextColumn();
        LockedSocketsSayWhereTheFileLives();
        WiresLandOnlyWhereTheUserSees();
        RefusedWiresSayWhy();
    }

    private static NodeSocket Slot(string label, NodeKind? takes, params string[] to) => new() { Label = label, Takes = takes, To = to.ToList() };

    private static NodeCard Texture(string id, NodeOrigin origin = NodeOrigin.Here, NodePlace? from = null)
        => new() { Id = id, Kind = NodeKind.Texture, Column = 2, Title = id + ".tex", Origin = origin, From = from };

    /// <summary>One model with two materials of three textures each; both materials use one normal.</summary>
    private static NodeScene Chain(NodeSceneKind kind = NodeSceneKind.Option, bool draft = false, string prefix = "")
    {
        var scene = new NodeScene { Kind = kind, Key = "scene", Draft = draft };
        AddChain(scene, prefix);
        return scene;
    }

    private static void AddChain(NodeScene scene, string prefix)
    {
        scene.Add(new NodeCard
        {
            Id = prefix + "mdl", Kind = NodeKind.Model, Column = 0, Title = prefix + "top.mdl",
            Sockets =
            [
                Slot("1 top_a", NodeKind.Material, prefix + "ma"), Slot("2 top_b", NodeKind.Material, prefix + "mb"),
                new NodeSocket { Label = "+ New material", Placeholder = true },
            ],
        }, top: true);
        foreach (var letter in new[] { "a", "b" })
        {
            scene.Add(new NodeCard
            {
                Id = prefix + "m" + letter, Kind = NodeKind.Material, Column = 1, Title = $"{prefix}top_{letter}.mtrl",
                Sockets =
                [
                    Slot("Diffuse", NodeKind.Texture, prefix + letter + "_d"), Slot("Normal", NodeKind.Texture, prefix + "n"),
                    Slot("Mask", NodeKind.Texture, prefix + letter + "_m"),
                ],
            });
            scene.Add(Texture(prefix + letter + "_d"));
            scene.Add(Texture(prefix + letter + "_m"));
        }
        scene.Add(Texture(prefix + "n"));
    }

    private static NodeScene WithCopies(bool rolledWins)
    {
        var scene = new NodeScene { Kind = NodeSceneKind.Option, Key = "copies" };
        scene.Add(new NodeCard { Id = "mdl", Kind = NodeKind.Model, Column = 0, Title = "top.mdl", Sockets = [Slot("1 a", NodeKind.Material, "long", "rolled")] }, top: true);
        scene.Add(new NodeCard { Id = "long", Kind = NodeKind.Material, Column = 1, Title = "a.mtrl", Origin = NodeOrigin.Elsewhere, From = Long, CopiesKey = "a.mtrl" });
        scene.Add(new NodeCard { Id = "rolled", Kind = NodeKind.Material, Column = 1, Title = "a.mtrl", Origin = NodeOrigin.Elsewhere, From = Rolled, CopiesKey = "a.mtrl", Wins = rolledWins });
        return scene;
    }

    private static void CopiesShowTheOneInUse()
    {
        var scene = WithCopies(rolledWins: true);
        var state = new NodeViewState();
        var a = NodeLayout.Arrange(scene, state, M);
        Require(a.Shows("rolled") && !a.Shows("long") && a.Wires.Count == 1, "of the copies in several options only the one in use is shown");
        state.OpenCopies.Add(NodeViewState.CopiesKey(scene, "a.mtrl"));
        a = NodeLayout.Arrange(scene, state, M);
        Require(a.Shows("rolled") && a.Shows("long") && a.Wires.Count == 2 && !a.Boxes["long"].Overlaps(a.Boxes["rolled"]),
            "unfolding the copies shows every option's");
        Require(NodeLayout.Winner(WithCopies(rolledWins: false), "a.mtrl")?.Id == "long", "with no copy in use the first stands for them");
        Require(NodeLayout.Copies(scene, "a.mtrl").Count == 2, "the copies of one game path are counted for the chip");
    }

    private static void WholeChainTickHidesFilesFromElsewhere()
    {
        NodeScene Scene(NodeSceneKind kind)
        {
            var scene = new NodeScene { Kind = kind, Key = "chain" };
            scene.Add(new NodeCard { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl",
                Sockets = [Slot("Diffuse", NodeKind.Texture, "own"), Slot("Normal", NodeKind.Texture, "other"), Slot("Mask", NodeKind.Texture, "game")] }, top: true);
            scene.Add(Texture("own"));
            scene.Add(Texture("other", NodeOrigin.Elsewhere, Long));
            scene.Add(Texture("game", NodeOrigin.Game));
            return scene;
        }
        var off = new NodeViewState { WholeChain = false };
        var option = NodeLayout.Arrange(Scene(NodeSceneKind.Option), off, M);
        Require(option.Shows("own") && !option.Shows("other") && !option.Shows("game") && option.Wires.Count == 1,
            "with Whole chain off an option shows only the files it carries");
        Require(NodeLayout.Arrange(Scene(NodeSceneKind.Option), new NodeViewState(), M).Order.Count == 4, "with it on the whole chain shows");
        Require(NodeLayout.Arrange(Scene(NodeSceneKind.Item), off, M).Order.Count == 4, "an item's set-up has no such tick");
    }

    private static void FilterNarrowsTheChains()
    {
        var scene = new NodeScene { Kind = NodeSceneKind.Option, Key = "filter" };
        AddChain(scene, "x_");
        AddChain(scene, "y_");
        var a = NodeLayout.Arrange(scene, new NodeViewState { Filter = "Y_B_D" }, M);
        Require(a.Shows("y_mdl") && !a.Shows("x_mdl") && a.Shows("y_a_d"), "the filter keeps the chains with a matching name, whole, whatever the case");
        Require(NodeLayout.Arrange(scene, new NodeViewState { Filter = "nothing has this" }, M).Order.Count == 16, "a filter that matches nothing hides nothing");
        var asked = NodeLayout.Arrange(scene, new NodeViewState { Filter = "y_b_d", Revealed = "x_a_d" }, M);
        Require(asked.Shows("x_mdl") && asked.Shows("x_a_d") && asked.Shows("y_mdl"), "a node asked into view stays there whatever the filter says");
        Require(NodeLayout.Arrange(scene, new NodeViewState { Filter = "nothing has this", Revealed = "x_a_d" }, M).Order.Count == 16,
            "and a filter that matches nothing still hides nothing");
    }

    private static void NodesNothingPointsAtStayInView()
    {
        var scene = Chain();
        scene.Add(Texture("old"));
        scene.Add(Texture("stray", NodeOrigin.Game));
        var a = NodeLayout.Arrange(scene, new NodeViewState(), M);
        Require(a.Shows("old"), "a file of the place that nothing points at any more is still shown");
        Require(!a.Shows("stray"), "a file from elsewhere that nothing points at is not");
    }

    private static void ArrowKeysMoveAlongColumnsAndWires()
    {
        var scene = Chain();
        var state = new NodeViewState();
        var a = NodeLayout.Arrange(scene, state, M);
        string? Go(string? from, NodeDirection direction) => NodeNav.Move(scene, a, from, direction);

        Require(Go(null, NodeDirection.Down) == "mdl", "with nothing selected an arrow key selects the first node");
        Require(Go("mdl", NodeDirection.Right) == "ma" && Go("ma", NodeDirection.Right) == "a_d", "right goes to the first thing a node points at");
        Require(Go("ma", NodeDirection.Down) == "mb" && Go("mb", NodeDirection.Up) == "ma", "up and down move along the column");
        Require(Go("a_d", NodeDirection.Down) == "n" && Go("n", NodeDirection.Down) == "a_m", "also between the textures of different materials");
        Require(Go("n", NodeDirection.Left) == "ma" && Go("mb", NodeDirection.Left) == "mdl", "left goes to what points at a node");
        Require(Go("mdl", NodeDirection.Up) == "mdl" && Go("mdl", NodeDirection.Left) == "mdl" && Go("b_m", NodeDirection.Right) == "b_m"
                && Go("b_m", NodeDirection.Down) == "b_m", "at an end the selection stays");

        state.Folds[NodeViewState.FoldKey(scene, scene.Find("mdl")!)] = true;
        a = NodeLayout.Arrange(scene, state, M);
        Require(Go("mdl", NodeDirection.Right) == "mdl" && Go("ma", NodeDirection.Down) == "mdl", "a folded node leads nowhere, and a hidden selection starts over");
    }

    private static void SocketsDragOnlyFromOwnUnsharedFiles()
    {
        var option = new NodeScene { Kind = NodeSceneKind.Option, Key = "o" };
        var group = new NodeScene { Kind = NodeSceneKind.Group, Key = "g" };
        var files = new NodeScene { Kind = NodeSceneKind.Files, Key = "f" };
        var draft = new NodeScene { Kind = NodeSceneKind.Item, Key = "d", Draft = true };
        var slot = Slot("Diffuse", NodeKind.Texture, "t");
        NodeCard Material(NodeOrigin origin = NodeOrigin.Here, NodePlace? from = null, NodePlace? sharedWith = null, params NodePlace[] places)
            => new() { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl", Origin = origin, From = from, SharedWith = sharedWith,
                Places = places.ToList(), Sockets = [slot] };

        var own = Material();
        Require(NodeRules.Editable(own, option) && NodeRules.Mode(own, slot, option) == NodeSocketMode.Drag, "a file the option carries alone starts a wire");
        Require(NodeRules.Mode(own, slot, files) == NodeSocketMode.None && !NodeRules.Editable(own, files), "Files only shows: nothing drags there");
        Require(NodeRules.Mode(own, new NodeSocket { Label = "Metadata" }, option) == NodeSocketMode.None, "a socket no wire sets has no drag");
        Require(NodeRules.Mode(own, new NodeSocket { Label = "+ New material", Placeholder = true, Takes = NodeKind.Material }, option) == NodeSocketMode.None,
            "a row that adds something has no drag");

        var elsewhere = Material(NodeOrigin.Elsewhere, Long);
        Require(NodeRules.External(elsewhere) && NodeRules.Mode(elsewhere, slot, option) == NodeSocketMode.Locked, "a file from another option is locked");
        Require(NodeRules.Mode(Material(NodeOrigin.Game), slot, option) == NodeSocketMode.Locked, "a game file is locked");
        Require(NodeRules.Mode(Material(NodeOrigin.Missing), slot, option) == NodeSocketMode.None, "a missing file has nothing to drag or to say");

        var shared = Material(sharedWith: Rolled);
        Require(NodeRules.Shared(shared, option) && NodeRules.Mode(shared, slot, option) == NodeSocketMode.Locked, "a file another option has too is locked");
        var inTwo = Material(places: [Long, Rolled]);
        Require(NodeRules.Shared(inTwo, group) && NodeRules.Mode(inTwo, slot, group) == NodeSocketMode.Locked, "one file in two options of a group is locked");
        Require(!NodeRules.Shared(shared, draft) && NodeRules.Mode(shared, slot, draft) == NodeSocketMode.Drag, "a draft has no shared files: nothing is on disk yet");
        Require(!NodeRules.Shared(Material(places: [Long]), group), "a file in one option of a group is that option's alone");
    }

    private static void WiresDropOnTheRightKindInTheNextColumn()
    {
        var slot = Slot("Diffuse", NodeKind.Texture, "current");
        var material = new NodeCard { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl", Sockets = [slot] };
        Require(NodeRules.CanDrop(material, slot, Texture("other")), "a texture slot's wire drops on another texture");
        Require(NodeRules.CanDrop(material, slot, Texture("game", NodeOrigin.Game)), "also on a game texture");
        Require(!NodeRules.CanDrop(material, slot, Texture("current")), "dropping it on the node it already points at changes nothing");
        Require(!NodeRules.CanDrop(material, slot, Texture("gone", NodeOrigin.Missing)), "not on a missing file");
        Require(!NodeRules.CanDrop(material, slot, new NodeCard { Id = "x", Kind = NodeKind.Material, Column = 2, Title = "x.mtrl" }), "not on another kind of node");
        Require(!NodeRules.CanDrop(material, slot, new NodeCard { Id = "far", Kind = NodeKind.Texture, Column = 1, Title = "far.tex" }), "only on the next column");
        Require(!NodeRules.CanDrop(material, slot, new NodeCard { Id = "kept", Kind = NodeKind.Texture, Column = 2, Title = "kept.tex", RefusesWire = true }),
            "not on a texture nothing in the pack writes");
        Require(!NodeRules.CanDrop(material, slot, Texture("unset", NodeOrigin.Empty)), "not on a slot with no file yet");
        Require(!NodeRules.CanDrop(material, slot, material), "not on itself");

        var effect = Slot("Effect", NodeKind.Effect);
        var model = new NodeCard { Id = "mdl", Kind = NodeKind.Model, Column = 0, Title = "top.mdl", Sockets = [effect] };
        var vfx = new NodeCard { Id = "vfx", Kind = NodeKind.Effect, Column = 1, Title = "ve0005.avfx" };
        Require(NodeRules.CanDrop(model, effect, vfx) && !NodeRules.CanDrop(model, effect, new NodeCard { Id = "mat", Kind = NodeKind.Material, Column = 1, Title = "a.mtrl" }),
            "the Effect socket takes an effect file and nothing else");
    }

    private static void LockedSocketsSayWhereTheFileLives()
    {
        var option = new NodeScene { Kind = NodeSceneKind.Option, Key = "o" };
        var group = new NodeScene { Kind = NodeSceneKind.Group, Key = "g" };
        var draft = new NodeScene { Kind = NodeSceneKind.Option, Key = "d", Draft = true };
        NodeCard Material(NodeOrigin origin = NodeOrigin.Here, NodePlace? from = null, NodePlace? sharedWith = null, params NodePlace[] places)
            => new() { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl", Origin = origin, From = from, SharedWith = sharedWith, Places = places.ToList() };

        var elsewhere = Material(NodeOrigin.Elsewhere, Long);
        Require(NodeRules.Popup(elsewhere, option) is { MakeUnique: true, Replace: false } lives && lives.GoTo.SequenceEqual([Long]),
            "a file from another option offers Make unique and Go to");
        Require(NodeRules.Popup(elsewhere, group) is { MakeUnique: false, GoTo.Count: 1 }, "a group's view only offers Go to");
        Require(NodeRules.Popup(elsewhere, draft) is { MakeUnique: false, GoTo.Count: 1 }, "so does the build window");
        Require(NodeRules.Popup(elsewhere, new NodeScene { Kind = NodeSceneKind.Item, Key = "i" }) is { MakeUnique: false, GoTo.Count: 1 },
            "and an item's set-up in a mod window: a copy is made where one place of the mod is looked at");

        Require(NodeRules.Popup(Material(sharedWith: Rolled), option) is { MakeUnique: true, GoTo.Count: 0 },
            "a file another option has too offers Make unique");
        Require(NodeRules.Popup(Material(places: [Long, Rolled]), group) is { MakeUnique: false } both && both.GoTo.SequenceEqual([Long, Rolled]),
            "one file in two options of a group goes to either");
        Require(NodeRules.Popup(Material(NodeOrigin.Game), option) is { Replace: true, MakeUnique: false, GoTo.Count: 0 }, "a game file offers a file of your own");
        Require(NodeRules.Popup(Material(NodeOrigin.BodyMod), option) is { Replace: true }, "so does a body mod's file");
        Require(NodeRules.Popup(Material(), option) == null, "a file the option carries alone has no such popup");
    }

    private static void WiresLandOnlyWhereTheUserSees()
    {
        var shown = new NodeRect(0, 300, 600, 400);
        var inside = new Vector2(250, 500);
        Require(NodeHit.InView(true, inside, shown), "a point on the canvas, inside what it shows, counts");
        Require(!NodeHit.InView(true, new Vector2(250, 750), shown) && !NodeHit.InView(true, new Vector2(250, 120), shown),
            "a point below or above what the canvas shows maps to a node scrolled out of view: it does not count");
        Require(!NodeHit.InView(false, inside, shown), "nor does one over a window lying on the canvas");
        Require(!NodeHit.InView(true, new Vector2(620, 500), shown), "nor one past the right edge, where the scrollbar is");

        NodeWireStep Step(bool drawnBefore = true, bool escape = false, bool held = false, bool hovered = true, Vector2? at = null)
            => NodeHit.WireStep(drawnBefore, escape, held, hovered, at ?? inside, shown);
        Require(Step(held: true) == NodeWireStep.Hold && Step(held: true, hovered: false, at: new Vector2(250, 900)) == NodeWireStep.Hold,
            "a held wire stays held wherever the mouse goes");
        Require(Step() == NodeWireStep.Land, "let go on the canvas in view, it lands");
        Require(Step(at: new Vector2(250, 900)) == NodeWireStep.Cancel && Step(at: new Vector2(250, 100)) == NodeWireStep.Cancel
                && Step(hovered: false) == NodeWireStep.Cancel,
            "let go below or above the canvas, or over another window, it is dropped");
        Require(Step(held: true, escape: true) == NodeWireStep.Cancel, "Escape drops a held wire");
        Require(Step(drawnBefore: false) == NodeWireStep.Cancel && Step(drawnBefore: false, held: true) == NodeWireStep.Cancel,
            "a wire held over a view the canvas stopped drawing is dropped, not taken up again");
    }

    private static void RefusedWiresSayWhy()
    {
        var slot = Slot("Diffuse", NodeKind.Texture, "current");
        var material = new NodeCard { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl", Sockets = [slot] };
        string? Why(NodeCard target) => NodeRules.WhyNotDrop(material, slot, target);

        Require(Why(Texture("other")) == null && Why(Texture("game", NodeOrigin.Game)) == null, "a node the wire fits needs no reason");
        Require(Why(new NodeCard { Id = "x", Kind = NodeKind.Material, Column = 2, Title = "x.mtrl" }) == null && Why(material) == null,
            "nor does a node of another kind, or the node itself");
        var reasons = new[]
        {
            Why(Texture("gone", NodeOrigin.Missing)), Why(Texture("unset", NodeOrigin.Empty)), Why(Texture("current")),
            Why(new NodeCard { Id = "kept", Kind = NodeKind.Texture, Column = 2, Title = "kept.tex", RefusesWire = true }),
            Why(new NodeCard { Id = "far", Kind = NodeKind.Texture, Column = 1, Title = "far.tex" }),
        };
        Require(reasons.All(reason => !string.IsNullOrEmpty(reason)),
            "a missing file, an empty slot, the node already used, one that takes no wire and one outside the next column each say why");
    }
}
