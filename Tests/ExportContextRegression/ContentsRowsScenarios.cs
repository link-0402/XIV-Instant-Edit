using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Build;
using InstantEdit.TestSupport;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The rows of a mod window's left pane, for the modpack being built and for an open mod: by option and
/// item by item, with Other files, kept groups, folding and filtering.
/// </summary>
internal static class ContentsRowsScenarios
{
    private const string TopModel    = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const string TopMaterial = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
    private const string TopNormal   = "chara/equipment/e6000/texture/v01_c0101e6000_top_n.tex";
    private const string Sound       = "sound/fake/test.scd";
    private const string Icon        = "ui/icon/900000/900001.tex";

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "ContentsRows");
        Directory.CreateDirectory(root);
        Scenarios.Run(() => DraftByOption(root));
        Scenarios.Run(() => DraftByItem(root));
        Scenarios.Run(() => LiveByItem(root));
        Scenarios.Run(() => LiveByOption(root));
        Scenarios.Run(() => LiveImcAndCombining(root));    // Review Focus 2
        Scenarios.Run(() => LiveFilterGamePath(root));     // Review Focus 4
        Scenarios.Run(() => CacheBuildsOnce(root));        // Review Focus 1
        Scenarios.Run(() => HandoffNodeOwnOption(root));   // Review Focus 5
        Scenarios.Run(() => HandoffNodeNotInItem(root));
        Scenarios.Run(() => HandoffCombiningPlace(root));
    }

    /// <summary>A top in the option "Two" of the group "Colour", a sound and an icon of its own, an Imc and a Combining group.</summary>
    private static (ModItems Read, ResourceGraph Graph, PenumbraModMeta Meta) Mod(string root, string name)
    {
        var mod = new ModItemReaderScenarios.TestMod(root, name);
        var colour = mod.Group("Colour", "Single", "One", "Two");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), ModItemReaderScenarios.TestMod.Option(colour, 1))
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]), ModItemReaderScenarios.TestMod.Option(colour, 1))
           .File(TopNormal, ModCheckFixtures.Tex(), ModItemReaderScenarios.TestMod.Option(colour, 1))
           .File(Sound, [1, 2, 3, 4])
           .File(Icon, ModCheckFixtures.Tex());
        mod.ImcGroup("Parts", 7000, "Body", 1, 2);
        mod.AddGroup(new JObject
        {
            ["Name"] = "Combo",
            ["Type"] = "Combining",
            ["Options"] = new JArray(new JObject { ["Name"] = "X" }, new JObject { ["Name"] = "Y" }),
            ["Containers"] = new JArray(Enumerable.Range(0, 4).Select(_ => new JObject { ["Files"] = new JObject() })),
        });
        return mod.Open();
    }

    private static string Kinds(IEnumerable<ContentsRow> rows) => string.Join(" ", rows.Select(r => $"{r.Kind}{r.Depth}"));

    private static void DraftByOption(string root)
    {
        var item = Mod(root, "draft-option").Read.Items.Single();
        var a = new PackGroup { Name = "A", Options = { new PackOption { Name = "A1" } } };
        var b = new PackGroup { Name = "B", Multi = true, Options = { new PackOption { Name = "B1" } } };
        var rows = ContentsRows.Draft([item], [a, b], _ => PackPlace.Of(b.Id, b.Options[0].Id), byOption: true, "", new ContentsFolding());

        Require(Kinds(rows) == "Place0 Group0 Place1 Group0 Place1 Item2",
            $"contents rows: the draft by option lists the default files, each group with its options, the item under its option ({Kinds(rows)})");
        Require(rows[3].Group is { Multi: true, Name: "B", WhyNoOption: null } && rows[5].Item == item && rows[4].Place?.Pack == b.Options[0],
            "contents rows: a draft group keeps its kind and its options, and the item sits under the option it goes into");

        var folding = new ContentsFolding();
        folding.Toggle(ContentsFolding.GroupKey(ContentsRows.DraftGroup(b)));
        var folded = ContentsRows.Draft([item], [a, b], _ => PackPlace.Of(b.Id, b.Options[0].Id), byOption: true, "", folding);
        Require(Kinds(folded) == "Place0 Group0 Place1 Group0", $"contents rows: a folded draft group hides its options ({Kinds(folded)})");
    }

    private static void DraftByItem(string root)
    {
        var item = Mod(root, "draft-item").Read.Items.Single();
        var all = ContentsRows.Draft([item], [], _ => PackPlace.Default, byOption: false, item.Subject.IdDisplay, new ContentsFolding());
        var none = ContentsRows.Draft([item], [], _ => PackPlace.Default, byOption: false, "no such thing", new ContentsFolding());
        Require(Kinds(all) == "Item0" && none.Count == 0, "contents rows: the draft item by item lists items, filtered by id");
    }

    private static void LiveByItem(string root)
    {
        var (read, graph, meta) = Mod(root, "live-item");
        var rows = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: false, "", new ContentsFolding());

        var roots = rows.Where(r => r.Kind == ContentsRowKind.Root).ToList();
        var other = rows.FindIndex(r => r is { Kind: ContentsRowKind.Heading, Text: ContentsRows.OtherHeading });
        Require(rows.Count > 2 && rows[0] is { Kind: ContentsRowKind.Heading, Text: ContentsRows.ItemsHeading, Count: 1 } && rows[1].Item == read.Items[0],
            $"contents rows: an open mod item by item lists its items first ({Kinds(rows)})");
        Require(other > 1 && rows[other].Count == roots.Count && roots.Count == read.OtherRoots.Count && roots.All(r => read.OtherRoots.Contains(r.Root!.Id)),
            "contents rows: then Other files, every entry no item takes");
        Require(rows.Skip(other + 1).First().Kind == ContentsRowKind.Section
                && roots.Any(r => r is { Section: ResourceSection.Sounds, Root.Id: $"file:{Sound}" })
                && roots.Any(r => r.Section == ResourceSection.Interface),
            $"contents rows: Other files are listed by kind ({string.Join(", ", roots.Select(r => $"{r.Section}:{r.Root!.Id}"))})");

        var folding = new ContentsFolding();
        folding.Toggle(ContentsFolding.ItemsHeading);
        var folded = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: false, "", folding);
        Require(!folded.Any(r => r.Kind == ContentsRowKind.Item) && folded.Count(r => r.Kind == ContentsRowKind.Root) == roots.Count,
            "contents rows: folding Items hides the items and keeps Other files");

        var reading = ContentsRows.Live(read.Items, read, reading: true, graph, meta, byOption: false, "", new ContentsFolding());
        Require(reading[0] is { Kind: ContentsRowKind.Note, Text: ContentsRows.ReadingItems } && !reading.Any(r => r.Kind == ContentsRowKind.Item)
                && reading.Count(r => r.Kind == ContentsRowKind.Root) == graph.Roots.Count,
            "contents rows: while the game's items are read, every entry is listed by kind");
    }

    private static void LiveByOption(string root)
    {
        var (read, graph, meta) = Mod(root, "live-option");
        var rows = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: true, "", new ContentsFolding());

        var two = rows.FindIndex(r => r is { Kind: ContentsRowKind.Place, Place.Name: "Two" });
        Require(rows[0] is { Kind: ContentsRowKind.Place, Place.IsDefault: true } && rows[1] is { Kind: ContentsRowKind.Group, Group.Name: "Colour" },
            $"contents rows: an open mod by option starts with the default files and its first group ({Kinds(rows)})");
        Require(two > 0 && rows[two + 1] is { Kind: ContentsRowKind.Item, Depth: 2 } && rows[two + 1].Item == read.Items[0]
                && rows[two].Place!.Place == read.Ids.Place(rows[two].Place!.Option!.Value),
            "contents rows: the item sits under its option, keyed as the builder saves it");

        var colour = rows[1].Group!;
        var folding = new ContentsFolding();
        folding.Toggle(ContentsFolding.GroupKey(colour));
        var folded = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: true, "", folding);
        var filtered = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: true, "Two", folding);
        Require(!folded.Any(r => r.Place?.Group?.Key == colour.Key) && filtered.Any(r => r.Place?.Name == "Two"),
            "contents rows: a folded group hides its options, unless a filter is typed");
    }

    private static void LiveImcAndCombining(string root)
    {
        var (read, graph, meta) = Mod(root, "live-kept");
        var rows = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: true, "", new ContentsFolding());

        var parts = rows.FindIndex(r => r is { Kind: ContentsRowKind.Group, Group.Name: "Parts" });
        var combo = rows.FindIndex(r => r is { Kind: ContentsRowKind.Group, Group.Name: "Combo" });
        Require(parts >= 0 && rows[parts].Group is { Type: ModGroupType.Imc, WhyNoOption: not null } && rows[parts + 1] is { Kind: ContentsRowKind.Note },
            "contents rows: an Imc group is listed with a note and takes no new option");
        Require(combo >= 0 && rows[combo].Group is { Type: ModGroupType.Combining, WhyNoOption: not null, FileSetCount: 4 }
                && rows.Skip(combo + 1).TakeWhile(r => r.Kind != ContentsRowKind.Group).Count(r => r.Kind == ContentsRowKind.Place) == 4,
            "contents rows: a Combining group lists one place per combination and takes no new option");
        Require(rows.Single(r => r is { Kind: ContentsRowKind.Group, Group.Name: "Colour" }).Group!.WhyNoOption == null,
            "contents rows: a single-select group takes new options");
    }

    private static void LiveFilterGamePath(string root)
    {
        var (read, graph, meta) = Mod(root, "live-filter");
        var rows = ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: false, "sound/fake", new ContentsFolding());
        Require(rows.Count(r => r.Kind == ContentsRowKind.Root) == 1 && rows.Single(r => r.Kind == ContentsRowKind.Root).Root!.Id == $"file:{Sound}"
                && !rows.Any(r => r.Kind == ContentsRowKind.Item),
            $"contents rows: a game path in the filter keeps the entry that lists it ({Kinds(rows)})");
    }

    private static void CacheBuildsOnce(string root)
    {
        var mod = new ModItemReaderScenarios.TestMod(root, "many-options");
        mod.Group("Big", "Single", Enumerable.Range(1, 2000).Select(i => $"Option {i}").ToArray());
        var (read, graph, meta) = mod.Open();

        var cache = new ContentsRowCache();
        List<ContentsRow> Build(string filter)
            => cache.Get((graph, meta, meta.Revision, filter), () => ContentsRows.Live(read.Items, read, false, graph, meta, true, filter, new ContentsFolding()));
        var rows = Build("");
        Build("");
        Build("");
        Require(rows.Count == 2002 && cache.Builds == 1, $"contents rows: 2000 options are listed once and kept ({rows.Count} rows, {cache.Builds} builds)");
        Build("Option 7");
        Require(cache.Builds == 2, "contents rows: a new filter lists them again");
    }

    private static void HandoffNodeOwnOption(string root)
    {
        var mod = new ModItemReaderScenarios.TestMod(root, "handoff-shared");
        var colour = mod.Group("Colour", "Single", "One", "Two");
        var mdl = ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]);
        mod.File(TopModel, mdl, ModItemReaderScenarios.TestMod.Option(colour, 0), rel: "shared/top.mdl")
           .File(TopModel, mdl, ModItemReaderScenarios.TestMod.Option(colour, 1), rel: "shared/top.mdl");
        var (read, graph, meta) = mod.Open();

        var roots = read.RootsByItem.Values.SelectMany(r => r).Distinct().ToList();
        var disk = Path.Combine(mod.Folder, "shared", "top.mdl");
        var one = meta.Groups[0].Options[0].Ref;
        var two = meta.Groups[0].Options[1].Ref;
        var a = ItemFileNodes.Find(graph, roots, disk, one);
        var b = ItemFileNodes.Find(graph, roots, disk, two);
        Require(a != null && b != null && a.Option == one && b.Option == two,
            $"hand-offs: a file two options share is the one of the tile's own option ({a?.Option.Serialize()}, {b?.Option.Serialize()})");
        Require(ItemFileNodes.Find(graph, roots, TopModel, two)?.Option == two, "hand-offs: a game path finds the file too (a material's)");
    }

    private static void HandoffNodeNotInItem(string root)
    {
        var (read, graph, _) = Mod(root, "handoff-other");
        var roots = read.RootsByItem[read.Items[0].Key];
        var sound = Path.Combine(root, "handoff-other", Sound.Replace('/', Path.DirectorySeparatorChar));
        var model = graph.Nodes.Values.First(n => n.GamePath == TopModel && n.Origin == OriginKind.ModFile).DiskPath;
        Require(ItemFileNodes.Find(graph, roots, sound, null) == null && ItemFileNodes.Find(graph, roots, "", null) == null,
            "hand-offs: a file outside the item's entries offers none");
        Require(ItemFileNodes.Find(graph, roots, model, null)?.GamePath == TopModel, "hand-offs: the item's own model is found by its disk path");
    }

    /// <summary>A model two combinations of a Combining group share: the tile's place keeps its combination, so the hand-off opens that one's file.</summary>
    private static void HandoffCombiningPlace(string root)
    {
        var mod = new ModItemReaderScenarios.TestMod(root, "handoff-combining");
        var containers = new JArray(Enumerable.Range(0, 4).Select(_ => new JObject { ["Files"] = new JObject() }));
        mod.AddGroup(new JObject
        {
            ["Name"] = "Combo",
            ["Type"] = "Combining",
            ["Options"] = new JArray(new JObject { ["Name"] = "X" }, new JObject { ["Name"] = "Y" }),
            ["Containers"] = containers,
        });
        var mdl = ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]);
        mod.File(TopModel, mdl, (JObject)containers[2], rel: "shared/top.mdl")
           .File(TopModel, mdl, (JObject)containers[1], rel: "shared/top.mdl");
        var (read, graph, _) = mod.Open();

        var item  = read.Items.Single();
        var model = item.Models.First(m => m.SourcePath.Length > 0);
        var place = ItemFileNodes.Place(item, model: model);
        var own   = read.Ids.OptionOf(place);
        var node  = ItemFileNodes.Find(graph, read.RootsByItem[item.Key], model.SourcePath, own);
        Require(own is { IsDefault: false } && node?.Option == own,
            $"hand-offs: a Combining combination keeps its place, and the hand-off opens its file ({place}, {own?.Serialize()}, {node?.Option.Serialize()})");
    }
}
