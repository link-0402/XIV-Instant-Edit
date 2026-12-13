using System.Numerics;
using InstantEdit.Studio.Models.Nodes;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The node view's core: where nodes and wires go, what is under the mouse, which sockets start a
/// wire and where it may be dropped, and how the panes share the window's width.
/// </summary>
internal static class NodeSceneScenarios
{
    private static readonly NodeMetrics M = NodeMetrics.At(1f, 170f);
    private static readonly NodePlace Long = new("opt:sleeves/long", "Sleeves › Long", "Long");
    private static readonly NodePlace Rolled = new("opt:sleeves/rolled", "Sleeves › Rolled", "Rolled");

    public static void Run()
    {
        ChainsSitInColumnsWithoutOverlaps();
        WiresRunFromSocketsToNodes();
        FoldsHideWhatANodeLeadsTo();
        CopiesShowTheOneInUse();
        WholeChainTickHidesFilesFromElsewhere();
        FilterNarrowsTheChains();
        FilesPutUnusedAndPickedFirst();
        NodesNothingPointsAtStayInView();
        HitTestFindsTheParts();
        ArrowKeysMoveAlongColumnsAndWires();
        SocketsDragOnlyFromOwnUnsharedFiles();
        WiresDropOnTheRightKindInTheNextColumn();
        LockedSocketsSayWhereTheFileLives();
        PanesGiveWayToThreeColumns();
        ColumnsWidenToTheirLongestName();
        ZoomScalesTheSceneAboutTheMouse();
        SavedFoldsKeepTheNewest();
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

    private static void ChainsSitInColumnsWithoutOverlaps()
    {
        var scene = Chain();
        var a = NodeLayout.Arrange(scene, new NodeViewState(), M);
        Require(a.Order.Count == 8 && scene.Cards.All(card => a.Shows(card.Id)), "every node of a chain is placed, the shared normal once");
        Require(scene.Cards.All(card => a.Boxes[card.Id].X == M.ColumnX(card.Column) && a.Boxes[card.Id].W == M.NodeWidth),
            "a node sits in the column of its depth");
        var boxes = a.Boxes.Values.ToList();
        Require(!boxes.Any(one => boxes.Any(other => one != other && one.Overlaps(other))), "no two nodes overlap");
        Require(a.Boxes["ma"].Y == a.Boxes["mdl"].Y && a.Boxes["a_d"].Y == a.Boxes["ma"].Y,
            "the first material and its first texture start level with the model");
        Require(a.Boxes["mb"].Y >= a.Boxes["ma"].Bottom && a.Boxes["b_d"].Y >= a.Boxes["mb"].Y && a.Boxes["n"].Y < a.Boxes["mb"].Y,
            "the second material sits below the first, its own textures beside or below it, and the shared normal stays where the first put it");
        Require(a.Width == M.Width(3) && a.Height >= boxes.Max(box => box.Bottom), "the scene is three columns wide and as tall as its lowest node");

        var two = new NodeScene { Kind = NodeSceneKind.Option, Key = "two" };
        AddChain(two, "x_");
        AddChain(two, "y_");
        var b = NodeLayout.Arrange(two, new NodeViewState(), M);
        var all = b.Boxes.Values.ToList();
        Require(!all.Any(one => all.Any(other => one != other && one.Overlaps(other))), "two chains do not overlap");
        Require(b.Boxes["y_mdl"].Y >= two.Subtree(two.Find("x_mdl")!).Max(card => b.Boxes[card.Id].Bottom),
            "the second chain starts below everything of the first");
    }

    private static void WiresRunFromSocketsToNodes()
    {
        var scene = Chain();
        var a = NodeLayout.Arrange(scene, new NodeViewState(), M, focus: "ma");
        Require(a.Wires.Count == 8, "one wire per link: two materials and six texture slots");
        foreach (var wire in a.Wires)
        {
            var from = a.Boxes[wire.From];
            var to = a.Boxes[wire.To];
            float rowTop = from.Y + M.Header + wire.Socket * M.Row;
            Require(wire.Start.X == from.Right && wire.Start.Y > rowTop && wire.Start.Y < rowTop + M.Row, "a wire starts at its socket's row, on the node's right edge");
            Require(wire.End.X == to.X && wire.End.Y == to.Y + M.Header / 2, "a wire ends at the middle of the target's header, on its left edge");
        }
        Require(a.Wires.Where(wire => wire.Lit).Select(wire => wire.To).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { "a_d", "a_m", "ma", "n" }),
            "the wires of the selected node's chain are lit: the one into it and those out of it");
        Require(a.Wires.All(wire => !wire.Dashed && !wire.Missing), "wires to files of the place itself are solid");

        var linked = new NodeScene { Kind = NodeSceneKind.Option, Key = "linked" };
        linked.Add(new NodeCard { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl",
            Sockets = [Slot("Diffuse", NodeKind.Texture, "game"), Slot("Normal", NodeKind.Texture, "gone"), Slot("Mask", NodeKind.Texture, "nowhere")] }, top: true);
        linked.Add(Texture("game", NodeOrigin.Game));
        linked.Add(Texture("gone", NodeOrigin.Missing));
        var l = NodeLayout.Arrange(linked, new NodeViewState(), M);
        Require(l.Wires.Count == 2, "a socket pointing at a node the scene does not have draws no wire");
        Require(l.Wires.Single(wire => wire.To == "game") is { Dashed: true, Missing: false }
                && l.Wires.Single(wire => wire.To == "gone") is { Dashed: true, Missing: true },
            "a wire to a file from elsewhere is dashed, and one to a missing file is marked");
    }

    private static void FoldsHideWhatANodeLeadsTo()
    {
        var scene = Chain();
        var state = new NodeViewState();
        state.Folds[NodeViewState.FoldKey(scene, scene.Find("mdl")!)] = true;
        var a = NodeLayout.Arrange(scene, state, M);
        Require(a.Order.SequenceEqual(new[] { "mdl" }) && a.Folded.Contains("mdl") && a.Wires.Count == 0,
            "a folded model shows alone, with no wires");
        Require(a.Boxes["mdl"].H == M.Header + M.Row, "a folded node is its header and one row");

        state.Folds[NodeViewState.FoldKey(scene, scene.Find("mdl")!)] = false;
        state.Folds[NodeViewState.FoldKey(scene, scene.Find("ma")!)] = true;
        a = NodeLayout.Arrange(scene, state, M);
        Require(a.Shows("mb") && a.Shows("n") && !a.Shows("a_d") && !a.Shows("a_m"),
            "folding one material hides its own textures and keeps the normal the other one uses");

        var byDefault = new NodeScene { Kind = NodeSceneKind.Item, Key = "races" };
        byDefault.Add(new NodeCard { Id = "second", Kind = NodeKind.Model, Column = 0, Title = "c0101.mdl", FoldedByDefault = true,
            Sockets = [Slot("1 a", NodeKind.Material, "mat")] }, top: true);
        byDefault.Add(new NodeCard { Id = "mat", Kind = NodeKind.Material, Column = 1, Title = "a.mtrl" });
        var fresh = new NodeViewState();
        Require(!NodeLayout.Arrange(byDefault, fresh, M).Shows("mat"), "a node that starts folded hides what it leads to");
        fresh.Folds[NodeViewState.FoldKey(byDefault, byDefault.Find("second")!)] = false;
        Require(NodeLayout.Arrange(byDefault, fresh, M).Shows("mat"), "unfolding it by hand shows it");
        Require(!NodeLayout.IsFolded(byDefault, new NodeViewState(), byDefault.Find("mat")!), "a node that leads nowhere is never folded");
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

    private static void FilesPutUnusedAndPickedFirst()
    {
        var defaults = new NodePlace("opt:", "Default files", "Default files");
        NodeScene Files(bool marksLead)
        {
            var files = new NodeScene { Kind = NodeSceneKind.Files, Key = "files", MarksLead = marksLead };
            files.Add(new NodeCard { Id = "used", Kind = NodeKind.Model, Column = 0, Title = "a.mdl", UsedBy = [defaults] }, top: true);
            files.Add(new NodeCard { Id = "sound", Kind = NodeKind.Sound, Column = 1, Title = "a.scd", UsedBy = [defaults] }, top: true);
            files.Add(new NodeCard { Id = "folded", Kind = NodeKind.Model, Column = 0, Title = "b.mdl", UsedBy = [Long], FoldedByDefault = true,
                Sockets = [Slot("1 a", NodeKind.Material, "picked")] }, top: true);
            files.Add(new NodeCard { Id = "picked", Kind = NodeKind.Material, Column = 1, Title = "b.mtrl", UsedBy = [Long, Rolled], Marked = true });
            files.Add(new NodeCard { Id = "unused", Kind = NodeKind.Texture, Column = 2, Title = "old.tex", UsedBy = [] }, top: true);
            return files;
        }

        var scene = Files(marksLead: true);
        var a = NodeLayout.Arrange(scene, new NodeViewState(), M);
        Require(a.Boxes["unused"].Y < a.Boxes["folded"].Y && a.Boxes["folded"].Y < a.Boxes["used"].Y,
            "Files lists what nothing uses first, then the chains of the pick, then the rest");
        Require(new[] { "used", "sound", "folded", "picked" }.All(id => a.Boxes[id].Y >= a.Boxes["unused"].Bottom),
            "whatever its column, a file in use starts below the files nothing uses");
        Require(a.Shows("picked"), "a chain that starts folded is unfolded when the pick marks a file inside it");
        Require(a.Boxes["picked"].H == M.Header + 2 * M.Row && a.Boxes["unused"].H == M.Header + M.Row,
            "a file has one row per place using it, and one row saying nothing does");
        var wire = a.Wires.Single();
        Require(wire.Start.Y > a.Boxes["folded"].Y + M.Header + M.Row, "the rows of the places sit above the sockets");
        Require(scene.HasMarks && scene.LeadingMarks, "a scene with a marked node has marks, and they lead");

        var quiet = Files(marksLead: false);
        var b = NodeLayout.Arrange(quiet, new NodeViewState(), M);
        Require(quiet.HasMarks && !quiet.LeadingMarks && b.Boxes["unused"].Y < b.Boxes["used"].Y && b.Boxes["used"].Y < b.Boxes["folded"].Y && !b.Shows("picked"),
            "marks that only highlight neither reorder the chains nor unfold them");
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

    private static void HitTestFindsTheParts()
    {
        var scene = Chain();
        scene.Add(new NodeCard { Id = "meta", Kind = NodeKind.Metadata, Column = 1, Title = "Metadata" }, top: true);
        var state = new NodeViewState();
        var a = NodeLayout.Arrange(scene, state, M);
        var model = a.Boxes["mdl"];
        NodeHitResult At(float x, float y) => NodeHit.At(scene, a, M, new Vector2(x, y));

        Require(At(model.X + 5, model.Y + 5) == new NodeHitResult(NodeHitPart.Card, "mdl", -1), "the header selects the node");
        Require(At(model.Right - 2, model.Y + 5).Part == NodeHitPart.Caret, "the fold caret is at the header's right end");
        Require(At(model.Right - M.Button - 2, model.Y + 5).Part == NodeHitPart.Menu, "the menu button is left of the caret");
        var leaf = a.Boxes["n"];
        Require(At(leaf.Right - 2, leaf.Y + 5).Part == NodeHitPart.Menu, "a node that leads nowhere has no caret, so the menu button is at the end");
        var meta = a.Boxes["meta"];
        Require(At(meta.Right - 2, meta.Y + 5).Part == NodeHitPart.Card, "the Metadata node has no menu");

        float second = model.Y + M.Header + M.Row * 1.5f;
        Require(At(model.Right - 2, second) == new NodeHitResult(NodeHitPart.Socket, "mdl", 1), "a socket's dot is at the right end of its row");
        Require(At(model.X + 5, second) == new NodeHitResult(NodeHitPart.Card, "mdl", 1), "the rest of the row selects the node");
        Require(At(model.Right - 2, model.Y + M.Header + M.Row * 2.5f) == new NodeHitResult(NodeHitPart.AddRow, "mdl", 2), "a row that adds something has no dot");
        Require(At(model.Right + M.ColumnGap / 2, model.Y + 5) == NodeHitResult.Nothing, "between the columns there is nothing");

        state.Folds[NodeViewState.FoldKey(scene, scene.Find("mdl")!)] = true;
        a = NodeLayout.Arrange(scene, state, M);
        Require(At(model.Right - 2, model.Y + M.Header + M.Row / 2).Part == NodeHitPart.Card, "a folded node's row has no dot to drag");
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
        Require(NodeRules.DropHint(effect) != NodeRules.DropHint(slot), "the drop hint names what the wire sets");

        var option = new NodeScene { Kind = NodeSceneKind.Option, Key = "o" };
        var draft = new NodeScene { Kind = NodeSceneKind.Item, Key = "d", Draft = true };
        Require(NodeRules.FileDropHint(material, option) != NodeRules.FileDropHint(material, draft), "a file dropped on a node replaces a mod's file and sets a draft's");
        Require(NodeRules.FileDropHint(new NodeCard { Id = "meta", Kind = NodeKind.Metadata, Column = 1, Title = "Metadata" }, option) == null,
            "the Metadata node takes no file");
    }

    private static void LockedSocketsSayWhereTheFileLives()
    {
        var option = new NodeScene { Kind = NodeSceneKind.Option, Key = "o" };
        var group = new NodeScene { Kind = NodeSceneKind.Group, Key = "g" };
        var draft = new NodeScene { Kind = NodeSceneKind.Option, Key = "d", Draft = true };
        NodeCard Material(NodeOrigin origin = NodeOrigin.Here, NodePlace? from = null, NodePlace? sharedWith = null, params NodePlace[] places)
            => new() { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl", Origin = origin, From = from, SharedWith = sharedWith, Places = places.ToList() };

        var elsewhere = Material(NodeOrigin.Elsewhere, Long);
        Require(NodeRules.Popup(elsewhere, option) is { MakeUnique: true, Replace: false } lives && lives.Text.Contains(Long.Label) && lives.GoTo.SequenceEqual([Long]),
            "a file from another option names it and offers Make unique and Go to");
        Require(NodeRules.Popup(elsewhere, group) is { MakeUnique: false, GoTo.Count: 1 }, "a group's view only offers Go to");
        Require(NodeRules.Popup(elsewhere, draft) is { MakeUnique: false, GoTo.Count: 1 }, "so does the build window");
        Require(NodeRules.Popup(elsewhere, new NodeScene { Kind = NodeSceneKind.Item, Key = "i" }) is { MakeUnique: false, GoTo.Count: 1 },
            "and an item's set-up in a mod window: a copy is made where one place of the mod is looked at");

        Require(NodeRules.Popup(Material(sharedWith: Rolled), option) is { MakeUnique: true, GoTo.Count: 0 } sharedPopup && sharedPopup.Text.Contains(Rolled.Label),
            "a file another option has too names it and offers Make unique");
        Require(NodeRules.Popup(Material(places: [Long, Rolled]), group) is { MakeUnique: false } both && both.GoTo.SequenceEqual([Long, Rolled])
                && both.Text.Contains("Long and Rolled"),
            "one file in two options of a group names both and goes to either");
        Require(NodeRules.Popup(Material(NodeOrigin.Game), option) is { Replace: true, MakeUnique: false, GoTo.Count: 0 }, "a game file offers a file of your own");
        Require(NodeRules.Popup(Material(NodeOrigin.BodyMod), option) is { Replace: true }, "so does a body mod's file");
        Require(NodeRules.Popup(Material(), option) == null, "a file the option carries alone has no such popup");
        Require(NodeRules.Joined(["A"]) == "A" && NodeRules.Joined(["A", "B"]) == "A and B" && NodeRules.Joined(["A", "B", "C"]) == "A, B and C",
            "names are joined the way a sentence lists them");

        var inFour = new NodeCard { Id = "m", Kind = NodeKind.Material, Column = 1, Title = "m.mtrl", Origin = NodeOrigin.Here, SharedWith = Rolled, SharedCount = 4 };
        Require(NodeRules.SameFileIn(Material(sharedWith: Rolled), option) == Rolled.Label && NodeRules.SameFileIn(inFour, option) == Rolled.Label + " and 2 more",
            "the inspector names the other option that has the file, and counts the rest");
        Require(NodeRules.SameFileIn(Material(places: [Long, Rolled]), group) == Rolled.Label, "in a group it names the other options of the node");
        Require(NodeRules.SameFileIn(Material(), option) == null && NodeRules.SameFileIn(Material(sharedWith: Rolled), draft) == null
                && NodeRules.SameFileIn(elsewhere, option) == null,
            "a file of one place, a draft's and a file from elsewhere name none");
    }

    private static void PanesGiveWayToThreeColumns()
    {
        const float min = 180, split = 6;
        float wanted = NodeFit.Wanted(chrome: 30, scale: 1);
        Require(wanted == 3 * 170 + 2 * 26 + 2 * 4 + 30, "three columns of the narrowest nodes, their gaps and the canvas's own padding");

        // The default panes (300 and 460) and the wider left pane a user may have saved (405 and 396).
        foreach (var (left, inspector) in new[] { (300f, 460f), (405f, 396f) })
        {
            var plain = NodeFit.Widths(1264, left, inspector, 0, min, split);
            Require(plain == (left, 1264 - left - inspector - split * 2, inspector), "a view that is not nodes keeps the panes as saved");

            var normal = NodeFit.Widths(1264, left, inspector, wanted, min, split);
            Require(normal.Left == left && normal.Centre == wanted && normal.Inspector == 1264 - left - wanted - split * 2 && normal.Inspector >= min,
                "at the default window size the inspector narrows until three columns fit");

            var wide = NodeFit.Widths(2013, left, inspector, wanted, min, split);
            Require(wide == (left, 2013 - left - inspector - split * 2, inspector), "a wide window keeps the panes as saved");

            var middle = NodeFit.Widths(1424, left, inspector, wanted, min, split);
            Require(middle.Centre >= wanted && middle.Inspector <= inspector && middle.Inspector >= min, "a window in between narrows the inspector only as far as needed");

            var small = NodeFit.Widths(884, left, inspector, wanted, min, split);
            Require(small.Inspector == min && small.Centre < wanted && small.Centre == 884 - small.Left - min - split * 2,
                "at the smallest window the inspector stops at its minimum and the canvas scrolls sideways");
        }

        Require(NodeFit.NodeWidth(wanted, 30, 1) == NodeMetrics.MinNodeWidth, "a centre that just fits three columns has the narrowest nodes");
        Require(NodeFit.NodeWidth(300, 30, 1) == NodeMetrics.MinNodeWidth, "they get no narrower in a smaller centre");
        Require(NodeFit.NodeWidth(1200, 30, 1) == NodeMetrics.MaxNodeWidth, "and no wider than the widest in a large one");
        float between = NodeFit.NodeWidth(700, 30, 1);
        Require(between > NodeMetrics.MinNodeWidth && between < NodeMetrics.MaxNodeWidth
                && NodeMetrics.At(1, between).Width(3) + 30 <= 700.01f, "in between they take the room there is");
        Require(NodeFit.NodeWidth(wanted * 2, 60, 2) == NodeFit.NodeWidth(wanted, 30, 1) * 2, "sizes follow the interface scale");

        Require(NodeFit.SavedInspector(saved: 396, shownBefore: 250, shownAfter: 250) == 396, "a click on the splitter while the inspector is narrowed saves nothing");
        Require(NodeFit.SavedInspector(saved: 396, shownBefore: 250, shownAfter: 300) == 300, "dragging it saves the width it was dragged to");
        Require(NodeFit.MaxInspector(1264, 405, 0, min, split) == 1264 - 405 - min - split * 2, "the inspector can be dragged until the centre is at its minimum");
        Require(NodeFit.MaxInspector(1264, 405, wanted, min, split) == NodeFit.Widths(1264, 405, 396, wanted, min, split).Inspector,
            "in a node view it stops where three columns would no longer fit");
        Require(NodeFit.MaxInspector(884, 300, wanted, min, split) == min, "and never under its minimum");
    }

    private static void ColumnsWidenToTheirLongestName()
    {
        var scene = Chain();
        // One material's name needs 400, a texture's more than any node gets; everything else fits.
        float Wanted(NodeCard card) => card.Id == "mb" ? 400 : card.Id == "n" ? 900 : 100;
        var a = NodeLayout.Arrange(scene, new NodeViewState(), M, wanted: Wanted);
        Require(a.Boxes["mdl"].W == M.NodeWidth && a.Boxes["mdl"].X == M.ColumnX(0), "a column whose names fit keeps the node width");
        Require(a.Boxes["ma"].W == 400 && a.Boxes["mb"].W == 400 && a.Boxes["ma"].X == M.ColumnX(1),
            "a column takes the width of its longest name, for every node in it");
        Require(a.Boxes["n"].W == M.Widest && a.Boxes["a_d"].W == M.Widest && a.Boxes["n"].X == a.Boxes["ma"].Right + M.ColumnGap,
            "a name wider than the widest node stops there, and the next column moves over");
        Require(a.Width == a.Boxes["n"].Right + M.Left, "the scene is as wide as its columns");
        var boxes = a.Boxes.Values.ToList();
        Require(!boxes.Any(one => boxes.Any(other => one != other && one.Overlaps(other))), "wider columns do not overlap");
        Require(a.Wires.Count > 0 && a.Wires.All(wire => wire.Start.X == a.Boxes[wire.From].Right && wire.End.X == a.Boxes[wire.To].X),
            "wires run from the widened nodes' edges");

        var state = new NodeViewState();
        state.SetFold(scene, scene.Find("mdl")!, true);
        var folded = NodeLayout.Arrange(scene, state, M, wanted: Wanted);
        Require(folded.Width == M.Width(3), "a name folded out of view widens nothing");
    }

    private static void ZoomScalesTheSceneAboutTheMouse()
    {
        Require(NodeFit.Zoomed(1, 1) > 1 && NodeFit.Zoomed(1, -1) < 1 && NodeFit.Zoomed(1, 0) == 1, "the wheel zooms in and out");
        Require(NodeFit.Zoomed(1.9f, 5) == NodeFit.MaxZoom && NodeFit.Zoomed(0.6f, -5) == NodeFit.MinZoom, "only between the limits");
        Require(NodeFit.ClampZoom(float.NaN) == 1 && NodeFit.ClampZoom(0) == 1 && NodeFit.ClampZoom(9) == NodeFit.MaxZoom,
            "a broken saved zoom reads as 100%, a large one as the largest");

        // Every size follows the zoom, the names' widths too, so the scene only gets larger.
        var scene = Chain();
        float Wanted(NodeCard card) => card.Id == "mb" ? 400 : 100;
        var plain = NodeLayout.Arrange(scene, new NodeViewState(), NodeMetrics.At(1, 170), wanted: Wanted);
        var zoomed = NodeLayout.Arrange(scene, new NodeViewState(), NodeMetrics.At(1.5f, 170 * 1.5f), wanted: card => Wanted(card) * 1.5f);
        static bool Near(float a, float b) => MathF.Abs(a - b) < 0.01f;
        Require(plain.Boxes.All(pair => zoomed.Boxes[pair.Key] is var box && Near(box.X, pair.Value.X * 1.5f) && Near(box.Y, pair.Value.Y * 1.5f)
                && Near(box.W, pair.Value.W * 1.5f) && Near(box.H, pair.Value.H * 1.5f)) && Near(zoomed.Width, plain.Width * 1.5f),
            "a zoomed scene is the same scene, larger");

        var scroll = new Vector2(120, 300);
        var mouse = new Vector2(250, 90);
        var after = NodeFit.ScrollAfterZoom(scroll, mouse, 1.5f);
        Require(Vector2.Distance(after + mouse, (scroll + mouse) * 1.5f) < 0.01f, "the point under the mouse stays under it");
        Require(NodeFit.ScrollAfterZoom(new Vector2(10, 10), new Vector2(200, 200), 0.5f) == Vector2.Zero, "zooming out near the top left stops at the start");
        Require(NodeFit.ScrollAfterZoom(scroll, mouse, 1) == scroll, "Ctrl and the wheel at a limit leave the view where it was");
    }

    private static void SavedFoldsKeepTheNewest()
    {
        var state = new NodeViewState();
        for (int i = 0; i < 5; i++)
            state.Folds["scene|n" + i] = true;
        var saved = state.Saved(3);
        Require(saved.Count == 3 && saved.Contains("n+|scene|n4") && !saved.Contains("n+|scene|n0"), "a saved list over the cap keeps the newest folds");

        var scene = Chain();
        var model = scene.Find("mdl")!;
        var material = scene.Find("ma")!;
        var other = scene.Find("mb")!;
        var set = new NodeViewState();
        set.SetFold(scene, model, false);
        Require(set.Folds.Count == 0 && set.Saved(10).Count == 0, "unfolding a node that is unfolded anyway keeps nothing");
        set.SetFold(scene, model, true);
        set.SetFold(scene, material, true);
        set.SetFold(scene, model, false);
        Require(set.Saved(10).SequenceEqual(["n+|scene|ma"]), "unfolding a folded node again drops its entry");
        set.SetFold(scene, other, true);
        set.SetFold(scene, material, true);
        Require(set.Saved(10).SequenceEqual(["n+|scene|mb", "n+|scene|ma"]) && set.Saved(1).SequenceEqual(["n+|scene|ma"]),
            "the list runs oldest to newest, a fold set again counting as new, and the cap keeps the newest");

        var byDefault = new NodeScene { Kind = NodeSceneKind.Item, Key = "races" };
        byDefault.Add(new NodeCard { Id = "second", Kind = NodeKind.Model, Column = 0, Title = "c0101.mdl", FoldedByDefault = true,
            Sockets = [Slot("1 a", NodeKind.Material, "mat")] }, top: true);
        byDefault.Add(new NodeCard { Id = "mat", Kind = NodeKind.Material, Column = 1, Title = "a.mtrl" });
        var race = new NodeViewState();
        race.SetFold(byDefault, byDefault.Find("second")!, true);
        Require(race.Folds.Count == 0, "folding a node that starts folded keeps nothing");
        race.SetFold(byDefault, byDefault.Find("second")!, false);
        Require(race.Saved(10).SequenceEqual(["n-|races|second"]), "unfolding it is kept");

        var files = new NodeScene { Kind = NodeSceneKind.Files, Key = "files" };
        files.Add(new NodeCard { Id = "folded", Kind = NodeKind.Model, Column = 0, Title = "b.mdl", UsedBy = [Long], FoldedByDefault = true,
            Sockets = [Slot("1 a", NodeKind.Material, "picked")] }, top: true);
        files.Add(new NodeCard { Id = "picked", Kind = NodeKind.Material, Column = 1, Title = "b.mtrl", UsedBy = [Long], Marked = true });
        var pick = new NodeViewState();
        pick.SetFold(files, files.Find("folded")!, true);
        Require(pick.Folds.Count == 1 && NodeLayout.IsFolded(files, pick, files.Find("folded")!),
            "a chain the pick unfolded folds by hand: the default is what the view does now");
        pick.SetFold(files, files.Find("folded")!, false);
        Require(pick.Saved(10).SequenceEqual(["n-|files|folded"]), "and unfolded again it stays open when the pick moves");

        var copies = WithCopies(rolledWins: true);
        var shown = new NodeViewState();
        shown.ShowCopies(copies, "a.mtrl", true);
        Require(shown.Saved(10).SequenceEqual(["nc|copies|a.mtrl"]), "every copy shown is kept");
        shown.ShowCopies(copies, "a.mtrl", false);
        Require(shown.Saved(10).Count == 0, "only the one in use again keeps nothing");

        var full = Enumerable.Range(0, 4).Select(i => "n+|scene|old" + i).ToList();
        var loaded = new NodeViewState();
        loaded.Load(full);
        Require(loaded.Saved(4).SequenceEqual(full), "a loaded list saves back in its order");
        loaded.SetFold(scene, material, true);
        var after = loaded.Saved(4);
        Require(after.Count == 4 && after[^1] == "n+|scene|ma" && !after.Contains("n+|scene|old0") && after.Contains("n+|scene|old1"),
            "a fold set after loading a full list is kept and the first loaded one leaves");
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
        Require(reasons.All(reason => !string.IsNullOrEmpty(reason)) && reasons.Distinct().Count() == reasons.Length,
            "a missing file, an empty slot, the node already used, one that takes no wire and one outside the next column each say why");
        Require(reasons.All(reason => !reason!.Contains("...") && !reason.Contains('…')), "no reason ends in an ellipsis");

        var effect = Slot("Effect", NodeKind.Effect, "vfx");
        var model = new NodeCard { Id = "mdl", Kind = NodeKind.Model, Column = 0, Title = "top.mdl", Sockets = [effect] };
        Require(NodeRules.WhyNotDrop(model, effect, new NodeCard { Id = "vfx", Kind = NodeKind.Effect, Column = 1, Title = "ve0005.avfx" }) != Why(Texture("current")),
            "the effect a socket already uses is named as an effect");

        var option = new NodeScene { Kind = NodeSceneKind.Option, Key = "o" };
        var item = new NodeScene { Kind = NodeSceneKind.Item, Key = "i" };
        Require(NodeRules.FileDropHint(Texture("other", NodeOrigin.Elsewhere, Long), option) == NodeRules.FileDropHint(material, option) + " in " + Long.Label
                && NodeRules.FileDropHint(Texture("other", NodeOrigin.Elsewhere), option) == NodeRules.FileDropHint(material, option),
            $"a file dropped on another option's file replaces it there, and says where ({NodeRules.FileDropHint(Texture("other", NodeOrigin.Elsewhere, Long), option)})");
        Require(NodeRules.FileDropHint(Texture("game", NodeOrigin.Game), option) == null
                && NodeRules.FileDropHint(new NodeCard { Id = "race", Kind = NodeKind.Model, Column = 0, Title = "c0101.mdl" }, item) == null,
            "where the drop's result depends on more than the node, no hint is given");
    }
}
