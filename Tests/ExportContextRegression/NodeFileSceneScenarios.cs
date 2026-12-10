using InstantEdit.Services.ItemEffects;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;
using Fx = ModCheckFixtures;
using TestMod = ModItemReaderScenarios.TestMod;

/// <summary>
/// An open mod's files as node scenes: an option's whole chain, the copy in use among several
/// places, each kind of group, the entries by kind, the whole mod, and what each node's menu and
/// chips offer.
/// </summary>
internal static class NodeFileSceneScenarios
{
    private const string Set     = "chara/equipment/e6000/";
    private const string Model   = Set + "model/c0201e6000_top.mdl";
    private const string MatA    = Set + "material/v0001/mt_c0201e6000_top_a.mtrl";
    private const string MatB    = Set + "material/v0001/mt_c0201e6000_top_b.mtrl";
    private const string Diffuse = Set + "texture/v01_c0201e6000_top_a_d.tex";
    private const string Normal  = Set + "texture/v01_c0201e6000_top_n.tex";
    private const string Mask    = Set + "texture/v01_c0201e6000_top_a_m.tex";
    private const string Gone    = Set + "texture/v01_c0201e6000_top_b_s.tex";
    private const string Spec    = Set + "texture/v01_c0201e6000_top_a_s.tex";
    private const string Sound   = "sound/test/top_swish.scd";
    private const string Loose   = "chara/common/texture/test_detail.tex";

    private static readonly NodeMetrics M = NodeMetrics.At(1f, 170f);

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "NodeFileScenes");
        Directory.CreateDirectory(root);
        PrecedenceFollowsPenumbra();
        OptionShowsItsWholeChain(root);
        OptionWithOnlyATextureShowsWhatLeadsToIt(root);
        CopiesInOtherOptionsShareOneKey(root);
        GroupsShowTheirOptions(root);
        EntriesFollowTheTree(root);
        WholeModListsEveryFile(root);
        WholeModListsUnusedFiles(root);
        PickMarksItsFiles(root);
        LargeModUnfoldsThePick(root);
        RewiredModelSaysSo(root);
        WiresFollowTheFiles(root);
        EffectsAndMetadata(root);
        MakeUniqueNamesTheOption(root);
        MenusKeepWhatTheTreeOffers(root);
        ChipsSayWhereAFileComesFrom(root);
        LargeScenesStartFolded(root);
        PageFindsNodesAndKeepsFolds(root);
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    /// <summary>
    /// A top: its material A (normal, a game mask, a diffuse) in the default files; the model in
    /// Sleeves › Long and Sleeves › Rolled (two files), each with material B, one file both share;
    /// Colour › Black and Colour › Red with a diffuse of their own; a fourth slot of material A that
    /// only a file swap in Rolled serves; a sound and a loose texture in the default files.
    /// </summary>
    private static (ResourceGraph Graph, PenumbraModMeta Meta) Top(string root, string name)
    {
        var (_, graph, meta) = TopMod(root, name).Open(vanilla: new FakeVanillaFiles().Add(Mask));
        return (graph, meta);
    }

    /// <summary>The folder of <see cref="Top"/>, before it is read.</summary>
    private static TestMod TopMod(string root, string name)
    {
        var mod = new TestMod(root, name);
        var sleeves = mod.Group("Sleeves", "Multi", "Long", "Rolled");
        var colour = mod.Group("Colour", "Single", "Black", "Red");
        var model = Fx.Mdl(["/mt_c0201e6000_top_a.mtrl", "/mt_c0201e6000_top_b.mtrl"]);
        mod.File(MatA, Fx.Mtrl([Normal, Mask, Diffuse, Spec],
                samplers: [new(Fx.SamplerNormal, 0), new(Fx.SamplerMask, 1), new(Fx.SamplerDiffuse, 2), new(Fx.SamplerIndex, 3)]))
           .File(Normal, Fx.Tex())
           .File(Diffuse, Fx.Tex())
           .File(Sound, [1, 2, 3, 4])
           .File(Loose, Fx.Tex())
           .File(Model, model, TestMod.Option(sleeves, 0))
           .File(Model, model, TestMod.Option(sleeves, 1))
           .File(MatB, Fx.Mtrl([Normal, Gone]), TestMod.Option(sleeves, 0), rel: "shared/mt_b.mtrl")
           .File(MatB, Fx.Mtrl([Normal, Gone]), TestMod.Option(sleeves, 1), rel: "shared/mt_b.mtrl")
           .File(Diffuse, Fx.Tex(8, 8), TestMod.Option(colour, 0))
           .File(Diffuse, Fx.Tex(16, 16), TestMod.Option(colour, 1));
        TestMod.Option(sleeves, 1)["FileSwaps"] = new JObject { [Spec] = Set + "texture/v01_c0201e6000_top_b_m.tex" };
        return mod;
    }

    /// <summary>Writes a file into a mod's folder that its meta.json does not name.</summary>
    private static void Stray(TestMod mod, string rel, byte[] content)
    {
        var full = Path.Combine(mod.Folder, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
    }

    private static OptionRef Ref(PenumbraModMeta meta, string group, string option)
        => meta.Groups.Single(g => g.Name == group).FileSets.Single(o => o.Name == option).Ref;

    /// <summary>The collection's picks: the mod on and these options picked; nothing known with null.</summary>
    private static Func<OptionRef, bool?> Picks(PenumbraModMeta meta, params (string Group, string Option)[] picked)
    {
        var on = picked.Select(p => Ref(meta, p.Group, p.Option)).ToHashSet();
        return option => option.IsDefault || on.Contains(option);
    }

    private static FileSceneSource Source(ResourceGraph graph, PenumbraModMeta meta, Func<OptionRef, bool?>? picks = null)
        => new(graph, meta, OptionPrecedence.For(meta, "", picks));

    private static ResourceNode NodeOf(NodeCard card) => (ResourceNode)card.Tag!;

    private static List<NodeCard> At(NodeScene scene, string gamePath)
        => scene.Cards.Where(card => card.Tag is ResourceNode node && node.GamePath == gamePath).ToList();

    private static NodeCard One(NodeScene scene, string gamePath)
    {
        var cards = At(scene, gamePath);
        Require(cards.Count == 1, $"one node for {Path.GetFileName(gamePath)} (found {cards.Count})");
        return cards[0];
    }

    /// <summary>Laid out with every copy shown and with only the ones in use: no two nodes overlap either way.</summary>
    private static void Placed(NodeScene scene, string what)
    {
        foreach (bool open in new[] { false, true })
        {
            var state = new NodeViewState();
            if (open)
                foreach (var copies in scene.Cards.Select(card => card.CopiesKey).OfType<string>().Distinct())
                    state.OpenCopies.Add(NodeViewState.CopiesKey(scene, copies));
            var arranged = NodeLayout.Arrange(scene, state, M);
            var boxes = arranged.Boxes.Values.ToList();
            Require(!boxes.Any(one => boxes.Any(other => one != other && one.Overlaps(other))), $"{what}: no two nodes overlap{(open ? " with every copy shown" : "")}");
            Require(scene.Tops.Count == 0 || arranged.Order.Count > 0, $"{what}: the scene places its nodes");
        }
    }

    // ── Precedence ───────────────────────────────────────────────────────────

    private static void PrecedenceFollowsPenumbra()
    {
        var a = new JObject { ["Name"] = "A", ["Type"] = "Multi", ["Priority"] = 1, ["Options"] = new JArray(
            new JObject { ["Name"] = "a1", ["Priority"] = 0 }, new JObject { ["Name"] = "a2", ["Priority"] = 0 }, new JObject { ["Name"] = "a3", ["Priority"] = 5 }) };
        var b = new JObject { ["Name"] = "B", ["Type"] = "Single", ["Priority"] = 1, ["Options"] = new JArray(new JObject { ["Name"] = "b1" }, new JObject { ["Name"] = "b2" }) };
        var c = new JObject { ["Name"] = "C", ["Type"] = "Multi", ["Priority"] = 3, ["Options"] = new JArray(new JObject { ["Name"] = "c1" }) };
        var meta = PenumbraModMeta.Parse(new JObject { ["FileVersion"] = 3, ["Name"] = "Precedence", ["Groups"] = new JArray(a, b, c) }.ToString());

        ResourceNode Copy(OptionRef option) => new() { Id = option.Serialize() + "|p", GamePath = "p.tex", Kind = ResourceKind.Texture, Origin = OriginKind.ModFile, Option = option };
        var def = Copy(OptionRef.Default);
        var a1 = Copy(Ref(meta, "A", "a1")); var a2 = Copy(Ref(meta, "A", "a2")); var a3 = Copy(Ref(meta, "A", "a3"));
        var b1 = Copy(Ref(meta, "B", "b1")); var b2 = Copy(Ref(meta, "B", "b2")); var c1 = Copy(Ref(meta, "C", "c1"));
        var all = new List<ResourceNode> { def, a1, a2, a3, b1, b2, c1 };
        OptionPrecedence With(params (string, string)[] picked) => OptionPrecedence.For(meta, "", Picks(meta, picked));

        Require(With(("A", "a1"), ("A", "a2")).Winner(all) == a1, "a pick-any group: on equal option priority the earlier option wins");
        Require(With(("A", "a1"), ("A", "a3")).Winner(all) == a3, "a pick-any group: the higher option priority wins");
        Require(With(("A", "a1"), ("B", "b1")).Winner(all) == b1, "on equal group priority the later group wins");
        Require(With(("A", "a3"), ("C", "c1")).Winner(all) == c1, "the higher group priority wins whatever the option priority");
        Require(With(("B", "b2")).Winner(all) == b2 && With(("B", "b1")).Winner(all) == b1, "a pick-one group: the picked option wins");
        Require(With().Winner(all) == def && With().InUse(all) == def, "with no option picked the default files are in use");
        Require(With(("A", "a2")).Winner([def, a2]) == a2, "any group beats the default files");

        var unknown = OptionPrecedence.For(meta, "", null);
        Require(!unknown.PicksKnown && unknown.InUse(all) == null, "without the picks nothing is known to be in use");
        Require(unknown.Winner(all, near: b2.Option) == b2, "without the picks the referencing file's own option comes first");
        Require(unknown.Winner(all) == def, "then the default files");
        Require(unknown.Winner([b1, a2, c1]) == a2, "then the first other place, in the mod's order");

        var viewing = With(("B", "b1"));
        Require(viewing.Winner(all, viewed: b2.Option) == b2 && viewing.IsOn(b1.Option, b2.Option) == false && viewing.IsOn(b2.Option, b2.Option) == true,
            "the option looked at counts as on, and the other options of its pick-one group as off");
        Require(viewing.Winner([def, a1], viewed: a1.Option) == a1, "an option looked at beats the default files");

        var disabled = OptionPrecedence.For(meta, "", _ => false);
        Require(disabled.PicksKnown && disabled.InUse(all) == null && disabled.Winner(all) == def, "with the mod off nothing is in use, and the order without picks stands");

        // meta.json read again (Penumbra changed a priority) is a new object whose revision starts at 0 again.
        var key = new PrecedenceKey();
        var mod = new object();
        var reread = PenumbraModMeta.Parse(new JObject { ["FileVersion"] = 3, ["Name"] = "Precedence", ["Groups"] = new JArray(a, b, c) }.ToString());
        Require(key.Changed(mod, meta) && !key.Changed(mod, meta) && reread.Revision == meta.Revision && key.Changed(mod, reread) && !key.Changed(mod, reread),
            "a precedence is built again for meta.json read again, though its revision is the same");
        Require(key.Changed(new object(), reread), "and for another mod");
    }

    // ── Option views ─────────────────────────────────────────────────────────

    private static void OptionShowsItsWholeChain(string root)
    {
        var (graph, meta) = Top(root, "whole-chain");
        var long_ = Ref(meta, "Sleeves", "Long");
        var scene = FileSceneBuilder.ForOption(long_, Source(graph, meta));
        Require(scene.Kind == NodeSceneKind.Option && scene.HasChainTick && scene.Key == ResourceGraph.OptionRootId(long_), "an option's scene is keyed by its entry");

        var model = One(scene, Model);
        Require(model is { Origin: NodeOrigin.Here, Kind: NodeKind.Model, Column: 0 } && scene.Tops.SequenceEqual([model.Id]) && NodeOf(model).Option == long_,
            "the option's own model is the top of its chain");
        Require(model.Sockets.Select(s => s.Label).SequenceEqual(["1 top_a", "2 top_b", "+ New material"])
                && model.Sockets.Take(2).All(s => s.Takes == NodeKind.Material) && model.Sockets[2].Placeholder,
            $"a model has one socket per material slot and a row to add one ({string.Join(", ", model.Sockets.Select(s => s.Label))})");

        var a = One(scene, MatA);
        Require(a is { Origin: NodeOrigin.Elsewhere, Kind: NodeKind.Material, Column: 1 } && a.From?.Label == "Default files" && a.From.Key == ResourceGraph.OptionRootId(OptionRef.Default),
            "a material the option only uses comes from the default files");
        Require(model.Sockets[0].To.SequenceEqual([a.Id]), "the slot's wire goes to it");
        Require(a.Sockets.All(s => s.Takes == NodeKind.Texture) && a.Sockets.Count == 4 && a.Sockets.Take(3).Select(s => s.Label).SequenceEqual(["Normal", "Mask / Multiply", "Diffuse"]),
            $"a material has one socket per texture slot, named as the tree names them ({string.Join(", ", a.Sockets.Select(s => s.Label))})");

        var normal = One(scene, Normal);
        Require(normal is { Origin: NodeOrigin.Elsewhere, Column: 2, Kind: NodeKind.Texture } && a.Sockets[0].To.SequenceEqual([normal.Id]), "its normal is the default files' too");
        var mask = One(scene, Mask);
        Require(mask is { Origin: NodeOrigin.Game, From: null } && a.Sockets[1].To.SequenceEqual([mask.Id]), "a texture only the game has is a game file");

        var b = One(scene, MatB);
        Require(b is { Origin: NodeOrigin.Here, SharedCount: 2 } && b.SharedWith?.Short == "Rolled" && NodeRules.Shared(b, scene),
            "a file two options share is the option's own, shared with the other");
        var gone = One(scene, Gone);
        Require(gone.Origin == NodeOrigin.Missing && b.Sockets[1].To.SequenceEqual([gone.Id]), "a texture nothing has is missing");

        var diffuse = At(scene, Diffuse);
        Require(diffuse.Count == 3 && diffuse.All(card => card.Origin == NodeOrigin.Elsewhere) && diffuse.Select(card => card.CopiesKey).Distinct().Count() == 1
                && diffuse[0].CopiesKey != null && diffuse.Count(card => card.Wins) == 1 && a.Sockets[2].To.Count == 3,
            "a texture three other places have is three copies with one key, one of them in use");
        Require(diffuse.Single(card => card.Wins).From?.Label == "Default files", "without the picks the default files' copy is the one in use");

        var picked = FileSceneBuilder.ForOption(long_, Source(graph, meta, Picks(meta, ("Colour", "Red"), ("Sleeves", "Long"))));
        Require(At(picked, Diffuse).Single(card => card.Wins).From?.Label == "Colour › Red", "with the picks the option in use beats the default files");
        Require(At(picked, Diffuse).Single(card => card.Wins).From?.On == true, "and its place says it is on");

        var rolled = FileSceneBuilder.ForOption(Ref(meta, "Sleeves", "Rolled"), Source(graph, meta));
        var swap = One(rolled, Spec);
        Require(swap.Origin == NodeOrigin.Swap && swap.Sub.Length > 0 && One(rolled, MatA).Sockets[3].To.SequenceEqual([swap.Id]), "the option's own file swap stands in its chain");
        Require(One(scene, Spec) is { Origin: NodeOrigin.Elsewhere, From.Short: "Rolled" } && a.Sockets[3].To.Count == 1,
            "another option's file swap is a file from elsewhere");

        Placed(scene, "an option's chain");
        Placed(rolled, "an option with a swap");
    }

    private static void OptionWithOnlyATextureShowsWhatLeadsToIt(string root)
    {
        var (graph, meta) = Top(root, "texture-only");
        var black = Ref(meta, "Colour", "Black");
        var scene = FileSceneBuilder.ForOption(black, Source(graph, meta, Picks(meta, ("Colour", "Red"), ("Sleeves", "Long"))));

        var own = One(scene, Diffuse);
        Require(own.Origin == NodeOrigin.Here && NodeOf(own).Option == black && own.Replaces?.Label == "Default files" && own.UsedInstead == null,
            "the option's own diffuse replaces the default files' copy; seen from the option, its pick-one neighbour is off");
        Require(One(scene, MatA).Sockets.Single(s => s.Label == "Diffuse").To.SequenceEqual([own.Id]),
            "the default files' material leads to the option's own diffuse, not to the copies elsewhere");
        var models = At(scene, Model);
        Require(models.Count == 2 && models.All(card => card.Origin == NodeOrigin.Elsewhere && scene.Tops.Contains(card.Id)) && models.Count(card => card.Wins) == 1
                && models.Single(card => card.Wins).From?.Short == "Long",
            "the models that load it are the tops, one copy per option, the one picked in use");

        var defaults = FileSceneBuilder.ForOption(OptionRef.Default, Source(graph, meta, Picks(meta, ("Colour", "Red"))));
        var lost = One(defaults, Diffuse);
        Require(lost.Origin == NodeOrigin.Here && lost.UsedInstead?.Label == "Colour › Red", "the default files' diffuse is off while the picked option's is in use");
        Require(One(FileSceneBuilder.ForOption(OptionRef.Default, Source(graph, meta)), Diffuse).UsedInstead == null, "without the picks it is not called off");

        Placed(scene, "an option with only a texture");
        Placed(defaults, "the default files");
    }

    /// <summary>A model in Fit › Loose whose material lives in Colour › Black and Colour › Red, not in the default files.</summary>
    private static void CopiesInOtherOptionsShareOneKey(string root)
    {
        var mod = new TestMod(root, "copies");
        var fit = mod.Group("Fit", "Single", "Loose");
        var colour = mod.Group("Colour", "Single", "Black", "Red");
        mod.File(Model, Fx.Mdl(["/mt_c0201e6000_top_a.mtrl"]), TestMod.Option(fit, 0))
           .File(MatA, Fx.Mtrl([Normal]), TestMod.Option(colour, 0))
           .File(MatA, Fx.Mtrl([Normal]), TestMod.Option(colour, 1));
        var (_, graph, meta) = mod.Open();
        var loose = Ref(meta, "Fit", "Loose");

        var scene = FileSceneBuilder.ForOption(loose, Source(graph, meta, Picks(meta, ("Colour", "Red"))));
        var copies = At(scene, MatA);
        var model = One(scene, Model);
        Require(copies.Count == 2 && copies[0].CopiesKey == copies[1].CopiesKey && copies[0].CopiesKey != null && copies.Count(card => card.Wins) == 1
                && copies.Single(card => card.Wins).From?.Short == "Red",
            "the copies of one game path share a key and the picked one is in use");
        Require(model.Sockets[0].To.Count == 2 && copies.All(card => model.Sockets[0].To.Contains(card.Id)), "the slot points at every copy");

        var unknown = FileSceneBuilder.ForOption(loose, Source(graph, meta));
        Require(At(unknown, MatA).Single(card => card.Wins).From?.Short == "Black", "without the picks the first option in the mod's order stands for them");

        var state = new NodeViewState();
        var shown = NodeLayout.Arrange(scene, state, M);
        Require(copies.Count(card => shown.Shows(card.Id)) == 1, "only the copy in use is drawn");
        state.OpenCopies.Add(NodeViewState.CopiesKey(scene, copies[0].CopiesKey!));
        Require(copies.All(card => NodeLayout.Arrange(scene, state, M).Shows(card.Id)), "unfolding them draws every option's");
        Require(!At(scene, Normal).Any(card => !copies.Single(c => c.Wins).Sockets[0].To.Contains(card.Id)),
            "only the chain of the copy in use is followed");
        Placed(scene, "copies in other options");
    }

    // ── Group views ──────────────────────────────────────────────────────────

    private static void GroupsShowTheirOptions(string root)
    {
        var (graph, meta) = Top(root, "groups");
        var source = Source(graph, meta);

        var colour = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Colour"), source);
        var diffuse = At(colour, Diffuse);
        Require(colour.Kind == NodeSceneKind.Group && colour.HasChainTick && colour.Key == ResourceGraph.GroupRootId(meta.Groups.Single(g => g.Name == "Colour").Id),
            "a group's scene is keyed by its entry");
        Require(diffuse.Count == 2 && diffuse.All(card => card.Origin == NodeOrigin.Here && card.Places.Count == 1 && card.CopiesKey == null)
                && diffuse.Select(card => card.Places[0].Short).SequenceEqual(["Black", "Red"]),
            "a pick-one group: each option's own file is a node of its own, named by its option");
        Require(One(colour, MatA).Sockets.Single(s => s.Label == "Diffuse").To.Count == 2, "the default files' material leads to both");
        Require(At(colour, Model).All(card => card.Origin == NodeOrigin.Elsewhere) && At(colour, Model).All(card => colour.Tops.Contains(card.Id)),
            "what leads to them from elsewhere is the top of the chain");

        var sleeves = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Sleeves"), source);
        var models = At(sleeves, Model);
        var shared = One(sleeves, MatB);
        Require(models.Count == 2 && models.All(card => card.Origin == NodeOrigin.Here && card.Places.Count == 1),
            "a pick-any group: two files at one game path are two nodes");
        Require(shared.Places.Select(p => p.Short).SequenceEqual(["Long", "Rolled"]) && NodeRules.Shared(shared, sleeves)
                && NodeRules.Popup(shared, sleeves) is { MakeUnique: false } popup && popup.GoTo.Count == 2,
            "one file in two of its options is one node naming both, which only offers Go to");
        Require(models.All(card => card.Sockets[1].To.SequenceEqual([shared.Id])), "both models lead to it");
        var (long_, rolled) = (Ref(meta, "Sleeves", "Long"), Ref(meta, "Sleeves", "Rolled"));
        Require(NodeActions.OptionsOf(shared, sleeves).SequenceEqual([long_, rolled])
                && models.Select(card => NodeActions.OptionsOf(card, sleeves).Single()).ToHashSet().SetEquals([long_, rolled]),
            "Remove and Revert on a group's node act on every option it stands for");
        Require(NodeActions.OneOptionOnly(shared, sleeves) is { } oneOnly && oneOnly.Contains("Long") && oneOnly.Contains("Rolled") && !oneOnly.Contains("...")
                && models.All(card => NodeActions.OneOptionOnly(card, sleeves) == null),
            $"what changes one option's entry is refused there, naming the options ({NodeActions.OneOptionOnly(shared, sleeves)})");
        // "Go to" an option from an item's set-up picks the file it carries there.
        var red = Ref(meta, "Colour", "Red");
        var toFile = FileSceneIndex.TargetFor(meta, red, Diffuse);
        Require(toFile == Target.ForResource(ResourceGraph.OptionRootId(red), Diffuse, red.Serialize())
                && new FileSceneIndex(FileSceneBuilder.ForOption(red, source)).Find(toFile.Path, OptionRef.Parse(toFile.Option)) is not null,
            "Go to an option from an item picks the file it carries there");
        Require(FileSceneIndex.TargetFor(meta, red, Model) == Target.ForRoot(ResourceGraph.OptionRootId(red))
                && FileSceneIndex.TargetFor(meta, red, null) == Target.ForRoot(ResourceGraph.OptionRootId(red)),
            "an option without that file, or no file named, opens the option alone");
        var inLong = FileSceneBuilder.ForOption(long_, source);
        Require(NodeActions.OptionsOf(One(inLong, MatB), inLong).SequenceEqual([long_]) && NodeActions.OneOptionOnly(One(inLong, MatB), inLong) == null,
            "an option's own view acts on its one entry");

        // The file stays when another entry still names it, the ones removed aside.
        var removing = TopMod(root, "groups-remove");
        var (_, _, rMeta) = removing.Open(vanilla: new FakeVanillaFiles().Add(Mask));
        rMeta.Save(removing.Folder, backupFirst: false);
        var project = ModProject.Load(removing.Folder);
        var (rLong, rRolled) = (Ref(project.Meta, "Sleeves", "Long"), Ref(project.Meta, "Sleeves", "Rolled"));
        Require(project.RelKeysInUse(rLong, MatB).Contains(PathNormalizer.RelKey("shared/mt_b.mtrl"))
                && NodeActions.StillUsedAfterRemoving(project, [rLong], MatB, "shared/mt_b.mtrl")
                && !NodeActions.StillUsedAfterRemoving(project, [rLong, rRolled], MatB, "shared/mt_b.mtrl"),
            "a file in two options is kept when one entry goes, and can be deleted when both do");

        var combining = new TestMod(root, "combining");
        var containers = new JArray(Enumerable.Range(0, 4).Select(_ => new JObject { ["Files"] = new JObject() }));
        combining.AddGroup(new JObject
        {
            ["Name"] = "Shape", ["Type"] = "Combining", ["Containers"] = containers,
            ["Options"] = new JArray(new JObject { ["Name"] = "Open" }, new JObject { ["Name"] = "Back" }),
        });
        combining.ImcGroup("Parts", 6000, "Body", 1, 2);
        combining.File(Model, Fx.Mdl(["/mt_c0201e6000_top_a.mtrl"]), (JObject)containers[1], rel: "shape/open.mdl")
                 .File(Model, Fx.Mdl(["/mt_c0201e6000_top_a.mtrl"]), (JObject)containers[3], rel: "shape/both.mdl");
        var (_, cGraph, cMeta) = combining.Open();
        var shape = FileSceneBuilder.ForGroup(cMeta.Groups.Single(g => g.Name == "Shape"), Source(cGraph, cMeta));
        Require(At(shape, Model).Select(card => card.Places.Single().Short).SequenceEqual(["Open", "Open + Back"]),
            "a combining group: its combinations are the places, under today's names");
        var parts = FileSceneBuilder.ForGroup(cMeta.Groups.Single(g => g.Name == "Parts"), Source(cGraph, cMeta));
        Require(parts.Cards.Count == 0 && parts.Note == "2 attribute option(s), no files", "an IMC group stays a note");
        Require(FileSceneBuilder.ForScope(ResourceGraph.OptionRootId(Ref(cMeta, "Shape", "(none)")), Source(cGraph, cMeta)) is { Cards.Count: 0, Note: not null },
            "a combination with no files says so");

        Placed(colour, "a pick-one group");
        Placed(sleeves, "a pick-any group");
        Placed(shape, "a combining group");
    }

    // ── Make unique ──────────────────────────────────────────────────────────

    /// <summary>
    /// Which option gets a copy of its own, view by view, and where the pick goes once the copy of a file
    /// from elsewhere is listed.
    /// </summary>
    private static void MakeUniqueNamesTheOption(string root)
    {
        var mod = TopMod(root, "unique");
        var vanilla = new FakeVanillaFiles().Add(Mask);
        var (_, graph, meta) = mod.Open(vanilla: vanilla);
        var source = Source(graph, meta);
        var long_ = Ref(meta, "Sleeves", "Long");
        var red = Ref(meta, "Colour", "Red");

        var sleeves = FileSceneBuilder.ForOption(long_, source);
        var shared = One(sleeves, MatB);
        Require(UniqueCopies.For(shared, sleeves) is { GamePath: MatB } own && own.Option == long_ && own.Source == NodeOf(shared).DiskPath && File.Exists(own.Source),
            "a file the option shares with another is copied for the option itself");
        Require(NodeRules.SameFileIn(shared, sleeves) == "Sleeves › Rolled", "and the other option is named");
        var used = One(sleeves, MatA);
        Require(UniqueCopies.For(used, sleeves) is { GamePath: MatA } copy && copy.Option == long_ && NodeOf(used).Option.IsDefault && copy.Source == NodeOf(used).DiskPath,
            "a file the option only uses is copied into the option that is looked at");
        Require(UniqueCopies.For(One(sleeves, Model), sleeves) == null && UniqueCopies.For(One(sleeves, Mask), sleeves) == null
                && UniqueCopies.For(One(sleeves, Gone), sleeves) == null && UniqueCopies.For(One(sleeves, Spec), sleeves) == null,
            "a file the option carries alone, a game file, a missing one and a file swap from elsewhere offer no copy");

        var group = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Sleeves"), source);
        Require(group.Cards.All(card => UniqueCopies.For(card, group) == null) && NodeRules.SameFileIn(One(group, MatB), group) == "Sleeves › Rolled",
            "a group's view offers no copy; its node names the other option");
        var whole = FileSceneBuilder.ForMod(source).Scene;
        Require(whole.Cards.All(card => UniqueCopies.For(card, whole) == null), "nor does the whole mod's view");
        var set = FileSceneBuilder.ForScope(graph.Roots.First(r => r.Id.StartsWith("set:")).Id, source)!;
        var listed = At(set, MatB);
        Require(listed.Count > 0 && listed.All(card => UniqueCopies.For(card, set) is { } each && each.Option == NodeOf(card).Option),
            $"an entry by kind copies for the option the file is listed in ({listed.Count})");

        // A copy of the default files' material for Red, with that material picked in Red's view.
        var scope = ResourceGraph.OptionRootId(red);
        var colour = FileSceneBuilder.ForOption(red, source);
        var theirs = One(colour, MatA);
        var from = Target.ForResource(scope, MatA, NodeOf(theirs).Option.Serialize());
        var to = Target.ForResource(scope, MatA, red.Serialize());
        Require(UniqueCopies.For(theirs, colour) is { } forRed && forRed.Option == red, "the fixture: Red only uses the default files' material");
        Require(UniqueCopies.Follow(from, from, to, graph, meta, copying: true) == CopyFollow.Wait, "while the copy is made the pick stays where it is");
        Require(UniqueCopies.Follow(from, from, to, graph, meta, copying: false) == CopyFollow.Drop, "a copy that left no entry is not waited for");
        Require(UniqueCopies.Follow(Target.ForRoot(scope), from, to, graph, meta, copying: true) == CopyFollow.Drop
                && UniqueCopies.Follow(null, from, to, graph, meta, copying: true) == CopyFollow.Drop,
            "something else picked meanwhile is left alone");

        Stray(mod, "Red/mt_a.mtrl", File.ReadAllBytes(NodeOf(theirs).DiskPath));
        meta.SetFile(red, MatA, "Red/mt_a.mtrl");
        Require(UniqueCopies.Follow(from, from, to, graph, meta, copying: false) == CopyFollow.Wait, "the entry is there before the graph lists the file: the pick waits");
        var after = ResourceGraphBuilder.Build(GraphInput.ForMod(mod.Folder, meta, [], [], null, 2), new ModFileFactsCache(), vanilla, CancellationToken.None);
        Require(UniqueCopies.Follow(from, from, to, after, meta, copying: false) == CopyFollow.Move, "once the graph lists the option's own copy, it is the file picked");
        var mine = FileSceneBuilder.ForOption(red, Source(after, meta));
        var card = One(mine, MatA);
        Require(card.Origin == NodeOrigin.Here && NodeOf(card).Option == red && !NodeRules.Shared(card, mine) && UniqueCopies.For(card, mine) == null
                && NodeRules.Mode(card, card.Sockets[0], mine) == NodeSocketMode.Drag,
            "the copy is the option's alone: it starts wires and offers no further copy");

        // The inspector's "Lives in" row.
        var picked = Source(graph, meta, Picks(meta, ("Sleeves", "Long")));
        NodePlace Place(OptionRef option) => FileSceneBuilder.Place(option, picked);
        static ResourceNode Made(OriginKind origin, OptionRef option = default)
            => new() { Id = "n", GamePath = MatA, Kind = ResourceKind.Material, Origin = origin, Option = option };
        int asked = 0;
        var outside = new[] { OriginKind.Vanilla, OriginKind.Shared, OriginKind.Missing }
            .Select(origin => NodeLives.Of(Made(origin), option => { asked++; return Place(option); })).ToList();
        Require(outside.Distinct().Count() == 3 && outside.All(text => text.Length > 0) && asked == 0,
            "a file the mod does not have says where it comes from, and names no option");
        var on = NodeLives.Of(Made(OriginKind.ModFile, long_), Place);
        var off = NodeLives.Of(Made(OriginKind.ModFile, Ref(meta, "Sleeves", "Rolled")), Place);
        var unknown = NodeLives.Of(Made(OriginKind.ModFile, long_), option => FileSceneBuilder.Place(option, source));
        Require(unknown == "Sleeves › Long" && on.StartsWith(unknown) && on.Length > unknown.Length && off.StartsWith("Sleeves › Rolled")
                && on[unknown.Length..] != off["Sleeves › Rolled".Length..],
            $"a file of the mod names its place, and whether the collection has it on when that is known ({on}; {off}; {unknown})");
        var swapped = NodeLives.Of(Made(OriginKind.Swap, long_), Place);
        Require(swapped.StartsWith(on) && swapped.Length > on.Length, "a file swap says so after its place");
    }

    // ── Entries by kind, and the whole mod ───────────────────────────────────

    private static void EntriesFollowTheTree(string root)
    {
        var (graph, meta) = Top(root, "entries");
        var source = Source(graph, meta);
        var ids = graph.Roots.Select(r => r.Id).ToList();
        Require(ids.Any(id => id.StartsWith("set:")) && ids.Contains("file:" + Sound) && ids.Any(id => id.StartsWith("dir:")) && ids.Contains("meta"),
            $"the fixture has a set, a file, a folder and the metadata ({string.Join(", ", ids)})");
        foreach (var entry in graph.Roots)
        {
            var scene = FileSceneBuilder.ForScope(entry.Id, source);
            Require(scene != null && scene.Key == entry.Id && scene.Tops.Count == entry.Nodes.Count
                    && entry.Nodes.All(node => scene.Tops.Any(id => scene.Find(id)?.Tag == node)),
                $"the entry {entry.Id} lists the tree's top files, in its order");
            Placed(scene!, entry.Id);
        }

        var set = FileSceneBuilder.ForScope(ids.First(id => id.StartsWith("set:")), source)!;
        Require(At(set, Model).Count == 2 && At(set, Model).All(card => card.Origin == NodeOrigin.Here && card.Places.Count == 1),
            "an entry's files are its own, each naming the option it is in");
        var swaps = FileSceneBuilder.ForScope("meta", source)!;
        Require(swaps.Cards.Single().Origin == NodeOrigin.Swap && swaps.Cards.Single().Places.Single().Short == "Rolled", "the metadata entry shows the file swaps");
        Require(FileSceneBuilder.ForScope("set:nothing", source) == null && FileSceneBuilder.ForScope(ResourceGraph.GroupRootId("no-such-group"), source) == null,
            "a scope that is gone has no scene");
        Require(FileSceneBuilder.ForScope(ResourceGraph.OptionRootId(Ref(meta, "Colour", "Red")), source)?.Kind == NodeSceneKind.Option
                && FileSceneBuilder.ForScope(ResourceGraph.GroupRootId(meta.Groups[0].Id), source)?.Kind == NodeSceneKind.Group,
            "an option's and a group's scope ids give their scenes");
    }

    private static void WholeModListsEveryFile(string root)
    {
        var (graph, meta) = Top(root, "whole-mod");
        var whole = FileSceneBuilder.ForMod(Source(graph, meta, Picks(meta, ("Sleeves", "Long"))));
        var scene = whole.Scene;
        var files = graph.Nodes.Values.Where(n => n.Origin == OriginKind.ModFile).Select(n => PathNormalizer.RelKey(n.RelPath)).Distinct().Count();
        Require(scene.Kind == NodeSceneKind.Files && scene.Key == FileSceneBuilder.FilesKey && scene.Cards.Count == files && whole.UnusedCount == 0
                && scene.Cards.All(card => card.UsedBy is { Count: > 0 } && card.Places.Count == 0),
            $"the whole mod has one node per file on disk, each naming the places using it ({scene.Cards.Count} of {files})");
        var shared = One(scene, MatB);
        Require(shared.UsedBy!.Select(place => place.Label).SequenceEqual(["Sleeves › Long", "Sleeves › Rolled"])
                && shared.UsedBy!.Select(place => place.On).SequenceEqual([true, false])
                && shared.UsedBy![0].Key == ResourceGraph.OptionRootId(Ref(meta, "Sleeves", "Long")),
            "a file two options share names both, each with its entry and whether it is on");
        Require(shared is { Title: "mt_b.mtrl" } && shared.Sub.StartsWith("shared/ · ") && shared.Sub.EndsWith("B"), $"a file says its folder and its size ({shared.Sub})");
        var a = One(scene, MatA);
        Require(a.Sockets.Single(s => s.Label == "Diffuse").To.Count == 3 && a.Sockets.Single(s => s.Label == "Mask / Multiply") is { To.Count: 0, Note: "game file" },
            "a slot leads to every file at its path, and says when the game has it");
        Require(One(scene, MatB).Sockets.Single(s => s.Label != "Normal") is { Note: "missing", NoteIsProblem: true }, "and when nothing has it");
        Require(scene.Cards.All(card => card.Sockets.All(socket => NodeRules.Mode(card, socket, scene) == NodeSocketMode.None) && !NodeRules.Editable(card, scene)),
            "the whole mod is only looked at: no socket starts a wire");

        var sound = One(scene, Sound);
        var soundMenu = NodeActions.For(sound, scene);
        Require(soundMenu.Select(item => item.Action).SequenceEqual([NodeAction.CopyGamePath, NodeAction.ShowInExplorer, NodeAction.Separator, NodeAction.GoTo])
                && soundMenu[^1].Place?.Label == "Default files",
            $"a file's menu: its game path, Explorer, and the way to the place using it ({Names(soundMenu.Select(item => item.Action))})");
        var sharedMenu = NodeActions.For(shared, scene);
        Require(sharedMenu.Where(item => item.Action == NodeAction.GoTo).Select(item => item.Place!.Short).SequenceEqual(["Long", "Rolled"])
                && sharedMenu[^1].Action == NodeAction.Fold
                && !sharedMenu.Any(item => item.Action is NodeAction.RemoveFromMod or NodeAction.ReplaceWithOwnFile or NodeAction.MakeUnique or NodeAction.CopyFile),
            "a file in two options goes to either, and nothing in the menu changes the mod");
        Placed(scene, "the whole mod");
    }

    /// <summary>Files in the folder that meta.json does not name: the ones the check calls unused, and no others.</summary>
    private static void WholeModListsUnusedFiles(string root)
    {
        var mod = TopMod(root, "unused");
        Stray(mod, "old/top_a_d_old.tex", Fx.Tex());
        Stray(mod, "notes/readme.txt", [1, 2, 3]);
        Stray(mod, "meta.json", "{}"u8.ToArray());             // Penumbra's own files
        Stray(mod, "group_001_sleeves.json", "{}"u8.ToArray());
        Stray(mod, "old/top.mdl.bak", [1]);                    // housekeeping
        Stray(mod, "old/desktop.ini", [1]);
        Stray(mod, "kept/original.tex", Fx.Tex());             // what a replacement made here goes back to
        mod.Kept = UnusedFiles.LedgerKeys([new LedgerFile { RelPath = "Long\\" + Model.Replace('/', '\\'), OriginalRelPath = "kept/original.tex" }]);
        var vanilla = new FakeVanillaFiles().Add(Mask);
        var (_, graph, meta) = mod.Open(vanilla: vanilla);

        Require(graph.Unused.Select(file => file.RelPath).OrderBy(rel => rel, StringComparer.Ordinal).SequenceEqual(["notes/readme.txt", "old/top_a_d_old.tex"])
                && graph.Unused.All(file => file.Size > 0),
            $"the graph lists the files nothing names, without Penumbra's own, housekeeping and kept ones ({string.Join(", ", graph.Unused.Select(file => file.RelPath))})");
        var report = ModCheck.Run(new CheckInput { Folder = mod.Folder, Meta = meta, Game = vanilla, LedgerRelKeys = mod.Kept! }, null, default);
        var checkSays = report.Findings.Where(finding => finding.Code == "L005").Select(finding => finding.Key["L005:".Length..]).OrderBy(rel => rel, StringComparer.Ordinal).ToList();
        Require(checkSays.SequenceEqual(graph.Unused.Select(file => file.RelPath).OrderBy(rel => rel, StringComparer.Ordinal)),
            $"the check calls the same files unused ({string.Join(", ", checkSays)})");

        var whole = FileSceneBuilder.ForMod(Source(graph, meta));
        var scene = whole.Scene;
        var unused = scene.Cards.Where(card => card.UsedBy is { Count: 0 }).ToList();
        var used = scene.Cards.Where(card => card.UsedBy is { Count: > 0 }).ToList();
        Require(unused.Count == 2 && whole.UnusedCount == 2 && used.Count + unused.Count == scene.Cards.Count && unused.All(card => scene.Tops.Contains(card.Id)),
            "each is a node of its own that nothing leads to");
        var old = unused.Single(card => card.Title == "top_a_d_old.tex");
        Require(old is { Kind: NodeKind.Texture, Column: 2, Marked: false, Tag: UnusedFile { RelPath: "old/top_a_d_old.tex" } } && old.Sub.StartsWith("old/ · ")
                && old.Sockets.Count == 0 && whole.EntriesOf(old.Id).Count == 0,
            $"an unused texture sits with the textures and says its folder and size ({old.Sub})");
        Require(unused.Single(card => card.Title == "readme.txt") is { Kind: NodeKind.Other, Column: 0 }, "a file of no known kind sits in the first column");

        var arranged = NodeLayout.Arrange(scene, new NodeViewState(), M);
        float band = unused.Max(card => arranged.Boxes[card.Id].Bottom);
        Require(unused.All(card => arranged.Shows(card.Id)) && used.Where(card => arranged.Shows(card.Id)).All(card => arranged.Boxes[card.Id].Y >= band),
            "the unused files come first, every file in use below them");
        Require(NodeActions.For(old, scene).Select(item => item.Action).SequenceEqual([NodeAction.ShowInExplorer, NodeAction.Separator, NodeAction.RemoveFromMod]),
            $"an unused file's menu shows it in Explorer and removes it ({Names(NodeActions.For(old, scene).Select(item => item.Action))})");
        Require(used.All(card => !NodeActions.For(card, scene).Any(item => item.Action == NodeAction.RemoveFromMod)), "a file in use is not removed from the whole mod's view");
        Require(NodeChips.For(old, scene).All(chip => chip.Tone == NodeChipTone.Text), "and it has no chips besides its folder and size");
        Placed(scene, "the whole mod with unused files");

        // Remove from mod is the check's own fix for the file, applied through the check's writer.
        var checkFix = report.Find("delete:old/top_a_d_old.tex");
        var own = ModCheck.UnusedFileReport(mod.Folder, (UnusedFile)old.Tag!);
        var fix = own.Repairs.Single();
        Require(checkFix != null && fix with { Preselected = checkFix.Preselected, Cluster = checkFix.Cluster, Deletions = checkFix.Deletions } == checkFix
                && fix.Deletions.SequenceEqual(checkFix.Deletions) && own.Fingerprint == report.Fingerprint,
            "the node's fix is the check's fix for that file, against meta.json as it is");

        // Applied in a mod whose meta.json is on disk, as an open mod's is.
        var removing = TopMod(root, "unused-remove");
        Stray(removing, "old/top_a_d_old.tex", Fx.Tex());
        Stray(removing, "notes/readme.txt", [1, 2, 3]);
        var (_, rGraph, rMeta) = removing.Open(vanilla: vanilla);
        rMeta.Save(removing.Folder, backupFirst: false);
        var stray = rGraph.Unused.Single(file => file.RelPath == "old/top_a_d_old.tex");
        var single = ModCheck.UnusedFileReport(removing.Folder, stray);
        var config = Path.Combine(root, "unused-backups", "config");
        var cache = Path.Combine(root, "unused-backups", "cache");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        var store = new InstantEdit.Studio.Services.Backups.ModBackupStore(config);
        store.Load();
        var selection = new RepairSelection(single);
        selection.Set(single.Repairs[0].Id, true);
        var applied = RepairApplier.ApplyAsync(ModProject.Load(removing.Folder), single, selection, store, cache, new FakeReloader(),
            new InstantEdit.Studio.StudioSettings(), CancellationToken.None).GetAwaiter().GetResult();
        var after = ResourceGraphBuilder.Build(GraphInput.ForMod(removing.Folder, rMeta, [], [], null, 2), new ModFileFactsCache(), vanilla, CancellationToken.None);
        Require(applied.Ok && !File.Exists(Path.Combine(removing.Folder, "old", "top_a_d_old.tex")) && store.For(removing.Folder).Count == 1
                && after.Unused.Select(file => file.RelPath).SequenceEqual(["notes/readme.txt"]),
            $"applying it deletes the file with a backup, and the list follows ({applied.Message})");

        var none = ResourceGraphBuilder.Build(new GraphInput { Folder = mod.Folder, Files = meta.AllFiles().ToList(), Swaps = meta.AllSwaps().ToList() },
            new ModFileFactsCache(), vanilla, CancellationToken.None);
        Require(none.Unused.Count == 0, "a graph built without what meta.json names lists no unused files");
    }

    /// <summary>What is picked on the left marks its files in the whole mod.</summary>
    private static void PickMarksItsFiles(string root)
    {
        var (graph, meta) = Top(root, "marks");
        var source = Source(graph, meta);
        var def = OptionRef.Default;
        var long_ = Ref(meta, "Sleeves", "Long");
        var rolled = Ref(meta, "Sleeves", "Rolled");
        var black = Ref(meta, "Colour", "Black");
        var red = Ref(meta, "Colour", "Red");
        string Id(FilesScene files, string path, OptionRef option)
        {
            var id = files.Find(path, option);
            Require(id != null, $"the whole mod has a node for {Path.GetFileName(path)} in {meta.OptionLabel(option)}");
            return id!;
        }
        static HashSet<string> Marked(FilesScene files) => files.Scene.Cards.Where(card => card.Marked).Select(card => card.Id).ToHashSet();
        static List<string> Order(FilesScene files) => NodeLayout.Arrange(files.Scene, new NodeViewState(), M).Order;

        var none = FileSceneBuilder.ForMod(source);
        Require(Marked(none).Count == 0 && !none.Scene.HasMarks && none.Scene.MarkedPlaces.Count == 0, "with nothing picked nothing is marked");
        Require(none.Find(MatB, long_) == none.Find(MatB, rolled) && none.Find(Model, long_) != none.Find(Model, rolled) && none.Find(MatB.ToUpperInvariant(), long_) != null,
            "one file in two options is one node, found by either; two files at one path are two");
        Require(none.EntriesOf(none.Find(MatB, long_)).Select(entry => entry.Option).SequenceEqual([long_, rolled]) && none.EntriesOf(null).Count == 0
                && none.EntriesOf("file|nothing").Count == 0,
            "a node knows every entry that names its file");
        Require(none.Find(Mask, def) == null && none.Find(Spec, rolled) == null && none.Find(MatA, long_) == null && none.Find(null, def) == null,
            "a game file, a file swap and a file a place only uses have no node there");

        var option = FileSceneBuilder.ForMod(source, FilePick.ForScope(ResourceGraph.OptionRootId(long_), source));
        Require(Marked(option).SetEquals([Id(option, Model, long_), Id(option, MatB, long_)]), "an option marks the files it carries, one it shares too");
        Require(option.Scene.LeadingMarks && option.Scene.MarkedPlaces.SetEquals([ResourceGraph.OptionRootId(long_)]), "its marks lead, and its rows are the ones lit");
        var top = Order(option)[0];
        Require(top == Id(option, Model, long_), "the chain with its files comes first");

        var colour = meta.Groups.Single(g => g.Name == "Colour");
        var group = FileSceneBuilder.ForMod(source, FilePick.ForScope(ResourceGraph.GroupRootId(colour.Id), source));
        Require(Marked(group).SetEquals([Id(group, Diffuse, black), Id(group, Diffuse, red)]) && group.Scene.MarkedPlaces.Count == 2 && group.Scene.LeadingMarks,
            "a group marks the files of all its options");

        var defaults = FileSceneBuilder.ForMod(source, FilePick.ForScope(ResourceGraph.OptionRootId(def), source));
        Require(Marked(defaults).SetEquals(new[] { MatA, Normal, Diffuse, Sound, Loose }.Select(path => Id(defaults, path, def))),
            "the default files mark their own");
        Require(defaults.Scene.HasMarks && !defaults.Scene.LeadingMarks && Order(defaults).SequenceEqual(Order(none)),
            "but only highlight them: most of a mod is in them, so nothing moves");

        var entry = FileSceneBuilder.ForMod(source, FilePick.ForScope("file:" + Sound, source));
        Require(Marked(entry).SetEquals([Id(entry, Sound, def)]) && entry.Scene.LeadingMarks && entry.Scene.MarkedPlaces.Count == 0,
            "an entry by kind marks the files it lists, and lights no place's rows");
        var setId = graph.Roots.First(r => r.Id.StartsWith("set:")).Id;
        var set = FileSceneBuilder.ForMod(source, FilePick.ForScope(setId, source));
        Require(new[] { Id(set, Model, long_), Id(set, Model, rolled), Id(set, MatA, def), Id(set, MatB, long_), Id(set, Normal, def) }.All(Marked(set).Contains)
                && !Marked(set).Contains(Id(set, Sound, def)) && !Marked(set).Contains(Id(set, Loose, def)),
            "a set's entry marks every file under it, and no other entry's");
        var inside = FileSceneBuilder.ForMod(source, FilePick.ForScope(setId, source));
        Require(Marked(inside).SetEquals(Marked(set)), "the same pick marks the same files");

        var item = FileSceneBuilder.ForMod(source, FilePick.ForFiles("item:1", [(long_, Model), (def, MatA.ToUpperInvariant())]));
        Require(Marked(item).SetEquals([Id(item, Model, long_), Id(item, MatA, def)]) && item.Scene.LeadingMarks && item.Scene.MarkedPlaces.Count == 0,
            "an item marks its own files by option and game path, not the other files of its set");
        var roots = FileSceneBuilder.ForMod(source, FilePick.ForRoots("item:2", ["file:" + Sound, "set:nothing"], graph));
        Require(Marked(roots).SetEquals([Id(roots, Sound, def)]), "an item without a file list marks what its entries list");

        Require(FilePick.ForScope("set:nothing", source).IsEmpty && FilePick.ForScope(null, source).IsEmpty && FilePick.None.IsEmpty
                && FilePick.ForScope(ResourceGraph.GroupRootId("no-such-group"), source).IsEmpty
                && !FileSceneBuilder.ForMod(source, FilePick.ForScope("set:nothing", source)).Scene.HasMarks,
            "a pick that is gone marks nothing");
        var keys = new[]
        {
            FilePick.None.Key, FilePick.ForScope(ResourceGraph.OptionRootId(long_), source).Key, FilePick.ForScope(ResourceGraph.OptionRootId(rolled), source).Key,
            FilePick.ForScope(setId, source).Key, FilePick.ForFiles("item:1", []).Key, FilePick.ForRoots("item:2", [], graph).Key,
        };
        Require(keys.Distinct().Count() == keys.Length, "picks are told apart by their key");
        Require(new[] { none, option, group, defaults, entry, item }.All(files => files.Scene.Key == FileSceneBuilder.FilesKey),
            "whatever is picked, folds are kept under one key");
        Placed(option.Scene, "the whole mod with an option picked");
        Placed(group.Scene, "the whole mod with a group picked");
    }

    private static void LargeModUnfoldsThePick(string root)
    {
        var mod = new TestMod(root, "large-files");
        var alt = mod.Group("Alt", "Multi", "Dark");
        string Normal7 = string.Empty, Model7 = string.Empty;
        for (int i = 0; i < 12; i++)
        {
            var set = $"chara/equipment/e61{i:D2}/";
            var model = $"{set}model/c0201e61{i:D2}_top.mdl";
            var normal = $"{set}texture/v01_c0201e61{i:D2}_top_n.tex";
            mod.File(model, Fx.Mdl([$"/mt_c0201e61{i:D2}_top_a.mtrl"]))
               .File($"{set}material/v0001/mt_c0201e61{i:D2}_top_a.mtrl", Fx.Mtrl([normal, $"{set}texture/v01_c0201e61{i:D2}_top_m.tex", $"{set}texture/v01_c0201e61{i:D2}_top_d.tex"]))
               .File(normal, Fx.Tex())
               .File($"{set}texture/v01_c0201e61{i:D2}_top_m.tex", Fx.Tex())
               .File($"{set}texture/v01_c0201e61{i:D2}_top_d.tex", Fx.Tex());
            if (i == 7)
                (Normal7, Model7) = (normal, model);
        }
        mod.File(Normal7, Fx.Tex(8, 8), TestMod.Option(alt, 0));
        Stray(mod, "old/unused.tex", Fx.Tex());
        var (_, graph, meta) = mod.Open();
        var source = Source(graph, meta);
        var dark = Ref(meta, "Alt", "Dark");

        var plain = FileSceneBuilder.ForMod(source).Scene;
        var chains = plain.Tops.Select(plain.Find).OfType<NodeCard>().Where(card => card.Targets.Any()).ToList();
        Require(plain.Cards.Count > FileSceneBuilder.FoldAbove && chains.Count == 12 && !chains[0].FoldedByDefault && chains.Skip(1).All(card => card.FoldedByDefault)
                && plain.Cards.Where(card => !chains.Contains(card)).All(card => !card.FoldedByDefault),
            $"a large mod: every chain after the first starts folded ({plain.Cards.Count} files, {chains.Count} chains)");
        var folded = NodeLayout.Arrange(plain, new NodeViewState(), M);
        Require(folded.Folded.Count == 11 && folded.Order.Count == 1 + 5 + 11, $"so the unused file, the first chain and the other models are drawn ({folded.Order.Count})");

        var picked = FileSceneBuilder.ForMod(source, FilePick.ForScope(ResourceGraph.OptionRootId(dark), source));
        var arranged = NodeLayout.Arrange(picked.Scene, new NodeViewState(), M);
        var own = picked.Find(Normal7, dark)!;
        var model7 = picked.Find(Model7, OptionRef.Default)!;
        var unused = picked.Scene.Cards.Single(card => card.UsedBy is { Count: 0 }).Id;
        Require(picked.Scene.Find(own) is { Marked: true } && picked.Scene.Cards.Count(card => card.Marked) == 1 && arranged.Shows(own) && !arranged.Folded.Contains(model7)
                && arranged.Folded.Count == 10,
            "the chain holding the pick's file is unfolded, the others stay as they were");
        var tops = picked.Scene.Tops.Where(id => id != unused && id != model7).ToList();
        Require(arranged.Boxes[unused].Y < arranged.Boxes[model7].Y && tops.All(id => arranged.Boxes[id].Y > arranged.Boxes[model7].Y),
            "unused files first, then the pick's chain, then the rest");
        Placed(picked.Scene, "a large mod with a pick");
    }

    // ── Rewired, menus, chips, folds ─────────────────────────────────────────

    private static void RewiredModelSaysSo(string root)
    {
        var mod = new TestMod(root, "rewired");
        var sleeves = mod.Group("Sleeves", "Multi", "Long");
        mod.File(Model, Fx.Mdl(["/mt_c0201e6000_top_a.mtrl", "/mt_c0201e6000_top_b.mtrl"]), TestMod.Option(sleeves, 0))
           .File(MatA, Fx.Mtrl([Normal]))
           .File(MatB, Fx.Mtrl([Normal]));
        var long_ = OptionRef.Parse("#0/#0");
        mod.Replacements.Add(new ResourceReplacement
        {
            GamePath = Model, Option = long_.Serialize(), MaterialNames = ["/mt_c0201e6000_top_b.mtrl", "/mt_c0201e6000_top_b.mtrl"], MaterialNamesPerMesh = true,
        });
        var (_, graph, meta) = mod.Open();
        var scene = FileSceneBuilder.ForOption(Ref(meta, "Sleeves", "Long"), Source(graph, meta));
        var model = One(scene, Model);
        Require(model.Rewired && model.Sockets.Where(s => !s.Placeholder).Select(s => s.Label).SequenceEqual(["1 top_b"]),
            $"a model whose materials are reassigned here says so, and its sockets are what it loads ({string.Join(", ", model.Sockets.Select(s => s.Label))})");
        Require(NodeChips.For(model, scene).Any(chip => chip.Text == "materials reassigned"), "its chip says so");
        var menu = NodeActions.For(model, scene).Select(i => i.Action).ToList();
        Require(menu.Contains(NodeAction.ResetMeshMaterials) && !menu.Contains(NodeAction.RevertToModFile), "its menu resets the mesh materials");
        Require(model.Sockets[0].To.SequenceEqual([One(scene, MatB).Id]) && At(scene, MatA).Count == 0, "its wire goes to the material it loads now");
        Placed(scene, "a rewired model");
    }

    /// <summary>
    /// A wire dragged in an option's view (<see cref="FileWires"/>): which sockets start one, what a drop
    /// writes, where a drop is refused, and the option read again with what the session then records
    /// (per-mesh names for a model, a material edited here with the slot kept at the texture dropped on).
    /// </summary>
    private static void WiresFollowTheFiles(string root)
    {
        const string A = "/mt_c0201e6000_top_a.mtrl", B = "/mt_c0201e6000_top_b.mtrl", C = "/mt_c0201e6000_top_c.mtrl";
        const string MatC   = Set + "material/v0001/mt_c0201e6000_top_c.mtrl";
        const string MatA2  = Set + "material/v0002/mt_c0201e6000_top_a.mtrl";
        const string Other  = Set + "material/v0001/mt_c0201e6001_top_a.mtrl";   // named for another set than the folder it is in
        const string ByPath = Set + "model/c0101e6000_top.mdl";
        const string Detail = Set + "texture/v01_c0201e6000_top_detail.tex";    // no sampler and no ending that says its role

        var mod = new TestMod(root, "wires");
        static Fx.Mesh On(int slot) => new(slot, new Fx.Submesh());
        mod.File(Model, Fx.Mdl([A, B], meshes: [On(0), On(0), On(1)]))
           .File(ByPath, Fx.Mdl([MatB]))
           .File(MatA, Fx.Mtrl([Normal, Mask, Diffuse, Detail],
                samplers: [new(Fx.SamplerNormal, 0), new(Fx.SamplerMask, 1), new(Fx.SamplerDiffuse, 2), new(0x12345678, 3)]))
           .File(MatB, Fx.Mtrl([Normal]))
           .File(MatC, Fx.Mtrl([Normal]))
           .File(MatA2, Fx.Mtrl([Normal]))
           .File(Other, Fx.Mtrl([Normal]))
           .File(Normal, Fx.Tex())
           .File(Diffuse, Fx.Tex())
           .File(Detail, Fx.Tex())
           .File(Loose, Fx.Tex());
        var vanilla = new FakeVanillaFiles().Add(Mask);
        NodeScene Read()
        {
            var (_, graph, meta) = mod.Open(vanilla: vanilla);
            return FileSceneBuilder.ForOption(OptionRef.Default, Source(graph, meta));
        }
        static bool Fits(NodeCard from, int socket, NodeCard to)
            => NodeRules.CanDrop(from, from.Sockets[socket], to) && FileWires.CanWire(from, from.Sockets[socket], to);

        // ── Which sockets start a wire ──
        var scene = Read();
        var model = One(scene, Model);
        var (a, b, c) = (One(scene, MatA), One(scene, MatB), One(scene, MatC));
        Require(model.Sockets.Take(2).Select(s => s.Slot).SequenceEqual([A, B]) && model.Sockets.Take(2).All(s => s.Takes == NodeKind.Material)
                && model.Sockets[0].To.ToHashSet().SetEquals([a.Id, One(scene, MatA2).Id]),
            $"a model's socket carries the name its meshes load, and points at every file of that name ({string.Join(", ", model.Sockets[0].To)})");
        Require(a.Sockets.Take(3).Select(s => s.Slot).SequenceEqual(["Normal", "Mask / Multiply", "Diffuse"]) && a.Sockets.Take(3).All(s => s.Takes == NodeKind.Texture),
            $"a material's socket carries its slot's role ({string.Join(", ", a.Sockets.Select(s => s.Slot))})");
        Require(a.Sockets.Count == 4 && a.Sockets[3] is { Slot: "", Takes: NodeKind.Texture, Blocked.Length: > 0 } && NodeRules.Mode(a, a.Sockets[3], scene) == NodeSocketMode.Locked
                && NodeRules.LockedHint(a, a.Sockets[3], scene) == a.Sockets[3].Blocked && NodeRules.Popup(a, scene, a.Sockets[3]) is { MakeUnique: false, GoTo.Count: 0, Replace: false }
                && NodeRules.Mode(a, a.Sockets[2], scene) == NodeSocketMode.Drag,
            "a texture whose role is not known starts no wire, and its dot says why: a material edited here would have no slot for it");

        // ── A model's socket dropped on a material ──
        var toC = FileWires.ForMaterial(model, model.Sockets[0], c);
        Require(toC != null && toC.Model == NodeOf(model) && toC.Meshes.SequenceEqual([(0, C), (1, C)]) && Fits(model, 0, c),
            "a model's socket moves every mesh that loads its material, each to the name that loads the other one");
        Require(FileWires.ForMaterial(model, model.Sockets[1], c) is { } lone && lone.Meshes.SequenceEqual([(2, C)]), "the meshes of another material stay");
        Require(!Fits(model, 0, a) && FileWires.ForMaterial(model, model.Sockets[0], a) == null && FileWires.ForMaterial(model, model.Sockets[2], c) == null,
            "a drop on the material it loads already, or from the add row, changes nothing");
        Require(FileWires.ForMaterial(model, model.Sockets[1], One(scene, MatA2)) is { } variant && variant.Meshes.SequenceEqual([(2, A)]),
            "a file of that name in another variant's folder is loaded by the same name");
        var other = One(scene, Other);
        Require(!Fits(model, 0, other) && FileWires.ForMaterial(model, model.Sockets[0], other) == null,
            "a material the game would look up in another set takes no wire from a model that names its materials by file name");
        var byPath = One(scene, ByPath);
        Require(byPath.Sockets[0].Slot == MatB && FileWires.ForMaterial(byPath, byPath.Sockets[0], other) is { } full && full.Meshes.SequenceEqual([(0, Other)]),
            "a model that names its material by path is given the path of the one dropped on");
        var gone = new NodeCard
        {
            Id = "missing|" + MatC, Kind = NodeKind.Material, Column = 1, Title = "gone", Origin = NodeOrigin.Missing,
            Tag = new ResourceNode { Id = "missing|" + MatC, GamePath = MatC, Kind = ResourceKind.Material, Origin = OriginKind.Missing },
        };
        Require(!Fits(model, 0, gone) && FileWires.ForMaterial(model, model.Sockets[0], One(scene, Loose)) == null && FileWires.ForTexture(model, model.Sockets[0], c) == null,
            "a missing material and a file that is no material take no model wire");

        // ── A material's socket dropped on a texture ──
        var loose = One(scene, Loose);
        Require(FileWires.ForTexture(a, a.Sockets[2], loose) is { Type: TextureType.Diffuse, Path: Loose } read && read.Material == NodeOf(a) && Fits(a, 2, loose),
            "a material's socket makes the slot of its role read the texture dropped on");
        Require(FileWires.ForTexture(a, a.Sockets[0], One(scene, Mask)) is { Type: TextureType.Normal, Path: Mask }, "a game texture can be read too");
        Require(!Fits(a, 2, One(scene, Diffuse)) && FileWires.ForTexture(a, a.Sockets[2], One(scene, Diffuse)) == null
                && FileWires.ForTexture(a, a.Sockets[3], loose) == null && FileWires.ForTexture(a, a.Sockets[0], c) == null,
            "the texture it reads already, a slot without a role and a file that is no texture change nothing");

        // ── Read again with what the session records ──
        static ResourceReplacement Reassigned(FileWires.MaterialWire wire)
        {
            var names = new List<string>();
            foreach (var (mesh, reference) in wire.Meshes)
            {
                while (names.Count <= mesh)
                    names.Add(string.Empty);
                names[mesh] = reference;
            }
            return new ResourceReplacement { GamePath = wire.Model.GamePath, MaterialNames = names, MaterialNamesPerMesh = true };
        }
        mod.Replacements.Add(Reassigned(toC!));
        var rewired = Read();
        var after = One(rewired, Model);
        Require(after.Rewired && after.Sockets.Where(s => !s.Placeholder).Select(s => s.Slot).SequenceEqual([C, B])
                && after.Sockets[0].To.SequenceEqual([One(rewired, MatC).Id]) && after.Sockets[1].To.SequenceEqual([One(rewired, MatB).Id]),
            $"read again, the socket points at the material dropped on ({string.Join("; ", after.Sockets.Select(s => $"{s.Slot} > {string.Join(", ", s.To)}"))})");
        Require(Menu(after, rewired).Contains(NodeAction.ResetMeshMaterials), "and the model's menu takes the wire back");
        Require(FileWires.ForMaterial(after, after.Sockets[0], One(rewired, MatA)) is { } back && back.Meshes.SequenceEqual([(0, A), (1, A)]),
            "a wire back to the file's own material is a wire like any other");

        static TextureSlot Kept(TextureType type, string path) => new() { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), SharedGamePath = path };
        var edited = new MaterialSetup { Name = "mt_c0201e6000_top_a", Textures = { Kept(TextureType.Normal, Normal), Kept(TextureType.Mask, Mask), Kept(TextureType.Diffuse, Loose) } };
        mod.Replacements.Clear();
        mod.Replacements.Add(new ResourceReplacement { GamePath = MatA, CloneModMaterial = true, Authored = edited });
        var kept = Read();
        var made = One(kept, MatA);
        Require(made.Rewired && made.Sockets.Select(s => s.Slot).SequenceEqual(["Normal", "Mask / Multiply", "Diffuse"])
                && made.Sockets[2].To.SequenceEqual([One(kept, Loose).Id]) && made.Sockets[0].To.SequenceEqual([One(kept, Normal).Id]),
            $"read again, the slot of a material edited here points at the texture dropped on ({string.Join("; ", made.Sockets.Select(s => $"{s.Slot} > {string.Join(", ", s.To)}"))})");
        Require(Menu(made, kept).Contains(NodeAction.RevertToModFile), "and the material's menu takes the wire back");
        Require(FileWires.ForTexture(made, made.Sockets[2], One(kept, Diffuse)) is { Type: TextureType.Diffuse, Path: Diffuse }
                && FileWires.ForTexture(made, made.Sockets[2], One(kept, Loose)) == null,
            "a material edited here is wired on by its slot's own path");

        edited.Textures[1].SharedGamePath = Loose;
        var twice = One(Read(), MatA);
        Require(twice.Sockets.Select(s => s.Slot).SequenceEqual(["Normal", "Mask / Multiply", "Diffuse"]) && twice.Sockets[1].To.SequenceEqual(twice.Sockets[2].To)
                && twice.Sockets[1].To.Count == 1,
            $"two slots reading one texture are two sockets on it ({string.Join(", ", twice.Sockets.Select(s => s.Slot))})");

        // ── Where no wire starts or lands ──
        mod.Replacements.Clear();
        mod.Replacements.Add(new ResourceReplacement { GamePath = MatB, SourcePath = Path.Combine(root, "mine.mtrl") });
        mod.Replacements.Add(new ResourceReplacement { GamePath = Model, Generated = new GeneratedFile { Kind = GeneratedKind.Model, WrittenNames = [A, B] } });
        var pending = Read();
        var waiting = One(pending, MatB);
        Require(FileWires.ForTexture(waiting, waiting.Sockets[0], One(pending, Loose)) == null,
            "a material with a file of the user's own waiting to take its place takes no texture wire");
        var built = One(pending, Model);
        Require(built.Sockets.Where(s => !s.Placeholder).All(s => s is { Takes: NodeKind.Material, Slot: "", Blocked.Length: > 0 } && NodeRules.Mode(built, s, pending) == NodeSocketMode.Locked
                    && FileWires.ForMaterial(built, s, One(pending, MatC)) == null),
            "a model the item's set-up makes starts no wire, and its dots say its links are set there");

        // ── Why a drop is refused ──
        var looseHere = One(pending, Loose);
        Require(FileWires.WhyNot(model, model.Sockets[0], c) == null && FileWires.WhyNot(a, a.Sockets[2], loose) == null && FileWires.WhyNot(model, model.Sockets[0], model) == null
                && FileWires.WhyNot(model, model.Sockets[0], loose) == null && FileWires.WhyNot(model, model.Sockets[0], a) == null && FileWires.WhyNot(model, model.Sockets[0], gone) == null,
            "a drop that works, the node itself, a node of another kind and one the canvas refuses itself give no reason here");
        var reasons = new[]
        {
            FileWires.WhyNot(model, model.Sockets[0], other), FileWires.WhyNot(a, a.Sockets[3], loose),
            FileWires.WhyNot(waiting, waiting.Sockets[0], looseHere), FileWires.WhyNot(built, built.Sockets[0], One(pending, MatC)),
        };
        Require(reasons.All(reason => reason is { Length: > 0 } && !reason.Contains("...") && !reason.Contains('…')) && reasons.Distinct().Count() == reasons.Length,
            $"each refused drop says why, in its own words ({string.Join(" | ", reasons)})");
        foreach (var (each, what) in new[] { (scene, "the default files"), (rewired, "a rewired model"), (kept, "an edited material"), (pending, "files waiting") })
            WhyNotAgrees(each, what);
        Placed(rewired, "a model wired to another material");
        Placed(kept, "a material wired to another texture");
    }

    /// <summary>Every drop the canvas offers in a scene: refused with a reason exactly where no wire is made.</summary>
    private static void WhyNotAgrees(NodeScene scene, string what)
    {
        int pairs = 0;
        var wrong = new List<string>();
        foreach (var card in scene.Cards)
            foreach (var socket in card.Sockets.Where(socket => NodeRules.Mode(card, socket, scene) == NodeSocketMode.Drag))
                foreach (var target in scene.Cards.Where(target => NodeRules.CanDrop(card, socket, target)))
                {
                    pairs++;
                    if (FileWires.CanWire(card, socket, target) != (FileWires.WhyNot(card, socket, target) == null))
                        wrong.Add($"{card.Title} {socket.Label} > {target.Title}");
                }
        Require(pairs > 0 && wrong.Count == 0, $"{what}: a drop is refused with a reason exactly where it makes no wire ({pairs} drops; {string.Join(", ", wrong)})");
    }

    /// <summary>
    /// The links no file names: a gear model's effect, read from its item's IMC rows as each place gives
    /// them, and the manipulations a place has for the model's item. Then an Effect socket dropped on an
    /// effect file, saved as the effect window saves it, and the mod read again.
    /// </summary>
    private static void EffectsAndMetadata(string root)
    {
        const string Second  = Set + "model/c0101e6000_top.mdl";
        const string Shoes   = Set + "model/c0201e6000_sho.mdl";
        const string Glowing = "chara/equipment/e6002/model/c0201e6002_top.mdl";
        const string Hat     = "chara/equipment/e6003/model/c0201e6003_met.mdl";
        const string Sword   = "chara/weapon/w0201/obj/body/b0001/model/w0201b0001.mdl";
        const string LooseFx = "vfx/test/eff/glow.avfx";
        var body = new ItemEffectTarget(6000, ItemEffectSlot.Body);
        var head = new ItemEffectTarget(6003, ItemEffectSlot.Head);
        var bodyFx = body.EffectPath(1);

        static JObject Imc(ItemEffectTarget item, byte variant, byte vfx)
            => JObject.Parse(ImcManipulation.Gear(item.Set, variant, item.IsAccessory, item.EquipSlot, 1, 0, 0x3FF, 0, vfx, 0).Json());
        static JObject Eqp(int set, string slot) => new() { ["Type"] = "Eqp", ["Manipulation"] = new JObject { ["SetId"] = set, ["Slot"] = slot, ["Entry"] = 0 } };

        // A top in two races, shoes an IMC group sets, a top whose effect only the game has, a hat, a sword
        // and an effect file nothing loads in the default files; Glow › On carries only the top's effect
        // and the IMC rows that name it.
        var mod = new TestMod(root, "extras");
        var glow = mod.Group("Glow", "Single", "On", "Soft");
        mod.ImcGroup("Parts", 6000, "Feet", 1, 2);
        mod.File(Model, Fx.Mdl(["/mt_c0201e6000_top_a.mtrl"]))
           .File(Second, Fx.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
           .File(Shoes, Fx.Mdl(["/mt_c0201e6000_sho_a.mtrl"]))
           .File(Glowing, Fx.Mdl(["/mt_c0201e6002_top_a.mtrl"]))
           .File(Hat, Fx.Mdl(["/mt_c0201e6003_met_a.mtrl"]))
           .File(Sword, Fx.Mdl(["/mt_w0201b0001_a.mtrl"]))
           .File(LooseFx, [1, 2, 3, 4])
           .File(bodyFx, [5, 6, 7, 8], TestMod.Option(glow, 0));
        mod.Defaults["Manipulations"] = new JArray(
            MetaManipulations.Eqdp(201, 6000, EquipSlot.Body, 3), MetaManipulations.Eqdp(101, 6000, EquipSlot.Body, 3), Eqp(6000, "Body"), Eqp(6005, "Legs"),
            new JObject { ["Type"] = "Rsp", ["Manipulation"] = new JObject { ["SubRace"] = "Midlander", ["Attribute"] = "MaleMinSize", ["Entry"] = 1.0 } });
        TestMod.Option(glow, 0)["Manipulations"] = new JArray(Imc(body, 0, 1), Imc(body, 1, 1));

        var plain = ItemEffectScenarios.Imc(ItemEffectScenarios.Row((1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0)),
            ItemEffectScenarios.Row((1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0)));
        var games = ItemEffectScenarios.Imc(ItemEffectScenarios.Row((1, 0, 0), (1, 3, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0)));
        byte[] GameImc(ItemEffectTarget item) => item.Set == 6002 ? games : plain;
        FileSceneSource Extras(ResourceGraph read, PenumbraModMeta from) => Source(read, from) with { Imc = (_, item) => GameImc(item) };
        static NodeSocket? Row(NodeCard card, string label) => card.Sockets.SingleOrDefault(socket => socket.Label == label);
        static FileMeta RowsOf(NodeCard card) => (FileMeta)card.Tag!;
        static List<NodeCard> Metas(NodeScene scene) => scene.Cards.Where(card => card.Kind == NodeKind.Metadata).ToList();

        var (_, graph, meta) = mod.Open();
        var source = Extras(graph, meta);
        var on = Ref(meta, "Glow", "On");
        Require(FileSceneBuilder.ForOption(OptionRef.Default, Source(graph, meta)).Cards.All(card => Row(card, "Effect") == null),
            "without the IMC files no effect is read");

        // ── The default files: sockets ──
        var defaults = FileSceneBuilder.ForOption(OptionRef.Default, source);
        var top = One(defaults, Model);
        Require(top.Sockets.Select(s => s.Label).SequenceEqual(["1 top_a", "+ New material", "Effect", "Metadata"]),
            $"a gear model has an Effect and a Metadata row after its materials ({string.Join(", ", top.Sockets.Select(s => s.Label))})");
        var none = Row(top, "Effect")!;
        Require(none is { Takes: NodeKind.Effect, To.Count: 0, NoteIsProblem: false } && none.Note.Length > 0, "an item without an effect says so on its row");
        var sword = One(defaults, Sword);
        Require(Row(sword, "Effect") == null && Row(sword, "Metadata") == null, "a weapon has no Effect row, and a model without rows no Metadata row");
        Require(Row(One(defaults, Glowing), "Effect") is { To.Count: 0 } theirs && theirs.Note.Length > 0 && theirs.Note != none.Note
                && Row(One(defaults, Glowing), "Metadata") == null,
            "an effect only the game has is said on the row; no node stands for it");

        // ── The default files: rows by item ──
        var rows = Row(top, "Metadata")!;
        Require(rows is { Takes: null, To.Count: 1 } && NodeRules.Mode(top, rows, defaults) == NodeSocketMode.None, "the Metadata row leads to one node and starts no wire");
        var card = defaults.Find(rows.To[0])!;
        Require(card is { Kind: NodeKind.Metadata, Column: 1, Origin: NodeOrigin.Here } && RowsOf(card).Option.IsDefault && card.Sub == RowsOf(card).Counts
                && RowsOf(card).Rows.Select(row => row.Type).SequenceEqual([MetaType.Eqdp, MetaType.Eqdp, MetaType.Eqp]),
            $"the node holds the place's rows for the model's item, counted by type ({card.Sub})");
        Require(Row(One(defaults, Second), "Metadata")!.To.SequenceEqual(rows.To) && !defaults.Tops.Contains(card.Id),
            "every race's model of the item leads to it, so it starts no chain of its own");
        var apart = Metas(defaults).Where(other => other.Id != card.Id).ToList();
        Require(apart.Count == 2 && apart.All(other => defaults.Tops.Contains(other.Id) && other.Sub.Length > RowsOf(other).Counts.Length)
                && apart.Count(other => RowsOf(other).Item == null) == 1 && apart.Single(other => RowsOf(other).Item != null).Sub.StartsWith(RowsOf(apart.Single(other => RowsOf(other).Item != null)).AppliesTo),
            "rows for a set the mod has no model of, and rows tied to no item, are nodes of their own that say what they apply to");
        Require(!NodeHit.HasMenu(card) && NodeRules.FileDropHint(card, defaults) == null && UniqueCopies.For(card, defaults) == null && NodeChips.For(card, defaults).Count > 0,
            "a Metadata node has no menu, takes no file and offers no copy");

        // ── Where an effect can't be set ──
        var shoes = One(defaults, Shoes);
        var shoeFx = Row(shoes, "Effect")!;
        Require(shoeFx.Blocked != null && shoeFx.Blocked == ItemEffectModWrite.Problem(meta, OptionRef.Default, new ItemEffectTarget(6000, ItemEffectSlot.Feet))
                && NodeRules.Mode(shoes, shoeFx, defaults) == NodeSocketMode.Locked && NodeRules.Popup(shoes, defaults, shoeFx) is { MakeUnique: false, GoTo.Count: 0 } why
                && why.Text == shoeFx.Blocked && NodeRules.LockedHint(shoes, shoeFx, defaults) == shoeFx.Blocked,
            $"an item an IMC group of the mod sets takes no effect, and its row says why ({shoeFx.Blocked})");
        Require(none.Blocked != null && none.Blocked != shoeFx.Blocked && NodeRules.Mode(top, none, defaults) == NodeSocketMode.Locked,
            "nor does an item another option gives IMC rows");
        Require(NodeRules.Popup(shoes, defaults) == null && NodeRules.Mode(shoes, shoes.Sockets[0], defaults) == NodeSocketMode.Drag, "its other rows start wires as before");

        // ── An Effect row dropped on an effect file ──
        var hat = One(defaults, Hat);
        var hatFx = Row(hat, "Effect")!;
        var loose = One(defaults, LooseFx);
        Require(hatFx.Blocked == null && NodeRules.Mode(hat, hatFx, defaults) == NodeSocketMode.Drag && loose is { Kind: NodeKind.Effect, Column: 1 } && defaults.Tops.Contains(loose.Id),
            "an item nothing else sets starts an effect wire; an effect nothing loads is a chain of its own");
        var wire = FileWires.ForEffect(hat, hatFx, loose);
        Require(wire != null && wire.Model == NodeOf(hat) && wire.Effect == NodeOf(loose) && wire.Item == head && NodeRules.CanDrop(hat, hatFx, loose) && FileWires.CanWire(hat, hatFx, loose),
            "the row dropped on an effect file gives the item that effect");
        Require(FileWires.ForEffect(shoes, shoeFx, loose) == null && FileWires.ForEffect(hat, hatFx, top) == null && FileWires.ForEffect(hat, hat.Sockets[0], loose) == null
                && FileWires.ForMaterial(hat, hatFx, loose) == null && !FileWires.CanWire(sword, sword.Sockets[0], loose),
            "a row that can't be set, a node that is no effect and a material's row start no effect wire");

        // ── An effect file dropped from disk on a model or the effect it loads ──
        var rowsOf = FileWires.EffectRows(defaults);
        Require(rowsOf.TryGetValue(hat.Id, out var hatRow) && hatRow.Model == hat && hatRow.Row == hatFx && rowsOf[shoes.Id].Row == shoeFx
                && !rowsOf.ContainsKey(sword.Id) && !rowsOf.ContainsKey(loose.Id),
            "a gear model takes a dropped effect through its Effect row; a weapon and an effect nothing loads do not");
        Require(FileWires.EffectDropRefusal(hat, hatFx, defaults) == null && FileWires.EffectDropRefusal(shoes, shoeFx, defaults) == shoeFx.Blocked,
            "it is refused where the row can't be set, with the row's reason");
        Require(FileWires.EffectDropReject(false, () => "effect", () => null) == null && FileWires.EffectDropReject(false, () => null, () => "own") == "own"
                && FileWires.EffectDropReject(true, () => "effect", () => null) == "effect" && FileWires.EffectDropReject(true, () => null, () => "own") == null
                && FileWires.EffectDropReject(false, () => null, null) is { Length: > 0 },
            "any other file dropped there goes by the node's own rule, and one it takes is taken");

        // ── An option carrying only an effect and the rows naming it ──
        var glowing = FileSceneBuilder.ForOption(on, source);
        var own = One(glowing, bodyFx);
        var models = new[] { One(glowing, Model), One(glowing, Second) };
        Require(own is { Origin: NodeOrigin.Here, Kind: NodeKind.Effect } && !glowing.Tops.Contains(own.Id)
                && models.All(model => model.Origin == NodeOrigin.Elsewhere && glowing.Tops.Contains(model.Id) && Row(model, "Effect")!.To.SequenceEqual([own.Id])),
            "an option carrying only an effect shows the models whose item loads it, with the effect under them");
        Require(At(glowing, Shoes).Count == 0 && At(glowing, Hat).Count == 0 && At(glowing, Glowing).Count == 0, "and no model of another item");
        var both = Row(models[0], "Metadata")!.To.Select(glowing.Find).OfType<NodeCard>().ToList();
        Require(both.Count == 2 && both.Count(rowsOf => rowsOf.Origin == NodeOrigin.Here && RowsOf(rowsOf).Option == on && RowsOf(rowsOf).Rows.Count == 2) == 1
                && both.Count(rowsOf => rowsOf is { Origin: NodeOrigin.Elsewhere, From.Label: "Default files" }) == 1 && Metas(glowing).Count == 2,
            "its own rows for the item and the default files' hang on the model; rows for other items stay out");
        Require(NodeRules.Mode(models[0], Row(models[0], "Effect")!, glowing) == NodeSocketMode.Locked && NodeRules.Popup(models[0], glowing, Row(models[0], "Effect"))?.Text.Contains("Default files") == true,
            "a model the option only uses starts no effect wire: its row says where the model lives");
        var ownRows = FileWires.EffectRows(glowing);
        Require(ownRows.TryGetValue(own.Id, out var ownRow) && ownRow.Row.To.SequenceEqual([own.Id]) && models.Contains(ownRow.Model)
                && FileWires.EffectDropRefusal(ownRow.Model, ownRow.Row, glowing) is { Length: > 0 },
            "an effect file takes a drop through the row of the item that loads it, refused where that model is not the option's");

        // ── A group, the entries by kind, the whole mod ──
        var group = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Glow"), source);
        var inGroup = One(group, bodyFx);
        Require(inGroup.Places.Single().Short == "On" && !group.Tops.Contains(inGroup.Id) && Row(One(group, Model), "Effect")!.To.SequenceEqual([inGroup.Id])
                && Metas(group).Count == 2 && Metas(group).Single(rowsOf => rowsOf.Origin == NodeOrigin.Here).Places.Single().Short == "On",
            "a group's view hangs each option's effect and rows on the model too");
        var entry = FileSceneBuilder.ForScope("meta", source)!;
        Require(Metas(entry).Count == 4 && entry.Cards.Count == 4 && entry.Tops.Count == 4 && Metas(entry).All(rowsOf => rowsOf.Origin == NodeOrigin.Here && rowsOf.Places.Count == 1)
                && Metas(entry).Count(rowsOf => RowsOf(rowsOf).Option == on) == 1,
            $"the metadata entry lists every place's rows, item by item ({Metas(entry).Count})");
        var set = FileSceneBuilder.ForScope(graph.Roots.Single(r => r.Nodes.Any(node => node.GamePath == Model)).Id, source)!;
        Require(Row(One(set, Model), "Metadata")!.To.Count == 2 && Row(One(set, Model), "Effect")!.To.Count == 1
                && set.Find(Row(One(set, Model), "Effect")!.To[0]) is { } listed && NodeOf(listed).GamePath == bodyFx && !set.Tops.Contains(listed.Id),
            "an entry by kind hangs every place's rows and effect on its model");
        var whole = FileSceneBuilder.ForMod(source).Scene;
        var file = One(whole, bodyFx);
        Require(Row(One(whole, Model), "Effect") is { } inFiles && inFiles.To.SequenceEqual([file.Id]) && !whole.Tops.Contains(file.Id)
                && Row(One(whole, Glowing), "Effect") is { To.Count: 0, Note.Length: > 0 } && Row(One(whole, Hat), "Effect") is { To.Count: 0 }
                && Metas(whole).Count == 0 && Row(One(whole, Model), "Metadata") == null
                && whole.Cards.All(each => each.Sockets.All(socket => NodeRules.Mode(each, socket, whole) == NodeSocketMode.None)),
            "the whole mod leads from a model to every effect file a place gives its item, and has no Metadata nodes");

        // ── The wire saved, and the mod read again ──
        var save = FileWires.EffectSave(meta, OptionRef.Default, wire!.Item, File.ReadAllBytes(wire.Effect.DiskPath), GameImc(wire.Item), out var error);
        Require(save != null && error.Length == 0 && save.Paths.SequenceEqual([head.EffectPath(1)]), $"the wire plans the item's own effect path ({error})");
        Require(FileWires.EffectSave(meta, OptionRef.Default, wire.Item, null, plain, out var noFile) == null && noFile.Length > 0
                && FileWires.EffectSave(meta, OptionRef.Default, wire.Item, [1], null, out var noImc) == null && noImc.Length > 0
                && FileWires.EffectSave(meta, OptionRef.Default, wire.Item, [1], [1, 2], out var badImc) == null && badImc.Length > 0,
            "an effect or an IMC file that can't be read is refused with a reason");
        ItemEffectModWrite.Apply(mod.Folder, meta, OptionRef.Default, save!, new HashSet<string>());
        var after = ResourceGraphBuilder.Build(GraphInput.ForMod(mod.Folder, meta, [], [], null, 2), new ModFileFactsCache(), new FakeVanillaFiles(), CancellationToken.None);
        var wired = FileSceneBuilder.ForOption(OptionRef.Default, Extras(after, meta));
        var copy = One(wired, head.EffectPath(1));
        var hatNow = One(wired, Hat);
        Require(copy.Origin == NodeOrigin.Here && Row(hatNow, "Effect") is { Note: "" } set1 && set1.To.SequenceEqual([copy.Id]) && !wired.Tops.Contains(copy.Id)
                && File.ReadAllBytes(NodeOf(copy).DiskPath).SequenceEqual(new byte[] { 1, 2, 3, 4 }),
            "after the save the row leads to the item's own copy of the effect");
        Require(One(wired, LooseFx) is { } kept && wired.Tops.Contains(kept.Id) && File.Exists(NodeOf(kept).DiskPath) && NodeOf(kept).DiskPath != NodeOf(copy).DiskPath,
            "and the effect dropped on stays where it was");
        Require(Row(hatNow, "Metadata") is { To.Count: 1 } hatRows && RowsOf(wired.Find(hatRows.To[0])!) is { Rows.Count: 2 } written && written.Rows.All(row => row.Type == MetaType.Imc),
            "the item's IMC rows are its metadata now");
        Require(!NodeRules.CanDrop(hatNow, Row(hatNow, "Effect")!, copy) && FileWires.ForEffect(hatNow, Row(hatNow, "Effect")!, One(wired, LooseFx)) != null,
            "a drop on the effect it has changes nothing; another effect can still be dropped on");

        foreach (var (scene, what) in new[] { (defaults, "the default files with effects"), (glowing, "an option with only an effect"), (group, "a group with an effect"),
                     (entry, "the metadata entry"), (set, "a set with an effect"), (whole, "the whole mod with effects"), (wired, "an item wired to an effect") })
            Placed(scene, what);
    }

    private static List<NodeAction> Menu(NodeCard card, NodeScene scene, bool conflict = false)
        => NodeActions.For(card, scene, conflict: conflict).Select(item => item.Action).ToList();

    private static string Names(IEnumerable<NodeAction> actions) => string.Join(", ", actions);

    /// <summary>
    /// What the tree offers today for each kind of node (row buttons, right-click menu, Delete), in
    /// ResourceTreeView.DrawNode, DrawPopups and HandleKeys, against the node's menu.
    /// </summary>
    private static void MenusKeepWhatTheTreeOffers(string root)
    {
        var (graph, meta) = Top(root, "menus");
        var long_ = FileSceneBuilder.ForOption(Ref(meta, "Sleeves", "Long"), Source(graph, meta));
        const NodeAction Sep = NodeAction.Separator;

        // Copy game path; Copy file and with referenced files; the hand-offs (Blender, the item's effect);
        // Show in Explorer; Replace; New material for this model; Remove from mod (also the Delete key).
        var model = Menu(One(long_, Model), long_);
        Require(model.SequenceEqual([NodeAction.CopyGamePath, NodeAction.CopyFile, NodeAction.CopyWithReferencedFiles, Sep,
                NodeAction.EditModelInBlender, NodeAction.EditItemEffect, Sep,
                NodeAction.ShowInExplorer, NodeAction.ReplaceWithOwnFile, NodeAction.NewMaterialForModel, Sep, NodeAction.RemoveFromMod, Sep, NodeAction.Fold]),
            $"a model of the option keeps every action of the tree ({Names(model)})");

        // A material of the option: Material editor hand-off, Replace, Create material from this (row button),
        // Edit this material; shared with another option, so Make unique too.
        var material = Menu(One(long_, MatB), long_);
        Require(material.SequenceEqual([NodeAction.CopyGamePath, NodeAction.CopyFile, NodeAction.CopyWithReferencedFiles, Sep,
                NodeAction.OpenInMaterialEditor, Sep,
                NodeAction.ShowInExplorer, NodeAction.ReplaceWithOwnFile, NodeAction.MakeUnique, NodeAction.CreateMaterialFromThis, NodeAction.EditThisMaterial,
                Sep, NodeAction.RemoveFromMod, Sep, NodeAction.Fold]),
            $"a shared material of the option ({Names(material)})");

        var elsewhere = NodeActions.For(One(long_, Normal), long_);
        Require(elsewhere.Select(i => i.Action).SequenceEqual([NodeAction.CopyGamePath, NodeAction.CopyFile, Sep, NodeAction.EditTextureInImageEditor, Sep,
                NodeAction.GoTo, NodeAction.MakeUnique, Sep, NodeAction.ShowInExplorer, NodeAction.ReplaceWithOwnFile, Sep, NodeAction.RemoveFromMod])
                && elsewhere.Single(i => i.Action == NodeAction.GoTo).Place?.Label == "Default files",
            $"a file from elsewhere: Go to its place and Make unique, then what the tree offers for it in its place ({Names(elsewhere.Select(i => i.Action))})");

        var game = Menu(One(long_, Mask), long_);
        Require(game.SequenceEqual([NodeAction.CopyGamePath, Sep, NodeAction.ReplaceWithOwnFile]), $"a game texture: copy its path or replace it ({Names(game)})");
        var missing = Menu(One(long_, Gone), long_);
        Require(missing.SequenceEqual([NodeAction.CopyGamePath, Sep, NodeAction.ProvideFile]), $"a missing texture: provide a file ({Names(missing)})");

        var gameMaterial = new NodeScene { Kind = NodeSceneKind.Option, Key = "game" };
        var vanilla = new ResourceNode { Id = "vanilla|" + MatA, GamePath = MatA, Kind = ResourceKind.Material, Origin = OriginKind.Vanilla };
        var card = new NodeCard { Id = vanilla.Id, Kind = NodeKind.Material, Column = 1, Title = vanilla.FileName, Origin = NodeOrigin.Game, Tag = vanilla };
        gameMaterial.Add(card, top: true);
        var gameMenu = Menu(card, gameMaterial);
        Require(gameMenu.SequenceEqual([NodeAction.CopyGamePath, Sep, NodeAction.ReplaceWithOwnFile, NodeAction.CreateMaterialFromThis, NodeAction.EditThisMaterial]),
            $"a game material: replace it, a new material from it, edit it ({Names(gameMenu)})");

        var added = new ResourceNode
        {
            Id = "|" + Diffuse, GamePath = Diffuse, Kind = ResourceKind.Texture, Origin = OriginKind.Added, DiskPath = "d.png",
            Replacement = new ResourceReplacement { GamePath = Diffuse, SourcePath = "d.png", IsNew = true },
        };
        var addedCard = new NodeCard { Id = added.Id, Kind = NodeKind.Texture, Column = 2, Title = added.FileName, Tag = added };
        Require(Menu(addedCard, gameMaterial).SequenceEqual([NodeAction.CopyGamePath, Sep, NodeAction.ReplaceWithOwnFile, NodeAction.DontAddFile]),
            "a file being added: replace it or don't add it");
        var slot = new ResourceNode { Id = "|slot", GamePath = Normal, Kind = ResourceKind.Texture, Origin = OriginKind.Added, AuthoredSlot = new TextureSlot() };
        Require(Menu(new NodeCard { Id = slot.Id, Kind = NodeKind.Texture, Column = 2, Title = slot.FileName, Tag = slot }, gameMaterial)
                .SequenceEqual([NodeAction.CopyGamePath, Sep, NodeAction.ChooseSourceImage]),
            "a texture of a material made here: choose its image");
        var replaced = new ResourceNode
        {
            Id = "|" + Normal, GamePath = Normal, Kind = ResourceKind.Texture, Origin = OriginKind.ModFile, RelPath = "n.tex",
            Replacement = new ResourceReplacement { GamePath = Normal, SourcePath = "n.png" },
        };
        Require(Menu(new NodeCard { Id = replaced.Id, Kind = NodeKind.Texture, Column = 2, Title = replaced.FileName, Tag = replaced }, gameMaterial)
                .Contains(NodeAction.RevertToModFile), "a file replaced here can go back to the mod's");

        var conflict = Menu(One(long_, Model), long_, conflict: true);
        Require(conflict.Contains(NodeAction.UseSetupHere) && conflict.Contains(NodeAction.KeepExternalChange),
            "a file changed both here and elsewhere offers both choices");

        var group = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Colour"), Source(graph, meta));
        var fromDefault = Menu(One(group, MatA), group);
        Require(fromDefault.Contains(NodeAction.GoTo) && !fromDefault.Contains(NodeAction.MakeUnique), "a group's view only offers Go to");
        var sleeves = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Sleeves"), Source(graph, meta));
        var both = NodeActions.For(One(sleeves, MatB), sleeves);
        Require(both.Count(i => i.Action == NodeAction.GoTo) == 2 && !both.Any(i => i.Action == NodeAction.MakeUnique),
            "one file in two options of a group goes to either");

        var copies = FileSceneBuilder.ForOption(Ref(meta, "Sleeves", "Long"), Source(graph, meta));
        var winner = At(copies, Diffuse).Single(c => c.Wins);
        var state = new NodeViewState();
        Require(Menu(winner, copies).Contains(NodeAction.ShowEveryCopy), "the copy in use offers every option's");
        state.OpenCopies.Add(NodeViewState.CopiesKey(copies, winner.CopiesKey!));
        Require(NodeActions.For(winner, copies, state).Any(i => i.Action == NodeAction.ShowOnlyInUse), "and then only the one in use");
        state.Folds[NodeViewState.FoldKey(copies, One(copies, Model))] = true;
        Require(NodeActions.For(One(copies, Model), copies, state).Any(i => i.Action == NodeAction.Unfold), "a folded node unfolds");

        Require(model.Concat(material).Concat(game).All(a => a == Sep || NodeActions.Label(new NodeMenuItem(a)).Length > 0)
                && !Enum.GetValues<NodeAction>().Where(a => a != Sep)
                    .Select(a => NodeActions.Label(new NodeMenuItem(a, new NodePlace("k", "Sleeves › Long", "Long"))))
                    .Any(label => label.Length == 0 || label.Contains("...") || label.Contains('…')),
            "every action has a short label");
    }

    private static void ChipsSayWhereAFileComesFrom(string root)
    {
        var (graph, meta) = Top(root, "chips");
        var picks = Picks(meta, ("Colour", "Red"), ("Sleeves", "Long"));
        var long_ = FileSceneBuilder.ForOption(Ref(meta, "Sleeves", "Long"), Source(graph, meta, picks));

        var from = NodeChips.For(One(long_, MatA), long_);
        Require(from[0] is { Text: "Default files", Action: NodeChipAction.GoTo, Dot: true } && from[0].Place?.Label == "Default files",
            "a file from elsewhere names its place, on, and goes there");
        var winner = At(long_, Diffuse).Single(c => c.Wins);
        var chips = NodeChips.For(winner, long_);
        Require(chips[0] is { Text: "Red", Dot: true } && chips[1] is { Text: "+2", Action: NodeChipAction.ToggleCopies }, "the copy in use says how many others there are");
        var state = new NodeViewState();
        state.OpenCopies.Add(NodeViewState.CopiesKey(long_, winner.CopiesKey!));
        Require(NodeChips.For(winner, long_, state)[1].Text == "-2", "unfolded, it folds them again");
        Require(At(long_, Normal).Single() is { Sub.Length: > 0 } sized && NodeChips.For(sized, long_)[^1] is { Tone: NodeChipTone.Text } words && words.Text == sized.Sub,
            "a texture's format and size are the words after its chips");
        var loser = At(long_, Diffuse).First(c => !c.Wins);
        Require(NodeChips.For(loser, long_)[0].Dot == false, "a copy not in use is off");

        Require(NodeChips.For(One(long_, Mask), long_).Any(c => c.Text == "game file"), "a game file says so");
        Require(NodeChips.For(One(long_, Gone), long_).Any(c => c is { Text: "missing", Tone: NodeChipTone.Bad }), "a missing file says so");
        Require(NodeChips.For(One(long_, MatB), long_).Any(c => c.Text == "in 2 options"), "a file two options share says so");
        var rolled = FileSceneBuilder.ForOption(Ref(meta, "Sleeves", "Rolled"), Source(graph, meta, picks));
        Require(NodeChips.For(One(rolled, Spec), rolled).Any(c => c.Text == "file swap"), "a file swap says so");
        var black = FileSceneBuilder.ForOption(Ref(meta, "Colour", "Black"), Source(graph, meta, picks));
        Require(NodeChips.For(One(black, Diffuse), black).Any(c => c.Text == "own copy" && c.Tooltip!.Contains("Default files")), "an option's own copy says so");
        var defaults = FileSceneBuilder.ForOption(OptionRef.Default, Source(graph, meta, picks));
        Require(NodeChips.For(One(defaults, Diffuse), defaults).Any(c => c.Text == "off"), "a file another option is used instead of is off");
        var group = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Colour"), Source(graph, meta, picks));
        Require(At(group, Diffuse).Select(c => NodeChips.For(c, group)[0]).Select(c => (c.Text, c.Dot)).SequenceEqual([("Black", (bool?)false), ("Red", (bool?)true)]),
            "in a group each file names its option and whether it is on");

        var body = new NodeCard { Id = "skin", Kind = NodeKind.Material, Column = 1, Title = "mt_c0201b0001_a.mtrl", Origin = NodeOrigin.BodyMod };
        Require(NodeChips.For(body, long_).Any(c => c.Text == "body mod"), "a body mod's file says so");
        Require(NodeChips.For(One(long_, Model), long_).All(c => c.Tone == NodeChipTone.Text || c.Text.Length > 0), "no chip is empty");
        Require(NodeChips.For(One(long_, Model), long_, conflict: "Changed in both").Any(c => c is { Text: "changed elsewhere", Tone: NodeChipTone.Warn } && c.Tooltip!.StartsWith("Changed in both.")),
            "a file changed elsewhere says so, and why");
        Require(NodeChips.For(One(long_, MatA), long_, conflict: "Changed in both").Any(c => c.Text == "changed elsewhere"), "also on a file from elsewhere");
        Require(defaults.Cards.SelectMany(c => NodeChips.For(c, defaults)).All(c => c.Text.All(ch => ch < 128 || ch == '×' || ch == '›')),
            "no chip has a character the game font lacks");

        // The tree row's other badges.
        var replaced = new ResourceNode
        {
            Id = "|" + Normal, GamePath = Normal, Kind = ResourceKind.Texture, Origin = OriginKind.ModFile, RelPath = "n.tex",
            Replacement = new ResourceReplacement { GamePath = Normal, SourcePath = "n.png" }, EditedElsewhere = true,
        };
        var replacedChips = NodeChips.For(new NodeCard { Id = replaced.Id, Kind = NodeKind.Texture, Column = 2, Title = replaced.FileName, Tag = replaced }, long_);
        Require(replacedChips.Any(c => c is { Text: "replaced", Tone: NodeChipTone.Good }) && replacedChips.Any(c => c.Text == "edited elsewhere"),
            "a file replaced here and edited outside says both");
        var pinned = new ResourceNode { Id = "vanilla|" + Mask, GamePath = Mask, Kind = ResourceKind.Texture, Origin = OriginKind.Vanilla, Pinned = true,
            Replacement = new ResourceReplacement { GamePath = Mask, SourcePath = "m.png" } };
        var pinnedChips = NodeChips.For(new NodeCard { Id = pinned.Id, Kind = NodeKind.Texture, Column = 2, Title = pinned.FileName, Origin = NodeOrigin.Game, Tag = pinned }, long_);
        Require(pinnedChips.Any(c => c.Text == "provided") && pinnedChips.Any(c => c.Text == "from the game"),
            "a game file given a file here says provided, and one an added item brought says so");

        var made = new ResourceNode { Id = "|" + MatB, GamePath = MatB, Kind = ResourceKind.Material, Origin = OriginKind.Added,
            Replacement = new ResourceReplacement { GamePath = MatB, Authored = new MaterialSetup() } };
        var madeChips = NodeChips.For(new NodeCard { Id = made.Id, Kind = NodeKind.Material, Column = 1, Title = made.FileName, Rewired = true, Tag = made }, long_);
        Require(madeChips.Count(c => c.Tone == NodeChipTone.Good) == 1 && madeChips.Any(c => c.Text == "made here"), "a material made here says so once");
        var adding = new ResourceNode { Id = "|" + Loose, GamePath = Loose, Kind = ResourceKind.Texture, Origin = OriginKind.Added,
            Replacement = new ResourceReplacement { GamePath = Loose, SourcePath = "l.png", IsNew = true } };
        Require(NodeChips.For(new NodeCard { Id = adding.Id, Kind = NodeKind.Texture, Column = 2, Title = adding.FileName, Tag = adding }, long_).Any(c => c.Text == "added"),
            "a file being added says so");
        var broken = new ResourceNode { Id = "|" + Model, GamePath = Model, Kind = ResourceKind.Model, Origin = OriginKind.ModFile, RelPath = "m.mdl", Error = "bad header" };
        Require(NodeChips.For(new NodeCard { Id = broken.Id, Kind = NodeKind.Model, Column = 0, Title = broken.FileName, Tag = broken }, long_)
                .Any(c => c is { Text: "unreadable", Tone: NodeChipTone.Warn } && c.Tooltip!.Contains("bad header")),
            "a file that could not be read says so, and why");
    }

    // ── What the page works out below its drawing ────────────────────────────

    private static void PageFindsNodesAndKeepsFolds(string root)
    {
        var (graph, meta) = Top(root, "page");
        var source = Source(graph, meta);
        var long_ = Ref(meta, "Sleeves", "Long");
        var rolled = Ref(meta, "Sleeves", "Rolled");
        var option = FileSceneBuilder.ForOption(long_, source);
        var model = One(option, Model);

        // A selection names a file by game path and option.
        var index = new FileSceneIndex(option);
        Require(index.Find(Model, long_) == model.Id && index.Find(Model.ToUpperInvariant(), long_) == model.Id,
            "a file of the option is found by its game path and option, whatever the path's case");
        Require(index.Find(MatA, OptionRef.Default) == One(option, MatA).Id, "a file from elsewhere is found by the place it lives in");
        Require(index.Find(Diffuse, Ref(meta, "Colour", "Red")) == At(option, Diffuse).Single(c => c.From?.Short == "Red").Id, "each option's copy by its own option");
        Require(index.Find(MatA, long_) == null && index.Find(null, long_) == null && index.Find(string.Empty, long_) == null,
            "a file the scene does not have there, or no file, names no node");
        var group = FileSceneBuilder.ForGroup(meta.Groups.Single(g => g.Name == "Sleeves"), source);
        var shared = One(group, MatB);
        var groupIndex = new FileSceneIndex(group);
        Require(groupIndex.Find(MatB, long_) == shared.Id && groupIndex.Find(MatB, rolled) == shared.Id, "one file in two options of a group is found by either");

        // Folds are kept with the mod, their keys whole.
        var state = new NodeViewState();
        state.Folds[NodeViewState.FoldKey(group, shared)] = true;
        state.Folds[NodeViewState.FoldKey(option, model)] = false;
        state.OpenCopies.Add(NodeViewState.CopiesKey(option, At(option, Diffuse)[0].CopiesKey!));
        var saved = state.Saved(100);
        var loaded = new NodeViewState { WholeChain = false, Filter = "top" };
        loaded.Folds["stale"] = true;
        loaded.OpenCopies.Add("stale");
        loaded.Load(saved.Concat(["set:e6000/a-row-of-the-old-tree", string.Empty]));
        Require(shared.Id.Count(ch => ch == '|') >= 2 && saved.Count == 3 && loaded.Folds.Count == 2
                && loaded.Folds[NodeViewState.FoldKey(group, shared)] && !loaded.Folds[NodeViewState.FoldKey(option, model)]
                && loaded.OpenCopies.SetEquals(state.OpenCopies),
            "folds and unfolded copies come back as saved, ids with separators too, and other entries are skipped");
        Require(loaded is { WholeChain: false, Filter: "top" } && state.Saved(2).Count == 2, "the tick and the filter stay, and no more entries are saved than asked");
        Require(NodeLayout.IsFolded(group, loaded, shared) == group.Children(shared).Any(), "a loaded fold folds its node");

        // Entries the page cannot offer leave no stray line.
        const NodeAction Sep = NodeAction.Separator;
        var menu = NodeActions.For(model, option);
        var noHandoff = NodeActions.Without(menu, item => item.Action is NodeAction.EditModelInBlender or NodeAction.EditItemEffect).Select(i => i.Action).ToList();
        Require(noHandoff.SequenceEqual([NodeAction.CopyGamePath, NodeAction.CopyFile, NodeAction.CopyWithReferencedFiles, Sep,
                NodeAction.ShowInExplorer, NodeAction.ReplaceWithOwnFile, NodeAction.NewMaterialForModel, Sep, NodeAction.RemoveFromMod, Sep, NodeAction.Fold]),
            $"a section hidden whole leaves one line ({Names(noHandoff)})");
        var ends = NodeActions.Without(menu, item => item.Action is NodeAction.CopyGamePath or NodeAction.CopyFile or NodeAction.CopyWithReferencedFiles or NodeAction.Fold);
        Require(ends[0].Action == NodeAction.EditModelInBlender && ends[^1].Action == NodeAction.RemoveFromMod, "none at either end");
        Require(NodeActions.Without(menu, _ => true).Count == 0 && NodeActions.Without(menu, _ => false).SequenceEqual(menu), "all hidden leaves nothing, none hidden changes nothing");
    }

    private static void LargeScenesStartFolded(string root)
    {
        var mod = new TestMod(root, "large");
        for (int i = 0; i < 12; i++)
        {
            var set = $"chara/equipment/e61{i:D2}/";
            mod.File($"{set}model/c0201e61{i:D2}_top.mdl", Fx.Mdl([$"/mt_c0201e61{i:D2}_top_a.mtrl"]))
               .File($"{set}material/v0001/mt_c0201e61{i:D2}_top_a.mtrl",
                    Fx.Mtrl([$"{set}texture/v01_c0201e61{i:D2}_top_n.tex", $"{set}texture/v01_c0201e61{i:D2}_top_m.tex", $"{set}texture/v01_c0201e61{i:D2}_top_d.tex"]))
               .File($"{set}texture/v01_c0201e61{i:D2}_top_n.tex", Fx.Tex())
               .File($"{set}texture/v01_c0201e61{i:D2}_top_m.tex", Fx.Tex())
               .File($"{set}texture/v01_c0201e61{i:D2}_top_d.tex", Fx.Tex());
        }
        var (_, graph, meta) = mod.Open();
        var scene = FileSceneBuilder.ForOption(OptionRef.Default, Source(graph, meta));
        var tops = scene.Tops.Select(scene.Find).OfType<NodeCard>().ToList();
        Require(scene.Cards.Count > FileSceneBuilder.FoldAbove && tops.Count == 12, $"a large scene ({scene.Cards.Count} nodes, {tops.Count} chains)");
        Require(!tops[0].FoldedByDefault && tops.Skip(1).All(top => top.FoldedByDefault) && scene.Cards.Where(c => !tops.Contains(c)).All(c => !c.FoldedByDefault),
            "every chain after the first starts folded");
        var arranged = NodeLayout.Arrange(scene, new NodeViewState(), M);
        Require(arranged.Order.Count == 5 + 11, "so the first chain and the other models are drawn");
        var (smallGraph, smallMeta) = Top(root, "small");
        Require(FileSceneBuilder.ForOption(OptionRef.Default, Source(smallGraph, smallMeta)).Cards.All(c => !c.FoldedByDefault),
            "a small scene starts unfolded");
        Placed(scene, "a large scene");
    }
}
