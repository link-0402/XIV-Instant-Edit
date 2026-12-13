using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The build window's Files view: every file Build will write, predicted without writing any
/// (<see cref="BuildFilePlan"/>), is what a real build writes, at the same places and paths.
/// </summary>
internal static class BuildFilesScenarios
{
    private static readonly GameDataService.GameItem TopItem    = new() { RowId = 11, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body };
    private static readonly GameDataService.GameItem VestItem   = new() { RowId = 12, Name = "Vest", ModelId = 6000, Slot = EquipSlot.Body };
    private static readonly GameDataService.GameItem GlovesItem = new() { RowId = 13, Name = "Gloves", ModelId = 6002, Slot = EquipSlot.Hands };
    private static readonly GameDataService.GameItem RobeItem   = new() { RowId = 14, Name = "Robe", ModelId = 6004, Slot = EquipSlot.Body };
    private static readonly GameDataService.GameItem BootsItem  = new() { RowId = 15, Name = "Boots", ModelId = 6005, Slot = EquipSlot.Feet };
    private static readonly GameDataService.GameItem CapeItem   = new() { RowId = 16, Name = "Cape", ModelId = 6003, Slot = EquipSlot.Body };
    private static readonly AnimationTarget DanceTarget = new(AnimationSubject.EmoteTag | 901, "Test Dance", 0, "/testdance",
        [new AnimationTimelineRef(1, "emote/test_dance", "Loop", true, null)]);
    private static readonly uint DanceKey = new AnimationSubject(DanceTarget).Key;
    private static readonly RaceGender HyurM   = new(PlayerRace.Midlander, PlayerGender.Male);
    private static readonly RaceGender HyurF   = new(PlayerRace.Midlander, PlayerGender.Female);
    private static readonly RaceGender ElezenM = new(PlayerRace.Elezen, PlayerGender.Male);

    private const ushort Bc7 = 0x6432, Bc3 = 0x3431;
    private const string TopModel   = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const string ElezenTop  = "chara/equipment/e6000/model/c0501e6000_top.mdl";
    private const string EffectPath = "chara/equipment/e6000/vfx/eff/ve0001.avfx";
    private const string EffectTex  = "vfx/test/texture/glow_t.atex";

    private static readonly Guid ColourGroup = Guid.Parse("3e7b91c4-58a2-4d0f-b6e1-9a20c4f7d301");
    private static readonly Guid ColourRed   = Guid.Parse("3e7b91c4-58a2-4d0f-b6e1-9a20c4f7d302");
    private static readonly Guid ColourBlue  = Guid.Parse("3e7b91c4-58a2-4d0f-b6e1-9a20c4f7d303");
    private static readonly Guid GoneGroup   = Guid.Parse("71d0a5e8-2c4b-4f9a-8e37-b5c1d6f2a401");
    private static readonly Guid GoneOption  = Guid.Parse("71d0a5e8-2c4b-4f9a-8e37-b5c1d6f2a402");
    private static readonly Guid CutGroup    = Guid.Parse("c4a81f37-6e2d-4b90-a5c3-1d7e9f0b2601");
    private static readonly Guid CutLong     = Guid.Parse("c4a81f37-6e2d-4b90-a5c3-1d7e9f0b2602");
    private static readonly Guid CutShort    = Guid.Parse("c4a81f37-6e2d-4b90-a5c3-1d7e9f0b2603");

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-build-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RouteProof(root);
            await Parity(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    // ── Which wires the Files view draws ─────────────────────────────────────

    /// <summary>
    /// Whether a graph built from the plan's recipes alone, as the mod window's unsaved item edits are, links a model
    /// made from a .mdl to its preset material and that to its .png texture; and what it does with a model made from
    /// the game's, a slot with no image and the item's effect.
    /// </summary>
    private static void RouteProof(string root)
    {
        var sources = Path.Combine(root, "Route Sources");
        Directory.CreateDirectory(sources);
        var model = Path.Combine(sources, "top.mdl");
        File.WriteAllBytes(model, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var diffuse = Path.Combine(sources, "top_d.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(16, 16, new(200, 80, 80, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, diffuse);

        var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), "mt_c0101e6000_top_a");
        material.Option = PackPlace.Default;
        foreach (var tex in material.Textures)
            tex.Option = PackPlace.Default;   // the normal, the mask and the index keep no image
        Slot(material, TextureType.Diffuse).SourcePath = diffuse;
        var item = new ItemBuildRequest
        {
            Option              = PackPlace.Default,
            Subject             = new GearSubject(TopItem),
            Models              =
            [
                new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default },
                new() { Race = ElezenM.Race, Gender = ElezenM.Gender, UseDummy = true, Option = PackPlace.Default },
            ],
            Materials           = [material],
            ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
            NativeRaces         = [HyurM, ElezenM],
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM, [ElezenM.RaceCode] = HyurM },
            DummyBasePaths      = new Dictionary<string, string> { [ElezenM.RaceCode] = ElezenTop },
            Effect              = new ItemEffectBuild { Number = 1, GamePath = EffectPath, SourcePath = model },
        };
        var compile = LiveCompiler.Compile(item, new LiveCompileInputs { OptionOf = p => OptionRef.Parse(p), PresetPath = MaterialPresetLibrary.FindPresetPath });
        var graph = ResourceGraphBuilder.Build(new GraphInput { Folder = Path.Combine(root, "Route Mod"), Files = [], Swaps = [], Replacements = compile.Files.Values.ToList() },
            new ModFileFactsCache(), new FakeVanillaFiles(), CancellationToken.None);

        ResourceNode? Node(string gamePath) => graph.Nodes.Values.FirstOrDefault(n => n.Origin == OriginKind.Added && PathNormalizer.SameGamePath(n.GamePath, gamePath));
        IEnumerable<ResourceNode> Children(ResourceNode? node) => node?.Children.Select(link => link.Node) ?? [];
        var subject = new GearSubject(TopItem);
        var materialPath = subject.MaterialGamePath(subject.MaterialNameFor(material.Name, HyurM), HyurM);
        var diffusePath = subject.TextureGamePath(MaterialNaming.ComposeTextureName(material.Name, Slot(material, TextureType.Diffuse).Postfix));

        var mtrl = Node(materialPath);
        Require(Children(Node(TopModel)).Contains(mtrl) && mtrl != null && Children(mtrl).Any(t => PathNormalizer.SameGamePath(t.GamePath, diffusePath) && t.Origin == OriginKind.Added),
            "route: the graph of the recipes links the .mdl's model to its preset material and that to its .png");
        bool dummyLinked = Children(Node(ElezenTop)).Contains(mtrl);
        bool effectLinked = Children(Node(TopModel)).Any(c => PathNormalizer.SameGamePath(c.GamePath, EffectPath));
        int invented = Children(mtrl).Count(t => t.Origin == OriginKind.Added && !compile.Files.Values.Any(r => PathNormalizer.SameGamePath(r.GamePath, t.GamePath)));
        // Why the Files view wires from the requests instead: the graph misses these.
        Require(!dummyLinked && !effectLinked && invented > 0,
            $"route: the graph of the recipes alone leaves the model made from the game's and the effect unlinked, and adds textures no file is made for (dummy {dummyLinked}, effect {effectLinked}, made up {invented})");
    }

    // ── Parity with a real build ─────────────────────────────────────────────

    /// <summary>
    /// A pack built through a real build and planned: the planned files Build writes are meta.json's entries, place,
    /// game path and path in the mod each; the file whose source is missing is planned as skipped and is not in
    /// meta.json; identical placeholders are one file; a material path two items write is the first one's; a race
    /// with an empty row still gets its gender's material copies; an item whose option is gone goes into the default files.
    /// </summary>
    private static async Task Parity(string root)
    {
        var (items, groups, mod, noEffect) = await BuildPack(root);
        var meta = PenumbraModMeta.Load(mod);
        var plan = BuildFilePlan.Plan(items, groups, MaterialPresetLibrary.FindPresetPath);

        static string Key(OptionRef option, string gamePath, string rel) => $"{WriteConflict.KeyFor(option, gamePath)}|{PathNormalizer.RelKey(rel)}";
        var written = meta.AllFiles().Select(f => Key(f.Option, f.GamePath, f.RelPath)).ToHashSet(StringComparer.Ordinal);
        var planned = plan.Where(f => f.Skip == null).Select(f => Key(OptionRef.Parse(f.Place), f.GamePath, f.Rel)).ToHashSet(StringComparer.Ordinal);
        Require(planned.SetEquals(written),
            $"parity: the planned files are what the build wrote (not planned: {string.Join(", ", written.Except(planned))}; not written: {string.Join(", ", planned.Except(written))})");

        var top = new GearSubject(TopItem);
        var gone = plan.Where(f => f.Skip != null).ToList();
        Require(gone.Any(f => f.Part.Kind == TargetKind.Texture && f.Source == "gone_n.tex")
                && gone.All(f => !meta.AllFiles().Any(w => w.Option == OptionRef.Parse(f.Place) && PathNormalizer.SameGamePath(w.GamePath, f.GamePath))),
            $"parity: the files whose source is missing are planned as skipped, and the build has no entry for them ({string.Join(", ", gone.Select(f => f.GamePath))})");

        // A material made dyeable: its normal takes the diffuse's alpha, so it is not one file with the plain placeholder
        // normal of the next material; and the one whose diffuse is gone fails what it makes.
        PlannedFile? Part(string name) => plan.SingleOrDefault(f => f.Item == RobeItem.RowId && f.PartName == name);
        var alphaNormal = Part("mt_c0101e6004_rob_a, Normal");
        var plainNormal = Part("mt_c0101e6004_rob_b, Normal");
        Require(alphaNormal is { SameFile: null, Skip: null, Sub: "Alpha from robe_d.png" } && plainNormal is { SameFile: null, Skip: null }
                && plainNormal.Rel != alphaNormal.Rel,
            $"parity: a dyeable material's normal takes its diffuse's alpha, and the same placeholder normal elsewhere is a file of its own ({alphaNormal?.Sub}, {plainNormal?.SameFile?.GamePath})");
        var goneDiffuse = plan.Where(f => f.Item == RobeItem.RowId && f.PartName.StartsWith("mt_c0101e6004_rob_c", StringComparison.Ordinal)).ToList();
        Require(goneDiffuse.Count == 4 && goneDiffuse.All(f => f.Skip?.EndsWith("Build skips this file", StringComparison.Ordinal) == true)
                && goneDiffuse.Single(f => f.PartName.EndsWith(", Normal")).Skip!.StartsWith("gone_d.png ", StringComparison.Ordinal),
            $"parity: a dyeable diffuse that is gone skips what is made from it (index, shaded mask, normal) and so the material ({string.Join(", ", goneDiffuse.Select(f => $"{f.PartName}: {f.Skip}"))})");

        // An effect's other file the build skips for one item is still written for the next.
        Require(plan.Where(f => PathNormalizer.SameGamePath(f.GamePath, EffectTex)).ToList() is [{ Skip: null } effectTexture] && effectTexture.Item == TopItem.RowId,
            "parity: an effect's file the cape is missing is the top's, written");

        // Model variants under their own names, and an animation in its option.
        var boots = plan.Where(f => f.Item == BootsItem.RowId && f.Part.Kind == TargetKind.Model).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        Require(boots.Select(f => f.Rel).SequenceEqual(["modelvariants/0101_long.mdl", "modelvariants/0101_short.mdl"])
                && boots.Select(f => f.Place).ToHashSet().SetEquals([PackPlace.Of(CutGroup, CutLong), PackPlace.Of(CutGroup, CutShort)]),
            $"parity: model variants go under their own names into their options ({string.Join(", ", boots.Select(f => f.Rel))})");
        var dance = plan.Where(f => f.Item == DanceKey).ToList();
        Require(dance.Count == 2 && dance.All(f => f.Place == Red) && dance.Count(f => f.Skip != null) == 1 && dance.Any(f => f is { Skip: null, Sub: "dance.pap" }),
            $"parity: an animation's files go into its option, the one whose file is gone skipped ({string.Join(", ", dance.Select(f => $"{f.Rel}: {f.Skip}"))})");

        var shared = plan.Where(f => f.SameFile != null).ToList();
        Require(shared.Count >= 2 && shared.All(f => f.Rel == f.SameFile!.Rel && f.Source.StartsWith("Placeholder", StringComparison.Ordinal))
                && shared.Any(f => f.Item == GlovesItem.RowId && f.SameFile!.Item == TopItem.RowId),
            $"parity: identical placeholders are one file, across items too ({string.Join(", ", shared.Select(f => $"{Path.GetFileName(f.GamePath)} → {f.Rel}"))})");

        var vestMaterial = PathNormalizer.GamePath(top.MaterialGamePath(top.MaterialNameFor("mt_c0101e6000_top_a", HyurM), HyurM));
        var atVest = plan.Where(f => PathNormalizer.SameGamePath(f.GamePath, vestMaterial)).ToList();
        Require(atVest.Count == 1 && atVest[0].Item == TopItem.RowId, "parity: the material path the top and the vest both write is the top's, written once");

        var female = PathNormalizer.GamePath(top.MaterialGamePath(top.MaterialNameFor("mt_c0101e6000_top_a", HyurF), HyurF));
        Require(plan.Any(f => PathNormalizer.SameGamePath(f.GamePath, female) && f.Skip == null),
            $"parity: the female race with an empty row still gets its material copies ({female})");
        Require(plan.Where(f => f.Item == GlovesItem.RowId).All(f => f.Place.Length == 0) && plan.Any(f => f.Item == GlovesItem.RowId),
            "parity: the gloves, whose option is gone, go into the default files");
        Require(plan.Any(f => f.Part.Kind == TargetKind.Model && f.Place == PackPlace.Of(ColourGroup, ColourBlue) && f.Source == BuildFilePlan.MadeByBuild)
                && plan.Count(f => f.Rel.StartsWith("variants/", StringComparison.Ordinal)) == 2
                && plan.Any(f => f.Part.Kind == TargetKind.Effect && PathNormalizer.SameGamePath(f.GamePath, EffectTex)),
            "parity: the dummy model goes into its option, the variant slot is two files, and the effect's texture is planned");

        FilesView(items, groups, plan, noEffect);
        Picks(plan);
        Inspector(plan);
        State(items, groups);
        Empty();
    }

    // ── The Files view of the plan ───────────────────────────────────────────

    private static readonly string Blue = PackPlace.Of(ColourGroup, ColourBlue);
    private static readonly string Red  = PackPlace.Of(ColourGroup, ColourRed);

    private static NodePlace PlaceOf(string place) => new("opt:" + place, Label(place), place.Length == 0 ? "Default files" : place);
    private static string Label(string place) => place.Length == 0 ? "Default files" : "Colour › " + (place == Blue ? "Blue" : "Red");

    private static PlannedFile FileOf(NodeCard card) => (PlannedFile)card.Tag!;

    private static NodeCard? CardAt(NodeScene scene, string place, string gamePath)
        => scene.Cards.FirstOrDefault(c => FileOf(c).Place == place && PathNormalizer.SameGamePath(FileOf(c).GamePath, gamePath));

    /// <summary>The top's first material and its normal, as nodes.</summary>
    private static (NodeCard? Material, NodeCard? Normal) TopA(NodeScene scene)
    {
        var top = new GearSubject(TopItem);
        var material = CardAt(scene, PackPlace.Default, top.MaterialGamePath(top.MaterialNameFor("mt_c0101e6000_top_a", HyurM), HyurM));
        var normal = scene.Cards.FirstOrDefault(c => FileOf(c) is { Item: var item, Part: { Kind: TargetKind.Texture, Index: 0 } part }
            && item == TopItem.RowId && FileOf(c).PartName.EndsWith(", Normal", StringComparison.Ordinal) && part.SubIndex >= 0);
        return (material, normal);
    }

    /// <summary>
    /// The scene of the plan: a node per place and game path naming its place, the placeholders written as one file a
    /// node each, the file Build skips a missing node, nothing taking a wire; the words under the names; the wires a
    /// model, a material and an effect lead by; and with the item's effect off, no effect at all.
    /// </summary>
    private static void FilesView(List<ItemBuildRequest> items, List<PackGroup> groups, List<PlannedFile> plan, ItemBuildRequest noEffect)
    {
        var scene = FileSceneBuilder.ForDraft(plan, PlaceOf);
        var cards = scene.Cards;
        Require(scene.Kind == NodeSceneKind.Files && scene.Draft && cards.Count == plan.Count
                && cards.Select(c => (FileOf(c).Place, PathNormalizer.GamePath(FileOf(c).GamePath))).Distinct().Count() == cards.Count
                && cards.All(c => c.UsedBy is [{ } used] && used.Key == "opt:" + FileOf(c).Place),
            $"files view: one node per place and game path, each naming its place ({cards.Count} nodes, {plan.Count} files)");
        var deduped = cards.Where(c => FileOf(c).SameFile != null).ToList();
        Require(deduped.Count >= 2 && deduped.Select(c => c.Id).Distinct().Count() == deduped.Count
                && deduped.All(c => CardAt(scene, FileOf(c).SameFile!.Place, FileOf(c).SameFile!.GamePath) is { } first && first.Id != c.Id),
            $"files view: placeholders written as one file stay a node each, beside the one they share ({deduped.Count})");
        var skipped = cards.Where(c => FileOf(c).Skip != null).ToList();
        Require(skipped.Count > 0 && skipped.All(c => c.Origin == NodeOrigin.Missing && FileOf(c).Skip!.EndsWith("Build skips this file", StringComparison.Ordinal))
                && cards.Except(skipped).All(c => c.Origin == NodeOrigin.Here),
            "files view: the file Build skips is a missing node carrying why, the rest are the pack's own");
        Require(cards.All(c => c.RefusesWire && c.Sockets.All(s => s.Takes == null && !s.Placeholder && s.Blocked == null)),
            "files view: no node takes a wire, and no row starts one");

        var model = CardAt(scene, PackPlace.Default, TopModel);
        var (material, normal) = TopA(scene);
        var placeholder = cards.FirstOrDefault(c => FileOf(c).Source.StartsWith("Placeholder", StringComparison.Ordinal));
        var variant = cards.FirstOrDefault(c => FileOf(c).Place == Blue && FileOf(c).Part.Kind == TargetKind.Texture);
        Require(model?.Sub == HyurM.DisplayName && material?.Sub.EndsWith(" preset", StringComparison.Ordinal) == true && normal?.Sub == "normal.tex"
                && variant?.Sub == "blue.tex" && placeholder?.Sub.StartsWith("Placeholder · ", StringComparison.Ordinal) == true
                && placeholder.Sub.Length > "Placeholder · ".Length,
            $"files view: under the names, a model's race, a material's preset, a texture's file or placeholder colour ({model?.Sub}; {material?.Sub}; {normal?.Sub}; {variant?.Sub}; {placeholder?.Sub})");

        var effect = CardAt(scene, PackPlace.Default, EffectPath);
        var effectTexture = CardAt(scene, PackPlace.Default, EffectTex);
        var dummy = cards.FirstOrDefault(c => FileOf(c).Place == Blue && FileOf(c).Part.Kind == TargetKind.Model && PathNormalizer.SameGamePath(FileOf(c).GamePath, ElezenTop));
        Require(model != null && material != null && normal != null && effect != null && effectTexture != null && dummy != null
                && model.Sockets.Any(s => s.To.Contains(material.Id)) && dummy.Sockets.Any(s => s.To.Contains(material.Id))
                && model.Sockets.Any(s => s.Label == "Effect" && s.To.SequenceEqual([effect.Id]))
                && material.Sockets.Any(s => s.To.Contains(normal.Id)) && effect.Sockets.Any(s => s.To.Contains(effectTexture.Id))
                && !scene.Tops.Contains(material.Id) && !scene.Tops.Contains(effectTexture.Id) && scene.Tops.Contains(model.Id),
            "files view: a model leads to its materials and its item's effect, the model made from the game's too; a material to its textures; the effect to its file ("
            + string.Join("; ", new[] { model, dummy, material, effect }.Select(c => c == null ? "none" : $"{c.Title}: {string.Join(", ", c.Sockets.Select(s => $"{s.Label}→{string.Join("+", s.To.Select(id => scene.Find(id)?.Title))}"))}")) + ")");
        var blueDiffuse = variant != null && material != null ? material.Sockets.Where(s => s.To.Contains(variant.Id)).ToList() : [];
        var topB = cards.FirstOrDefault(c => FileOf(c) is { Item: var i, Part.Kind: TargetKind.Material } f && i == TopItem.RowId && f.PartName == "mt_c0101e6000_top_b" && f.Place.Length == 0);
        Require(blueDiffuse.Count == 0 && topB?.Sockets.Any(s => s.To.Contains(variant!.Id) && s.To.Count == 2) == true,
            "files view: a material in the default files leads to its texture in every option that has one");

        var off = BuildFilePlan.Plan(items.Select(i => i.Subject.Key == TopItem.RowId ? noEffect : i).ToList(), groups, MaterialPresetLibrary.FindPresetPath);
        var offScene = FileSceneBuilder.ForDraft(off, PlaceOf);
        Require(off.Count > 0 && !off.Any(f => f.Item == TopItem.RowId && f.Part.Kind == TargetKind.Effect)
                && offScene.Cards.Where(c => FileOf(c).Item == TopItem.RowId).All(c => c.Sockets.All(s => s.Label != "Effect")),
            "files view: with the item's effect off, there is no effect node and no Effect row");
    }

    /// <summary>What a pick on the left marks: an item's files, an option's, a group's options', the default files' only lit.</summary>
    private static void Picks(List<PlannedFile> plan)
    {
        HashSet<string> Marked(FilePick pick) => FileSceneBuilder.ForDraft(plan, PlaceOf, pick).Cards.Where(c => c.Marked).Select(c => c.Id).ToHashSet();
        HashSet<string> Ids(Func<PlannedFile, bool> which) => plan.Where(which).Select(FileSceneBuilder.IdOf).ToHashSet();

        var item = FilePick.ForBuildItem(GlovesItem.RowId, plan);
        var place = FilePick.ForBuildPlace(Blue, plan, PlaceOf);
        var group = FilePick.ForBuildGroup(ColourGroup, plan, PlaceOf);
        var defaults = FilePick.ForBuildPlace(PackPlace.Default, plan, PlaceOf);
        Require(item.Leads && Ids(f => f.Item == GlovesItem.RowId) is { Count: > 0 } gloves && Marked(item).SetEquals(gloves),
            "picks: an item marks exactly its files");
        Require(place.Leads && Ids(f => f.Place == Blue) is { Count: > 0 } blue && Marked(place).SetEquals(blue) && place.Places.SetEquals(["opt:" + Blue]),
            "picks: an option marks its own files and lights its rows");
        Require(group.Leads && Ids(f => f.Place == Red).Count > 0 && Marked(group).SetEquals(Ids(f => f.Place == Blue || f.Place == Red))
                && group.Places.SetEquals(["opt:" + Blue, "opt:" + Red]),
            "picks: a group marks every option's files and lights their rows");
        var defaultScene = FileSceneBuilder.ForDraft(plan, PlaceOf, defaults);
        Require(!defaults.Leads && !defaultScene.MarksLead && Marked(defaults).SetEquals(Ids(f => f.Place.Length == 0)),
            "picks: the default files only highlight theirs, as in a mod window");
        Require(BuildFilePlan.PickFor(new Target(TargetKind.Texture, GlovesItem.RowId, 0, 0), plan, PlaceOf).Key == item.Key
                && BuildFilePlan.PickFor(Target.ForPackOption(Blue), plan, PlaceOf).Key == place.Key
                && BuildFilePlan.PickFor(Target.ForPackGroup(ColourGroup), plan, PlaceOf).Key == group.Key
                && BuildFilePlan.PickFor(null, plan, PlaceOf).IsEmpty,
            "picks: a part picked marks its item's files, an option or a group its own");
    }

    /// <summary>The inspector's rows, Go to and the menu of a file.</summary>
    private static void Inspector(List<PlannedFile> plan)
    {
        static string Text(PlannedFile file) => string.Join(" | ", BuildFilePlan.Rows(file, Label).Select(r => $"{r.Label}={r.Value}{(r.Problem ? " (!)" : "")}"));
        var scene = FileSceneBuilder.ForDraft(plan, PlaceOf);
        var (material, normal) = TopA(scene);
        var plain = FileOf(normal!);
        var deduped = plan.First(f => f.SameFile != null);
        var skipped = plan.Single(f => f.Source == "gone_n.tex");
        Require(Text(plain) == $"Game path={plain.GamePath} | Mod path={plain.Rel} | Goes into=Default files | Made from=normal.tex | Set up in=Top › mt_c0101e6000_top_a, Normal",
            $"rows: a file's game path, mod path, place, source and part ({Text(plain)})");
        Require(Text(deduped).Contains($" | One file with={Path.GetFileName(deduped.SameFile!.GamePath)} of {deduped.SameFile.ItemName} | Goes into=", StringComparison.Ordinal),
            $"rows: a placeholder written as one file says which ({Text(deduped)})");
        Require(Text(skipped).Contains("Made from=gone_n.tex, not found: Build skips this file (!)", StringComparison.Ordinal) && !Text(skipped).Contains("One file with"),
            $"rows: a skipped file says why, as a problem ({Text(skipped)})");

        var copy = FileOf(material!) with { Part = new Target(TargetKind.Material, TopItem.RowId, 2) };
        Require(BuildFilePlan.GoTo(plain, 2) == plain.Part && plain.Part.Kind == TargetKind.Texture && BuildFilePlan.GoTo(FileOf(material!), 2) == FileOf(material!).Part
                && BuildFilePlan.GoTo(copy, 2) == new Target(TargetKind.Item, TopItem.RowId),
            "go to: a file's part, and the item for a material copy that is not one of the item's own");

        static List<NodeAction> Menu(NodeCard card, NodeScene scene) => NodeActions.For(card, scene).Select(i => i.Action).Where(a => a != NodeAction.Separator).ToList();
        var model = CardAt(scene, PackPlace.Default, TopModel)!;
        var goTo = NodeActions.For(normal!, scene).Single(i => i.Action == NodeAction.GoTo);
        Require(Menu(model, scene) is [NodeAction.CopyGamePath, NodeAction.GoTo, NodeAction.Fold or NodeAction.Unfold]
                && Menu(normal!, scene) is [NodeAction.CopyGamePath, NodeAction.GoTo] && NodeActions.Label(goTo) == "Go to Top",
            $"menu: copy the game path, go to the item, fold ({string.Join(", ", Menu(model, scene))}; {NodeActions.Label(goTo)})");
    }

    /// <summary>The view's state: nothing worked out before it is asked, once per revision, the scene again only for a new plan or pick.</summary>
    private static void State(List<ItemBuildRequest> items, List<PackGroup> groups)
    {
        int takes = 0, runs = 0;
        var state = new BuildFilesState(work => { runs++; return Task.FromResult(work()); });
        BuildFilesInput Take()
        {
            takes++;
            return new BuildFilesInput(items, groups);
        }
        Require(state.Plan == null && state.Scene(null, PlaceOf) == null && !state.Busy && runs == 0 && state.Note == BuildFilesState.Listing,
            "files state: nothing is worked out before it is asked for, and the view says it is listing");
        state.Refresh(1, Take);
        var first = state.Plan;
        state.Refresh(1, Take);
        Require(takes == 1 && runs == 1 && first is { Count: > 0 } && ReferenceEquals(first, state.Plan) && !state.Busy,
            $"files state: the set-up is read once per revision ({takes} reads, {runs} runs)");

        var scene = state.Scene(null, PlaceOf);
        var again = state.Scene(null, PlaceOf);
        var picked = state.Scene(new Target(TargetKind.Item, GlovesItem.RowId), PlaceOf);
        var samePick = state.Scene(new Target(TargetKind.Model, GlovesItem.RowId, 0), PlaceOf);
        state.Refresh(2, Take);
        var replanned = state.Scene(new Target(TargetKind.Model, GlovesItem.RowId, 0), PlaceOf);
        Require(scene != null && ReferenceEquals(scene, again) && !ReferenceEquals(scene, picked) && ReferenceEquals(picked, samePick)
                && takes == 2 && ReferenceEquals(first, state.Plan) && ReferenceEquals(samePick, replanned),
            "files state: the scene is built again only for a new pick, a new revision with the same files keeping it");
        Require(state.Note == null && BuildFilePlan.CountText(1) == "1 file" && BuildFilePlan.CountText(12) == "12 files",
            "files state: with a plan in, the view has no note, and counts its files");

        var failing = new BuildFilesState(_ => Task.FromException<List<PlannedFile>>(new IOException("disk gone")));
        failing.Refresh(1, Take);
        Require(failing.Failure is IOException && failing.Note == BuildFilesState.Failed && failing.Plan == null && !failing.Busy,
            "files state: a planning that fails says so, and keeps why for the log");

        int throwingTakes = 0;
        var unreadable = new BuildFilesState(work => Task.FromResult(work()));
        BuildFilesInput Throw()
        {
            throwingTakes++;
            throw new InvalidOperationException("set-up changed while read");
        }
        bool threw = false;
        try { unreadable.Refresh(1, Throw); unreadable.Refresh(1, Throw); }
        catch (InvalidOperationException) { threw = true; }
        bool failedThen = !threw && unreadable.Failure is InvalidOperationException && unreadable.Note == BuildFilesState.Failed && throwingTakes == 1;
        if (!threw)
            unreadable.Refresh(2, Take);
        Require(failedThen && unreadable.Failure == null && unreadable.Plan is { Count: > 0 },
            $"files state: reading the set-up failing says so, is not read again for the same revision, and clears on the next (threw {threw}, reads {throwingTakes})");

        var marked = FileSceneBuilder.ForDraft(state.Plan!, PlaceOf, FilePick.ForBuildItem(GlovesItem.RowId, state.Plan!));
        var unmarked = FileSceneBuilder.ForDraft(state.Plan!, PlaceOf);
        Require(marked.Find(BuildFilePlan.FirstMarked(marked)) is { Marked: true } firstMarked && FileOf(firstMarked).Item == GlovesItem.RowId
                && BuildFilePlan.FirstMarked(unmarked) == null,
            "files state: a new pick brings its first marked file into view; with nothing marked, none");
        Require(BuildFilePlan.LeavesFiles(new Target(TargetKind.Texture, TopItem.RowId, 0, 0)) && BuildFilePlan.LeavesFiles(new Target(TargetKind.Effect, TopItem.RowId))
                && !BuildFilePlan.LeavesFiles(new Target(TargetKind.Item, TopItem.RowId)) && !BuildFilePlan.LeavesFiles(Target.ForPackOption(Blue))
                && !BuildFilePlan.LeavesFiles(Target.ForPackGroup(ColourGroup)),
            "files state: a go to naming a part leaves the Files view, a pick on the left only marks");

        // One pick per plan and selection: a part of the same item is the same pick.
        var pickA = state.Pick(new Target(TargetKind.Item, GlovesItem.RowId), PlaceOf);
        var pickB = state.Pick(new Target(TargetKind.Texture, GlovesItem.RowId, 0, 0), PlaceOf);
        Require(ReferenceEquals(pickA, pickB) && state.PickKey == "item:" + GlovesItem.RowId
                && new Target?[] { null, Target.ForPackOption(Blue), Target.ForPackGroup(ColourGroup), new Target(TargetKind.Model, TopItem.RowId, 0) }
                    .All(t => BuildFilePlan.PickKey(t) == BuildFilePlan.PickFor(t, state.Plan!, PlaceOf).Key),
            "files state: the pick is made once per plan and selection, its key known without making it");

        // Planned again from what was read, every few seconds: a source file that went shows, the set-up is not read again.
        var now = TimeSpan.Zero;
        int clockTakes = 0, clockRuns = 0;
        var watched = new BuildFilesState(work => { clockRuns++; return Task.FromResult(work()); }, () => now);
        BuildFilesInput TakeCounted()
        {
            clockTakes++;
            return new BuildFilesInput(items, groups);
        }
        watched.Refresh(1, TakeCounted);
        var before = watched.Plan;
        now = TimeSpan.FromSeconds(1.9);
        watched.Refresh(1, TakeCounted);
        int runsEarly = clockRuns;
        now = TimeSpan.FromSeconds(2.1);
        watched.Refresh(1, TakeCounted);
        bool kept = runsEarly == 1 && clockRuns == 2 && ReferenceEquals(before, watched.Plan);
        File.Delete(items.Single(i => i.Subject.Key == DanceKey).AnimationFiles![0].Source);
        now = TimeSpan.FromSeconds(4.2);
        watched.Refresh(1, TakeCounted);
        Require(kept && clockTakes == 1 && clockRuns == 3 && !ReferenceEquals(before, watched.Plan)
                && watched.Plan!.Single(f => f.Item == DanceKey && f.Sub == "dance.pap").Skip != null,
            $"files state: planned again every few seconds from what was read, the same files keeping their plan, a file gone showing ({clockTakes} reads, {clockRuns} runs, kept {kept})");
    }

    /// <summary>An empty pack: no files, and the view says so.</summary>
    private static void Empty()
    {
        var plan = BuildFilePlan.Plan([], [], MaterialPresetLibrary.FindPresetPath);
        var scene = FileSceneBuilder.ForDraft(plan, PlaceOf);
        Require(plan.Count == 0 && scene.Cards.Count == 0 && scene.Note == "Nothing to build yet", $"files view: an empty pack has no files ({scene.Note})");
    }

    /// <summary>
    /// A pack of three items and a group of two colours, built offline: a top for Hyur men (a .mdl), Hyur women (an
    /// empty row) and Elezen men (made from the game's, in the Blue option), with material a (a BC7 normal, a BC3
    /// diffuse, placeholders) and material b (a diffuse of two variants, a normal whose file is gone, placeholders),
    /// and a library effect with its texture; a vest with only a material named as the top's; and gloves whose option
    /// was removed, with a white placeholder diffuse.
    /// </summary>
    private static async Task<(List<ItemBuildRequest> Items, List<PackGroup> Groups, string Mod, ItemBuildRequest TopWithoutEffect)> BuildPack(string root)
    {
        var sources = Path.Combine(root, "Parity Sources");
        Directory.CreateDirectory(Path.Combine(sources, "colours"));
        string Source(string file, byte[] bytes)
        {
            var path = Path.Combine(sources, file);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        var model  = Source("top.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var gloves = Source("gloves.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var normal  = Source("normal.tex", TextureEditScenarios.Tex(Bc7, 32, 32, 1, 100));
        var diffuse = Source("diffuse.tex", TextureEditScenarios.Tex(Bc3, 32, 32, 1, 110));
        var red  = Source(Path.Combine("colours", "red.tex"), TextureEditScenarios.Tex(Bc3, 32, 32, 1, 120));
        var blue = Source(Path.Combine("colours", "blue.tex"), TextureEditScenarios.Tex(Bc3, 32, 32, 1, 130));
        var vestTex = Source("vest_d.tex", TextureEditScenarios.Tex(Bc3, 32, 32, 1, 140));
        var glow = Source("glow.avfx", [1, 2, 3, 4]);
        var glowTex = Source("glow_t.atex", TextureEditScenarios.Tex(Bc3, 16, 16, 1, 150));
        var longCut  = Source("long.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var shortCut = Source("short.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var dancePap = Source("dance.pap", [1, 2, 3, 4, 5]);
        // A diffuse of two colours, half of it see-through: made dyeable, its alpha goes into the normal.
        var robeDiffuse = Path.Combine(sources, "robe_d.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(32, 32))
        {
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                    image[x, y] = x < 16 ? new(200, 30, 30, 120) : new(30, 30, 200, 255);
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, robeDiffuse);
        }

        var preset = MaterialPresets.All.First(p => p.Name == "Gear with Diffuse");
        MaterialSetup Material(string name, string place)
        {
            var material = MaterialSetup.FromPreset(preset, name);
            material.Option = place;
            foreach (var tex in material.Textures)
            {
                tex.UseWhiteDummy = true;
                tex.Option        = place;
            }
            return material;
        }
        void Set(MaterialSetup material, TextureType type, string source)
        {
            var slot = Slot(material, type);
            slot.UseWhiteDummy = false;
            slot.SourcePath    = source;
        }

        var a = Material("mt_c0101e6000_top_a", PackPlace.Default);
        Set(a, TextureType.Normal, normal);
        Set(a, TextureType.Diffuse, diffuse);
        var b = Material("mt_c0101e6000_top_b", PackPlace.Default);
        var variants = Slot(b, TextureType.Diffuse);
        variants.UseWhiteDummy = false;
        variants.UseVariants   = true;
        variants.VariantGroup  = ColourGroup;
        variants.VariantPaths  = [red, blue];
        Set(b, TextureType.Normal, Path.Combine(sources, "gone_n.tex"));

        var vestMaterial = Material("mt_c0101e6000_top_a", PackPlace.Default);
        foreach (var tex in vestMaterial.Textures.Where(t => t.Type != TextureType.Diffuse).ToList())
            vestMaterial.Textures.Remove(tex);
        Set(vestMaterial, TextureType.Diffuse, vestTex);
        Slot(vestMaterial, TextureType.Diffuse).Postfix = "vest_d";

        var gonePlace = PackPlace.Of(GoneGroup, GoneOption);
        var glovesMaterial = Material("mt_c0101e6002_glv_a", gonePlace);
        foreach (var tex in glovesMaterial.Textures.Where(t => t.Type != TextureType.Diffuse).ToList())
            glovesMaterial.Textures.Remove(tex);

        // The robe: a material made dyeable with a placeholder normal, one with the same placeholder normal, and one
        // made dyeable from a diffuse that is gone.
        MaterialSetup Dyeable(string name, string diffusePath)
        {
            var material = Material(name, PackPlace.Default);
            var diffuseSlot = Slot(material, TextureType.Diffuse);
            diffuseSlot.UseWhiteDummy = false;
            diffuseSlot.SourcePath    = diffusePath;
            DyeableSetup.Enable(material, diffuseSlot);
            return material;
        }
        var robeA = Dyeable("mt_c0101e6004_rob_a", robeDiffuse);
        var robeB = Material("mt_c0101e6004_rob_b", PackPlace.Default);
        var robeC = Dyeable("mt_c0101e6004_rob_c", Path.Combine(sources, "gone_d.png"));
        var bootsMaterial = Material("mt_c0101e6005_sho_a", PackPlace.Default);
        foreach (var tex in bootsMaterial.Textures.Where(t => t.Type != TextureType.Diffuse).ToList())
            bootsMaterial.Textures.Remove(tex);

        var blueOption = PackPlace.Of(ColourGroup, ColourBlue);
        var baseModel = VanillaModelReader.Read(InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var effectFiles = new Dictionary<string, string> { [EffectTex] = glowTex };
        ItemBuildRequest Top(ItemEffectBuild? effect) => new()
        {
            Option              = PackPlace.Default,
            Subject             = new GearSubject(TopItem),
            Models              =
            [
                new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default },
                new() { Race = HyurF.Race, Gender = HyurF.Gender, Option = PackPlace.Default },
                new() { Race = ElezenM.Race, Gender = ElezenM.Gender, UseDummy = true, Option = blueOption },
            ],
            Materials           = [a, b],
            ModelMaterialSlots  = [new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 }],
            NativeRaces         = [HyurM, HyurF, ElezenM],
            MaterialRaces       = [HyurM, HyurF],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM, [HyurF.RaceCode] = HyurF, [ElezenM.RaceCode] = HyurM },
            DummyBases          = new Dictionary<string, VanillaModelInfo> { [ElezenM.RaceCode] = baseModel },
            DummyBasePaths      = new Dictionary<string, string> { [ElezenM.RaceCode] = ElezenTop },
            Effect              = effect,
        };
        var items = new List<ItemBuildRequest>
        {
            // First, so the file it is missing is the one the top's effect needs too.
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(CapeItem),
                Models              = [],
                Materials           = [],
                ModelMaterialSlots  = [],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
                Effect              = new ItemEffectBuild
                {
                    Number = 1, GamePath = "chara/equipment/e6003/vfx/eff/ve0001.avfx", SourcePath = glow, Label = "Glow",
                    Files  = new Dictionary<string, string> { [EffectTex] = Path.Combine(sources, "gone_t.atex") },
                },
            },
            Top(new ItemEffectBuild { Number = 1, GamePath = EffectPath, SourcePath = glow, Files = effectFiles, Label = "Glow" }),
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(VestItem),
                Models              = [],
                Materials           = [vestMaterial],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
            },
            new()
            {
                Option              = gonePlace,
                Subject             = new GearSubject(GlovesItem),
                Models              = [new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = gloves, Option = gonePlace }],
                Materials           = [glovesMaterial],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            },
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(RobeItem),
                Models              = [],
                Materials           = [robeA, robeB, robeC],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 }, new() { MaterialIndex = 2 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
            },
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(BootsItem),
                Models              = [new() { Race = HyurM.Race, Gender = HyurM.Gender, UseVariants = true, VariantGroup = CutGroup, VariantPaths = [longCut, shortCut], Option = PackPlace.Default }],
                Materials           = [bootsMaterial],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            },
            new()
            {
                Option              = PackPlace.Of(ColourGroup, ColourRed),
                Subject             = new AnimationSubject(DanceTarget),
                Models              = [],
                Materials           = [],
                ModelMaterialSlots  = [],
                NativeRaces         = [],
                MaterialRaces       = [],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
                AnimationFiles      =
                [
                    new(dancePap, "chara/human/c0101/animation/a0001/bt_common/emote/test_dance.pap", ["0101"]),
                    new(Path.Combine(sources, "gone.pap"), "chara/human/c0201/animation/a0001/bt_common/emote/test_dance.pap", ["0201"]),
                ],
            },
        };
        var groups = new List<PackGroup>
        {
            new()
            {
                Id = ColourGroup, Name = "Colour",
                Options = [new() { Id = ColourRed, Name = "Red", Key = "red" }, new() { Id = ColourBlue, Name = "Blue", Key = "blue" }],
            },
            new()
            {
                Id = CutGroup, Name = "Cut",
                Options = [new() { Id = CutLong, Name = "Long", Key = "long" }, new() { Id = CutShort, Name = "Short", Key = "short" }],
            },
        };

        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = "Build Files",
            DisplayName     = "Build Files",
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory  = Path.Combine(root, "Cache"),
            Meta            = new ModMetaInfo(),
            Items           = items,
            Groups          = groups.Select(g => g.Clone()).ToList(),
        }).Task;
        Require(build.FatalError == null && build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).All(e => $"{e.Label} {e.Detail}".Contains("gone", StringComparison.Ordinal)),
            $"parity: the pack is built, only what is made from missing files failing ({build.FatalError}{string.Join("; ", build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        return (items, groups, Path.Combine(modRoot, "Build Files"), Top(null));
    }

    private static TextureSlot Slot(MaterialSetup material, TextureType type) => material.Textures.First(t => t.Type == type);
}
