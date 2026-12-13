using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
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
        Scenarios.Run(() => DraftPartsGroups(root));
        Scenarios.Run(PartsGroupCacheRefresh);
        Scenarios.Run(PartsSelectionFollows);
        Scenarios.Run(() => LivePartsGroups(root));
        Scenarios.Run(PartsModWindowRules);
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

    // ── Parts groups ─────────────────────────────────────────────────────────

    private static readonly Guid TopPartsId  = new("3f6b2c1e-8a47-4d95-b0e3-5c9d17a4e862");
    private static readonly Guid CoatPartsId = new("a1d4e7f2-6c38-4b0a-9e51-2f7c8b3d6a94");
    private static readonly Guid RingPartsId = new("c8e2a5b9-1f64-4d73-8a0c-9b6e3f1d2c57");

    private static PartsGroupView PartsView(Guid id, string name, bool leftOut = false, PartsProblem problem = PartsProblem.None)
        => new(id, EquipSlot.Body, 6000, [1u], "Top", name, name,
            [new PartView('a', "atr_tv_a", "A", true), new PartView('c', "atr_tv_c", "Jacket", false)], leftOut, problem, [], []);

    /// <summary>By option, after the draft's own groups: one group row per Parts group, with a row per part while the group is made.</summary>
    private static void DraftPartsGroups(string root)
    {
        var item = Mod(root, "draft-parts").Read.Items.Single();
        var a = new PackGroup { Name = "A", Options = { new PackOption { Name = "A1" } } };
        var made = PartsView(TopPartsId, "Top Parts");
        var leftOut = PartsView(CoatPartsId, "Coat Parts", leftOut: true);
        var refused = PartsView(RingPartsId, "Ring Parts", problem: PartsProblem.InOption);
        List<ContentsRow> Rows(bool byOption, string filter, ContentsFolding folding)
            => ContentsRows.Draft([item], [a], _ => PackPlace.Default, byOption, filter, folding, [made, leftOut, refused]);

        var rows = Rows(true, "", new ContentsFolding());
        Require(Kinds(rows) == "Place0 Item1 Group0 Place1 Group0 Part1 Part1 Group0 Group0",
            $"contents rows: the Parts groups follow the draft's groups, a made one with its parts ({Kinds(rows)})");
        Require(ReferenceEquals(rows[4].Group?.Parts, made) && rows[4].Group is { Name: "Top Parts", Pack: null, Mod: null, WhyNoOption: not null }
                && rows[5].Part == made.Parts[0] && rows[6].Part == made.Parts[1] && rows[5].Group == rows[4].Group,
            "contents rows: a Parts group row carries its view and takes no option; its part rows carry their part and group");
        Require(ReferenceEquals(rows[7].Group?.Parts, leftOut) && ReferenceEquals(rows[8].Group?.Parts, refused),
            "contents rows: a group left out or not added is listed without its parts");

        var folding = new ContentsFolding();
        folding.Toggle(ContentsFolding.GroupKey(ContentsRows.PartsGroup(made)));
        Require(Kinds(Rows(true, "", folding)) == "Place0 Item1 Group0 Place1 Group0 Group0 Group0", "contents rows: a folded Parts group hides its parts");
        Require(Kinds(Rows(true, "top parts", folding)) == "Place0 Group0 Part1 Part1", "contents rows: a filter shows a folded Parts group's parts, as any group's");

        Require(Kinds(Rows(false, "", new ContentsFolding())) == "Item0", "contents rows: item by item lists no Parts groups");

        var jacket = Rows(true, "jacket", new ContentsFolding());
        Require(Kinds(jacket) == "Place0 Group0 Part1" && jacket[2].Part?.Letter == 'c',
            $"contents rows: a part's name in the filter keeps its group and that part ({Kinds(jacket)})");
        var coat = Rows(true, "coat", new ContentsFolding());
        Require(Kinds(coat) == "Place0 Group0" && ReferenceEquals(coat[1].Group?.Parts, leftOut), "contents rows: a group's name in the filter keeps it");
    }

    /// <summary>The views are made once per revision, and again when the part tags on disk change, read at most every few seconds.</summary>
    private static void PartsGroupCacheRefresh()
    {
        var clock = TimeSpan.Zero;
        var cache = new PartsGroupCache(() => clock);
        int takes = 0, stamp = 1;
        IReadOnlyList<PartsGroupView> Take()
        {
            takes++;
            return [PartsView(TopPartsId, "Top Parts")];
        }

        cache.Get(1, Take, () => stamp);
        cache.Get(1, Take, () => stamp);
        Require(takes == 1 && cache.Views.Count == 1 && cache.Find(TopPartsId) != null && cache.Find(CoatPartsId) == null,
            $"parts cache: made once per revision ({takes})");
        cache.Get(2, Take, () => stamp);
        Require(takes == 2, "parts cache: a new revision makes them again");

        stamp = 2;
        clock += TimeSpan.FromSeconds(1);
        cache.Get(2, Take, () => stamp);
        Require(takes == 2, "parts cache: the tags on disk are not read again within a few seconds");
        clock += PartsGroupCache.RecheckEvery;
        cache.Get(2, Take, () => stamp);
        Require(takes == 3, "parts cache: a model re-exported with other tags makes them again");
        clock += PartsGroupCache.RecheckEvery;
        cache.Get(2, Take, () => stamp);
        Require(takes == 3, "parts cache: tags still the same keep them");

        IReadOnlyList<PartsGroupView> Fail()
        {
            takes++;
            throw new InvalidOperationException("no game data");
        }
        cache.Get(3, Fail, () => stamp);
        clock += PartsGroupCache.RecheckEvery;
        cache.Get(3, Fail, () => stamp);
        Require(takes == 4 && cache.Views.Count == 0 && cache.Failure is InvalidOperationException,
            "parts cache: a failure lists none and isn't tried again until the next revision");
        cache.Get(4, Take, () => stamp);
        Require(takes == 5 && cache.Views.Count == 1 && cache.Failure == null, "parts cache: the next revision makes them again");
    }

    private static PortItem PartsItem(uint key, string name)
    {
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = key, Name = name, ModelId = 6000, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Male, SourcePath = $@"C:\made\up\{key}.mdl" });
        return item;
    }

    /// <summary>An item's request as far as its Parts group goes, as <see cref="PortSession.ItemRequest"/> makes it.</summary>
    private static ItemBuildRequest PartsRequest(PortItem item) => new()
    {
        Option             = item.Meta.Option ?? PackPlace.Default,
        Subject            = item.Subject,
        Models             = item.Models.Select(m => m.Clone()).ToList(),
        Materials          = [],
        ModelMaterialSlots = [],
        NativeRaces        = [],
        ImcOverrides       = [new ModImcOverride
        {
            Slot = EquipSlot.Body, SetId = 6000, Variant = 1, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        }],
        PartAttributes     = ["atr_tv_a", "atr_tv_c"],
        Parts              = item.Meta.Parts,
    };

    /// <summary>A Parts group or one of its parts stays selected while its view is there, also over an undo; once the view is gone nothing is.</summary>
    private static void PartsSelectionFollows()
    {
        var store = new DraftStore(new StudioSettings(), () => { });
        var top = PartsItem(1, "Top");
        var dyed = PartsItem(7, "Dyed Top");
        store.Add(top.Key);
        store.Add(dyed.Key);
        store.Save([top, dyed], string.Empty, string.Empty);
        var session = new PortSession(null!, store) { PartsRequestForRegression = PartsRequest };
        session.KeepUndo();
        session.Items.Add(store.Restore(top.Subject, out _));
        session.Items.Add(store.Restore(dyed.Subject, out _));
        session.SettleUndo();

        var view = session.PartsGroups().Single();
        var group = Target.ForPackGroup(view.Id);
        var part = group with { Index = 1 };
        Require(view.Items.SequenceEqual([1u, 7u]) && PartsGroupViews.Made(view) && session.PartsItems(view).Count == 2 && session.FindPartsGroup(view.Id) == view,
            "parts selection: the session lists the model's Parts group with both items");

        session.Focus(part);
        session.PartsGroups();
        Require(session.Selection == part, $"parts selection: a part of a Parts group stays selected ({session.Selection})");

        PartsGroupViews.SetLeftOut(session.PartsItems(view), view, true);
        session.MarkDirty();
        session.TickUndo(activeItem: 0);
        Require(session.PartsGroups().Single().LeftOut && session.Selection == group,
            $"parts selection: a part of a group left out falls back to its group ({session.Selection})");

        session.Undo();
        session.TickUndo(activeItem: 0);
        Require(session.Selection == group, $"parts selection: an undo keeps the Parts group selected ({session.Selection})");
        Require(session.PartsGroups().Single() is { LeftOut: false } && session.Selection == group,
            "parts selection: and it stays once the views are made again");

        var colour = session.AddGroup("Colour", multi: false);
        session.Focus(Target.ForPackGroup(colour.Id));
        session.PartsGroups();
        Require(session.Selection == Target.ForPackGroup(colour.Id), "parts selection: a draft group's selection is left alone");

        session.Focus(group);
        session.RemoveItem(dyed.Key, tell: false);
        Require(session.PartsGroups().Count == 1 && session.Selection == group, "parts selection: the group stays while an item of its model is left");
        session.RemoveItem(top.Key, tell: false);
        Require(session.PartsGroups().Count == 0 && session.Selection == null,
            $"parts selection: once its view is gone nothing is selected, as for a removed group ({session.Selection})");
    }

    /// <summary>
    /// An open mod by option: its Parts group made here is its own group row, with the parts in place of the note; a Parts
    /// group it does not have yet follows the mod's groups, as in the build window; the mod's other Imc groups are as before.
    /// </summary>
    private static void LivePartsGroups(string root)
    {
        var made = PartToggleGroups.IdFor(EquipSlot.Body, 6000);
        var mod = new ModItemReaderScenarios.TestMod(root, "live-parts");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
           .File(TopNormal, ModCheckFixtures.Tex());
        mod.ImcGroup("Top Bits", 6000, "Body", 1, 4)["Id"] = made.ToString();
        mod.ImcGroup("Other parts", 7000, "Body", 1, 2);
        var (read, graph, meta) = mod.Open();

        var inMod = PartsView(made, "Top Bits");
        var notYet = PartsView(CoatPartsId, "Coat Parts");
        var leftOut = PartsView(RingPartsId, "Ring Parts", leftOut: true);
        List<ContentsRow> Rows(string filter, ContentsFolding folding, IReadOnlyList<PartsGroupView>? parts)
            => ContentsRows.Live(read.Items, read, reading: false, graph, meta, byOption: true, filter, folding, parts);

        var rows = Rows("", new ContentsFolding(), [inMod, notYet, leftOut]);
        Require(Kinds(rows) == "Place0 Item1 Group0 Part1 Part1 Group0 Note1 Group0 Part1 Part1 Group0",
            $"contents rows: the mod's Parts group lists its parts, one not in the mod yet follows the mod's groups ({Kinds(rows)})");
        Require(rows[2].Group is { Name: "Top Bits", Type: ModGroupType.Imc, Mod: not null } own && ReferenceEquals(own.Parts, inMod)
                && string.Equals(own.Key, made.ToString(), StringComparison.OrdinalIgnoreCase) && rows[3].Part == inMod.Parts[0] && rows[3].Group == own,
            "contents rows: the mod's Parts group row is the mod's group, with its view, and its part rows carry their part");
        Require(rows[5].Group is { Name: "Other parts", Parts: null } && ReferenceEquals(rows[7].Group?.Parts, notYet) && rows[7].Group!.Mod == null
                && ReferenceEquals(rows[10].Group?.Parts, leftOut),
            "contents rows: the mod's other Imc group is listed as before, and the groups not in the mod carry their view alone");

        var folding = new ContentsFolding();
        folding.Toggle(ContentsFolding.GroupKey(rows[2].Group!));
        Require(Kinds(Rows("", folding, [inMod, notYet, leftOut])) == "Place0 Item1 Group0 Group0 Note1 Group0 Part1 Part1 Group0",
            "contents rows: a folded Parts group of the mod hides its parts");
        Require(Kinds(Rows("jacket", new ContentsFolding(), [inMod, notYet, leftOut])) == "Group0 Part1 Group0 Part1",
            $"contents rows: a part's name in the filter keeps its group and that part ({Kinds(Rows("jacket", new ContentsFolding(), [inMod, notYet, leftOut]))})");

        var none = Rows("", new ContentsFolding(), null);
        Require(Kinds(none) == "Place0 Item1 Group0 Note1 Group0 Note1" && none[2].Group?.Parts == null,
            "contents rows: without views the mod's Parts group is listed as any Imc group");
    }

    /// <summary>
    /// In a mod window: a gear model whose toggle group is the mod's own gets no Parts group, the other names the mod's
    /// groups have are taken, and the views are made again when the mod changes. A group taken out of the mod leaves the
    /// items of its model with it left out.
    /// </summary>
    private static void PartsModWindowRules()
    {
        var store = new DraftStore(new StudioSettings(), () => { });
        var top = PartsItem(1, "Top");
        var coat = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 8, Name = "Coat", ModelId = 6001, Slot = EquipSlot.Body }));
        coat.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Male, SourcePath = @"C:\made\up\8.mdl" });
        int stamp = 1;
        var session = new PortSession(null!, store)
        {
            PartsRequestForRegression = PartsRequest,
            PartsRules = new PartsGroupRules(() => ["Top Parts"], _ => false, key => key == 8, () => stamp),
        };
        session.Items.Add(top);
        session.Items.Add(coat);

        var views = session.PartsGroups();
        Require(views.Count == 1 && views[0] is { Name: "Top Parts (2)", DefaultName: "Top Parts (2)" } && views[0].Items.SequenceEqual([1u]),
            $"parts rules: the model with a toggle group of the mod's own gets none, and the names the mod has are taken ({string.Join(", ", views.Select(v => v.Name))})");
        session.PartsGroups();
        stamp = 2;
        Require(!ReferenceEquals(session.PartsGroups(), views), "parts rules: the views are made again when the mod changes");

        Require(!session.LeaveOutParts([Guid.NewGuid().ToString()]) && top.Meta.Parts == null, "parts rules: another group taken out leaves nothing out");
        top.Meta.Parts = new PartToggleSetup { Name = "Top Bits" };
        Require(session.LeaveOutParts([PartToggleGroups.IdFor(EquipSlot.Body, 6000).ToString().ToUpperInvariant()])
                && top.Meta.Parts is { LeftOut: true, Name: "", Parts.Count: 0 } && coat.Meta.Parts == null && session.PartsGroups()[0].LeftOut,
            "parts rules: the Parts group taken out of the mod is left out for the items of its model, as a read of the mod says");
    }
}
