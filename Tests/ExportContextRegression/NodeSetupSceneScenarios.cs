using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// An item's set-up as nodes (model sockets per material its file names, what each resolves to, kept
/// and shared materials, shared texture slots, variants, Metadata, the effect, the add nodes), the
/// build window's options and groups as nodes, ids that survive an edit, and what each node's menu
/// and chips offer against today's tiles.
/// </summary>
internal static partial class NodeSetupSceneScenarios
{
    private const uint TopKey = 1, GlovesKey = 2;

    private const string A    = "/mt_c0201e6000_top_a.mtrl";
    private const string B    = "/mt_c0201e6000_top_b.mtrl";
    private const string Bibo = "/mt_c0201b0001_bibo.mtrl";
    private const string C    = "/mt_c0201e6000_top_c.mtrl";
    private const string D    = "/mt_c0201e6000_top_d.mtrl";
    private const string Glv  = "/mt_c0201e6001_glv_a.mtrl";
    private const string Hir  = "/mt_c0201h0005_hir_a.mtrl";
    private const string Fac  = "/mt_c0201f0001_fac_a.mtrl";

    private const string DiffusePath = "chara/equipment/e6000/texture/v01_c0201e6000_top_a_d.tex";
    private const string SpecPath    = "chara/equipment/e6000/texture/v01_c0201e6000_top_s.tex";
    private const string EffectPath  = "vfx/test/eff/top_glow.avfx";

    private static readonly RaceGender MidF = new(PlayerRace.Midlander, PlayerGender.Female);
    private static readonly RaceGender MidM = new(PlayerRace.Midlander, PlayerGender.Male);

    private static readonly NodeMetrics M = NodeMetrics.At(1f, 170f);

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "NodeSetupScenes");
        ModelSocketsFollowTheFile(root);
        RacesAfterTheFirstStartFolded(root);
        MaterialsSharedAndKept(root);
        TextureSlotsSharedAndVariants(root);
        MetadataAndEffectOnlyWhereTheItemHasThem(root);
        AddNodesForRacesAndMaterials(root);
        DefaultFilesWithSeveralItems(root);
        PickOneAndPickAnyGroups(root);
        EmptyPlacesSaySo(root);
        IdsSurviveAnEdit(root);
        MenusKeepWhatTheTilesOffer(root);
        PasteOntoAModelWithoutMaterials(root);
        ChipsKeepTheTileBadges(root);
        EveryScenePlacesItsNodes(root);
        OptionsNameTheirItems(root);
        VariantFilesOfOneNameAreOneNode(root);
        ClicksSelectWhatTheInspectorShows(root);
        ScenesCompareBySignature(root);
        WiresSetTheSetUp(root);
        MeshMaterialsReset(root);
        RunOptionView(root);
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private sealed record Pack(PortSession Session, PortItem Top, PortItem Gloves, PortItem Hair, PortItem Face,
        PackGroup Colour, PackGroup Fit, PackGroup Extras, PackGroup Sleeves, SetupSource Source);

    /// <summary>
    /// A top in the default files: material A (a diffuse, a normal, a placeholder mask) and material B
    /// (diffuse variants filling Colour, the normal shared with A, a specular read from the game);
    /// races Midlander female (a file naming A twice, B, the body mod's material, a material it keeps
    /// and one linked to the gloves' material), Midlander male (no file, in Sleeves › Long), Highlander
    /// female (a dummy), Elezen female (two files filling Fit) and Roegadyn female (a file that cannot
    /// be read), and an effect. Gloves in Extras › Gloves, whose diffuse reads the top's. A hair and a
    /// face in the default files.
    /// </summary>
    private static Pack Build(string root, Func<string, bool>? modHas = null)
    {
        string P(params string[] parts) => Path.Combine([root, .. parts]);
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));

        var colour = session.AddGroup("Colour", multi: false);
        foreach (var name in new[] { "Black", "Red", "White" })
            session.AddOption(colour, name);
        var fit = session.AddGroup("Fit", multi: false);
        session.AddOption(fit, "Loose");
        session.AddOption(fit, "Tight");
        var extras = session.AddGroup("Extras", multi: true);
        session.AddOption(extras, "Gloves");
        var sleeves = session.AddGroup("Sleeves", multi: false);
        session.AddOption(sleeves, "Long");

        var gloves = new PortItem(Gear(GlovesKey, "Gloves", 6001, EquipSlot.Hands));
        var glvMat = new MaterialSetup
        {
            Name = "mt_c0201e6001_glv_a",
            Textures = { new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SharedGamePath = DiffusePath } },
        };
        gloves.Materials.Add(glvMat);
        gloves.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("glv_f.mdl") });

        var top = new PortItem(Gear(TopKey, "Top", 6000, EquipSlot.Body));
        var matA = new MaterialSetup
        {
            Name = "mt_c0201e6000_top_a",
            Textures =
            {
                new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = P("top_a_d.png"), GamePath = DiffusePath },
                new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = P("top_n.png") },
                new TextureSlot { Type = TextureType.Mask, Postfix = "m", UseWhiteDummy = true },
            },
        };
        var matB = new MaterialSetup
        {
            Name = "mt_c0201e6000_top_b",
            Textures =
            {
                new TextureSlot
                {
                    Type = TextureType.Diffuse, Postfix = "d", UseVariants = true, VariantGroup = colour.Id,
                    VariantPaths = { P("Colour", "black.png"), P("Colour", "red.png"), P("Colour", "white.png") },
                },
                // A slot pasted with "keep texture paths" follows what its original writes (MaterialCopy.FollowOriginals).
                new TextureSlot
                {
                    Type = TextureType.Normal, Postfix = "n", SharedFrom = matA.Id,
                    SharedGamePath = top.Subject.TextureGamePath(MaterialNaming.ComposeTextureName(matA.Name, "n")),
                },
                new TextureSlot { Type = TextureType.Specular, Postfix = "s", SharedGamePath = SpecPath },
            },
        };
        top.Materials.AddRange([matA, matB]);

        var mid = new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("top_f.mdl") };
        mid.SetLink(-1, 1, 1);
        mid.SetSharedLink(-1, 5, GlovesKey, glvMat.Id);
        top.Models.Add(mid);
        top.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Male });
        top.Models.Add(new RaceModelEntry { Race = PlayerRace.Highlander, Gender = PlayerGender.Female, UseDummy = true });
        top.Models.Add(new RaceModelEntry
        {
            Race = PlayerRace.Elezen, Gender = PlayerGender.Female, UseVariants = true, VariantGroup = fit.Id,
            VariantPaths = { P("Fit", "loose.mdl"), P("Fit", "tight.mdl") },
        });
        top.Models.Add(new RaceModelEntry { Race = PlayerRace.Roegadyn, Gender = PlayerGender.Female, SourcePath = P("broken.mdl") });

        var hair = new PortItem(new FeatureSubject(SubjectKind.Hair, MidF, 5));
        hair.Materials.Add(new MaterialSetup
        {
            Name = "mt_c0201h0005_hir_a", ShaderType = ShaderType.Hair,
            Textures = { new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = P("hair_n.png") } },
        });
        hair.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("hair.mdl") });
        hair.Models.Add(new RaceModelEntry { Race = PlayerRace.Highlander, Gender = PlayerGender.Male });

        var face = new PortItem(new FeatureSubject(SubjectKind.Face, MidF, 1));
        face.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("face.mdl") });

        session.Items.AddRange([top, gloves, hair, face]);
        session.SetPlace(gloves, PackPlace.Of(extras.Id, extras.Options[0].Id));
        session.SetPlace(top.Models[1], PackPlace.Of(sleeves.Id, sleeves.Options[0].Id));
        session.RefreshVariantFiles();

        var facts = new Dictionary<string, ModelFileFacts>(StringComparer.OrdinalIgnoreCase)
        {
            [P("top_f.mdl")]         = new() { Materials = [A, A, B, Bibo, C, D] },
            [P("Fit", "loose.mdl")]  = new() { Materials = [A] },
            [P("Fit", "tight.mdl")]  = new() { Materials = [A, B] },
            [P("broken.mdl")]        = ModelFileFacts.Failed("bad header"),
            [P("glv_f.mdl")]         = new() { Materials = [Glv] },
            [P("hair.mdl")]          = new() { Materials = [Hir] },
            [P("face.mdl")]          = new() { Materials = [Fac] },
        };
        var source = new SetupSource
        {
            ModelFacts   = path => facts.TryGetValue(path, out var found) ? found : ModelFileFacts.Failed("no file set"),
            MaterialRace = (subject, race) => subject is GearSubject ? RaceInfo.BaseFor(race.Gender) : race,
            GameHas      = path => path.EndsWith("top_c.mtrl") || path.EndsWith("fac_a.mtrl") || path == SpecPath,
            ModHas       = modHas,
            EffectOf     = item => item.Key == TopKey ? new SetupEffect(EffectPath) : null,
            NativeRaces  = subject => subject is GearSubject ? new HashSet<RaceGender> { MidF, MidM } : new HashSet<RaceGender> { MidF },
        };
        return new Pack(session, top, gloves, hair, face, colour, fit, extras, sleeves, source);
    }

    private static GearSubject Gear(uint key, string name, ushort model, EquipSlot slot)
        => new(new GameDataService.GameItem { RowId = key, Name = name, ModelId = model, Slot = slot });

    private static NodeCard Card(NodeScene scene, string id)
    {
        var card = scene.Find(id);
        Require(card != null, $"the scene has a node {id}");
        return card!;
    }

    private static string Place(PackGroup group, int option) => PackPlace.Of(group.Id, group.Options[option].Id);

    private static string Label(string referenced, int index) => $"{index} {FileSceneBuilder.ShortMaterialName(referenced)}";

    private static string Kept(PortItem item, string referenced, RaceGender race)
        => SetupSceneBuilder.KeptId(item.Subject.VanillaMaterialPath(referenced, race));

    // ── An item's scene ──────────────────────────────────────────────────────

    private static void ModelSocketsFollowTheFile(string root)
    {
        var pack = Build(root);
        var scene = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        Require(scene.Kind == NodeSceneKind.Item && scene.Key == "item|1" && scene.Draft, "an item's scene is keyed by the item and drafted in the build window");

        var mid = Card(scene, "model0");
        Require(mid.Kind == NodeKind.Model && mid.Column == 0 && mid.Title == MidF.DisplayName && mid.Tag is Target { Kind: TargetKind.Model, Index: 0 },
            "a race model's node is named for its race and tagged with its tile's target");
        Require(mid.Sub == "Model · top_f.mdl", "its sub line is the tile's");
        Require(mid.Sockets.Select(s => s.Label).SequenceEqual([Label(A, 1), Label(B, 2), Label(Bibo, 3), Label(C, 4), Label(D, 5), "Effect", "Metadata"]),
            "one socket per material the file names, in first-use order, then Effect and Metadata");
        Require(mid.Sockets.Take(5).All(s => s.Takes == NodeKind.Material) && mid.Sockets.Skip(5).All(s => s.Takes == null),
            "material sockets take materials; Effect and Metadata take no wire");
        Require(mid.Sockets[0].To.SequenceEqual(["mat0", "mat1"]), "a name two meshes use points at what each mesh resolves to (one linked to B)");
        Require(mid.Sockets[1].To.SequenceEqual(["mat1"]), "B resolves to the item's B by name");
        Require(mid.Sockets[2].To.SequenceEqual([Kept(pack.Top, Bibo, MidF)]), "the body mod's material is kept");
        Require(mid.Sockets[3].To.SequenceEqual([Kept(pack.Top, C, MidF)]), "a material the item doesn't write is kept");
        Require(mid.Sockets[4].To.SequenceEqual(["2|mat0"]), "a mesh linked to the gloves' material points at the gloves' node");
        Require(mid.Sockets[5].To.SequenceEqual([SetupSceneBuilder.EffectId]) && mid.Sockets[6].To.SequenceEqual([SetupSceneBuilder.MetadataId]),
            "Effect and Metadata point at their nodes");

        var dummy = Card(scene, "model2");
        Require(dummy.Sub == "Generated dummy · 2 mesh part(s)" && dummy.Sockets.Count == 4
                && dummy.Sockets[0].To.SequenceEqual(["mat0"]) && dummy.Sockets[1].To.SequenceEqual(["mat1"]),
            "a dummy has one socket per material of the item");

        var variants = Card(scene, "model3");
        Require(variants.Sub == "Variants · 2 file(s): loose.mdl, tight.mdl", "a model of variants says so");
        Require(variants.Sockets.Select(s => s.Label).Take(2).SequenceEqual([Label(A, 1), Label(B, 2)])
                && variants.Sockets[0].To.SequenceEqual(["mat0"]) && variants.Sockets[1].To.SequenceEqual(["mat1"]),
            "a model of variants has the sockets of all its files");

        var empty = Card(scene, "model1");
        Require(empty.Origin == NodeOrigin.Empty && empty.Sockets.All(s => s.Takes == null), "a race without a file is empty and has no material sockets");
        var broken = Card(scene, "model4");
        Require(broken.Origin == NodeOrigin.Here && broken.Sockets.All(s => s.Takes == null), "a file that can't be read adds no material sockets");

        var glvScene = SetupSceneBuilder.ForItem(pack.Gloves, pack.Session, pack.Source);
        Require(Card(glvScene, "model0").Sockets.Select(s => s.Label).SequenceEqual([Label(Glv, 1), "Effect", "Metadata"]),
            "gear without an effect has an Effect socket, to the node that adds one");
    }

    private static void RacesAfterTheFirstStartFolded(string root)
    {
        var pack = Build(root);
        var scene = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        Require(!Card(scene, "model0").FoldedByDefault, "the first race is open");
        Require(Enumerable.Range(1, 4).All(i => Card(scene, $"model{i}").FoldedByDefault), "every race after it starts folded");
        var arranged = NodeLayout.Arrange(scene, new NodeViewState(), M);
        Require(arranged.Folded.Contains("model1") && !arranged.Folded.Contains("model0"), "the layout folds them");
        Require(Enumerable.Range(0, 5).All(i => scene.Tops.Contains($"model{i}")), "each race starts a chain");
    }

    private static void MaterialsSharedAndKept(string root)
    {
        var pack = Build(root);
        var scene = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);

        var a = Card(scene, "mat0");
        Require(a.Kind == NodeKind.Material && a.Column == 1 && a.Title == "mt_c0201e6000_top_a" && a.Sub == "Character",
            "a material's node is named for it and says its shader");
        Require(scene.Cards.Count(card => card.Targets.Contains("mat0")) == 3, "a material the models link to is one node they all point at");
        Require(!scene.Tops.Contains("mat0"), "a material a model points at starts no chain of its own");

        var bibo = Card(scene, Kept(pack.Top, Bibo, MidF));
        Require(bibo.Origin == NodeOrigin.BodyMod && bibo.Tag is SetupPart { Kind: SetupPartKind.KeptMaterial, Item: TopKey },
            "the body mod's material is kept as the body mod's");
        var kept = Card(scene, Kept(pack.Top, C, MidF));
        Require(kept.Origin == NodeOrigin.Game && kept.Title == "mt_c0201e6000_top_c.mtrl" && kept.Column == 1,
            "a material the item doesn't write is kept as the game's");
        Require(kept.Tag is SetupPart { GamePath: var keptPath } && keptPath == PathNormalizer.GamePath(pack.Top.Subject.VanillaMaterialPath(C, MidF)),
            "a kept material is tagged with its game path");

        var mod = Build(root, modHas: path => path.EndsWith("top_c.mtrl"));
        var modScene = SetupSceneBuilder.ForItem(mod.Top, mod.Session, mod.Source);
        Require(Card(modScene, Kept(mod.Top, C, MidF)).Origin == NodeOrigin.Here, "in a mod window a kept material the mod has is its own");

        var shared = Card(scene, "2|mat0");
        Require(shared.Origin == NodeOrigin.Elsewhere && shared.From is { Key: "item:2", Label: "Gloves" }
                && shared.Tag is Target { Kind: TargetKind.Material, Item: GlovesKey, Index: 0 },
            "another item's material is drawn from that item");
        Require(SetupSceneBuilder.TargetOf(shared.From!) == new Target(TargetKind.Item, GlovesKey), "its place leads to the gloves");

        pack.Gloves.Materials.Clear();
        var gone = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        Require(Card(gone, "model0").Sockets[4].To.SequenceEqual([Kept(pack.Top, D, MidF)]) && gone.Find("2|mat0") == null,
            "a link to a material that is gone keeps the file's own");
    }

    private static void TextureSlotsSharedAndVariants(string root)
    {
        var pack = Build(root);
        var scene = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);

        var a = Card(scene, "mat0");
        Require(a.Sockets.Select(s => s.Label).SequenceEqual(["Diffuse", "Normal", "Mask / Multiply", "+ Texture slot"]),
            "a material has one socket per texture slot and an add row");
        Require(a.Sockets.Take(3).All(s => s.Takes == NodeKind.Texture && !s.Placeholder) && a.Sockets[3].Placeholder, "the add row is a placeholder");
        Require(a.Sockets[0].To.SequenceEqual(["tex0.0"]), "a slot points at its own texture");

        var diffuse = Card(scene, "tex0.0");
        Require(diffuse.Kind == NodeKind.Texture && diffuse.Column == 2 && diffuse.Title == "top_a_d.png", "a texture's node is named for its image");
        var mask = Card(scene, "tex0.2");
        Require(mask.Title == "Placeholder" && mask.Sub.Length > 0, "a placeholder says so and which one");

        var b = Card(scene, "mat1");
        Require(b.Sockets[1].To.SequenceEqual(["tex0.1"]) && scene.Find("tex1.1") == null,
            $"a shared slot points at the slot it reads and has no node of its own (points at {string.Join(", ", b.Sockets[1].To)}; ids {string.Join(", ", scene.Cards.Select(c => c.Id))})");
        Require(SetupSceneBuilder.Find(scene, new Target(TargetKind.Texture, TopKey, 1, 1)) == "tex0.1", "finding the shared slot finds the node it reads");
        Require(SetupSceneBuilder.SlotOf(b, 1) == new Target(TargetKind.Texture, TopKey, 1, 1) && SetupSceneBuilder.SlotOf(b, 3) == null,
            "a socket names its slot; the add row none");

        var spec = Card(scene, "tex1.2");
        Require(spec.Origin == NodeOrigin.Game && spec.RefusesWire && spec.Title == "v01_c0201e6000_top_s.tex",
            "a slot reading a file nothing in the pack writes is the game's, and takes no wire");

        var variants = Card(scene, "tex1.0");
        Require(variants.Title == "black, red, white" && variants.Sub == "Variants · 3 file(s)" && variants.CopiesKey == null,
            "an item's scene shows a slot of variants as one node naming its files");

        var gloves = SetupSceneBuilder.ForItem(pack.Gloves, pack.Session, pack.Source);
        var read = Card(gloves, "1|tex0.0");
        Require(read.Origin == NodeOrigin.Elsewhere && read.From?.Key == "item:1" && Card(gloves, "mat0").Sockets[0].To.SequenceEqual(["1|tex0.0"]),
            "a slot reading another item's texture points at that item's node");
    }

    private static void MetadataAndEffectOnlyWhereTheItemHasThem(string root)
    {
        var pack = Build(root);
        var top = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        var meta = Card(top, SetupSceneBuilder.MetadataId);
        Require(meta.Kind == NodeKind.Metadata && meta.Column == 1 && meta.Sub == "EQP · EQDP" && meta.Tag is Target { Kind: TargetKind.Meta, Item: TopKey }
                && SetupSceneBuilder.Find(top, new Target(TargetKind.Meta, TopKey)) == SetupSceneBuilder.MetadataId,
            "gear has a Metadata node");
        var effect = Card(top, SetupSceneBuilder.EffectId);
        Require(effect.Kind == NodeKind.Effect && effect.Title == "top_glow.avfx" && effect.Tag is SetupPart { Kind: SetupPartKind.Effect, GamePath: EffectPath },
            "an item with an effect has an Effect node");

        var hair = SetupSceneBuilder.ForItem(pack.Hair, pack.Session, pack.Source);
        Require(Card(hair, SetupSceneBuilder.MetadataId).Sub == "EST", "hair has its EST as Metadata");
        Require(hair.Find(SetupSceneBuilder.EffectId) == null, "an item without an effect has no Effect node");

        var face = SetupSceneBuilder.ForItem(pack.Face, pack.Session, pack.Source);
        Require(face.Find(SetupSceneBuilder.MetadataId) == null && Card(face, "model0").Sockets.All(s => s.Label != "Metadata"),
            "a face has no Metadata node or socket");
        Require(Card(face, Kept(pack.Face, Fac, MidF)).Origin == NodeOrigin.Game, "a face with no materials keeps the game's");
    }

    private static void AddNodesForRacesAndMaterials(string root)
    {
        var pack = Build(root);
        var top = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        var race = Card(top, SetupSceneBuilder.AddRaceId);
        var material = Card(top, SetupSceneBuilder.AddMaterialId);
        Require(race.Kind == NodeKind.Add && race.Origin == NodeOrigin.Add && race.Column == 0 && race.Title == "Race model",
            "an item of several races has an add node for a race");
        Require(material.Kind == NodeKind.Add && material.Origin == NodeOrigin.Add && material.Column == 1 && material.Title == "Material",
            "and one for a material");
        Require(top.Tops.Contains(race.Id) && top.Tops.Contains(material.Id), "add nodes start chains of their own");
        Require(race.Tag is SetupPart { Kind: SetupPartKind.AddRace, Item: TopKey } && material.Tag is SetupPart { Kind: SetupPartKind.AddMaterial },
            "add nodes are tagged with what they add");

        var face = SetupSceneBuilder.ForItem(pack.Face, pack.Session, pack.Source);
        Require(face.Find(SetupSceneBuilder.AddRaceId) == null && face.Find(SetupSceneBuilder.AddMaterialId) != null,
            "a face (one race) offers only a material");
        var place = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        Require(place.Cards.All(card => card.Kind != NodeKind.Add), "the options and groups have no add nodes");
        Require(place.Cards.All(card => card.Sockets.All(socket => !socket.Placeholder)), "nor add rows: a node is edited in its item");
    }

    // ── Options and groups ───────────────────────────────────────────────────

    private static void DefaultFilesWithSeveralItems(string root)
    {
        var pack = Build(root);
        var scene = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        Require(scene.Kind == NodeSceneKind.Option && scene.Key == "place|" && scene.Note == null, "the default files are an option scene");

        var model = Card(scene, "1|model0");
        Require(model.Origin == NodeOrigin.Here && !model.FoldedByDefault && model.Sockets[0].To.SequenceEqual(["1|mat0", "1|mat1"]),
            "ids carry the item's key and wires follow them");
        Require(model.Sockets[4].To.SequenceEqual(["2|mat0"]), "another item's node keeps its own id");
        var glv = Card(scene, "2|mat0");
        Require(glv.Origin == NodeOrigin.Elsewhere && glv.From?.Key == "opt:" + Place(pack.Extras, 0), "the gloves' material is drawn from their option");

        var sleeve = Card(scene, "1|model1");
        Require(sleeve.Origin == NodeOrigin.Elsewhere && sleeve.From?.Key == "opt:" + Place(pack.Sleeves, 0), "a race put into an option is drawn from it");

        var loose = Card(scene, "1|model3|v|loose");
        var tight = Card(scene, "1|model3|v|tight");
        Require(loose.CopiesKey == "1|model3" && tight.CopiesKey == "1|model3" && loose.Wins && !tight.Wins,
            "a model's variant files from elsewhere are copies of one node, the first in use");
        Require(loose.From?.Key == "opt:" + Place(pack.Fit, 0) && loose.Origin == NodeOrigin.Elsewhere, "each variant file comes from its option");

        var colours = scene.CopiesOf("1|tex1.0");
        Require(colours.Count == 3 && colours.Count(c => c.Wins) == 1 && colours[0].Wins, "a texture's variants are copies too");
        Require(SetupSceneBuilder.Find(scene, new Target(TargetKind.Texture, TopKey, 1, 0)) == colours[0].Id, "finding a slot of variants finds the one in use");

        var hairTop = scene.Tops.Where(id => id.StartsWith($"{pack.Hair.Key}|")).Select(id => Card(scene, id)).ToList();
        var faceTop = scene.Tops.Where(id => id.StartsWith($"{pack.Face.Key}|")).Select(id => Card(scene, id)).ToList();
        Require(hairTop.Count > 0 && faceTop.Count > 0 && hairTop.Concat(faceTop).All(card => card.FoldedByDefault),
            "chains of the items after the first start folded");
        Require(scene.Cards.All(card => card.Id.Contains('|')), "every id in a scene of several items carries an item's key");
    }

    private static void PickOneAndPickAnyGroups(string root)
    {
        var pack = Build(root);

        var red = SetupSceneBuilder.ForPlace(Place(pack.Colour, 1), pack.Session, pack.Source);
        var redCopy = Card(red, "1|tex1.0|v|red");
        Require(red.Key == "place|" + Place(pack.Colour, 1) && redCopy.Origin == NodeOrigin.Here && redCopy.Wins,
            "an option shows its variant file, the copy in use there");
        Require(Card(red, "1|mat1").Origin == NodeOrigin.Elsewhere && Card(red, "1|mat1").From?.Short == "Default files",
            "what leads to it comes from the default files");
        Require(red.Find("1|tex0.0") == null, "what doesn't lead to it is left out");

        var colour = SetupSceneBuilder.ForGroup(pack.Colour, pack.Session, pack.Source);
        Require(colour.Kind == NodeSceneKind.Group && colour.Key == $"group|{pack.Colour.Id:D}", "a group scene is keyed by its group");
        Require(SetupSceneBuilder.KindLabel(pack.Colour) == "pick one" && SetupSceneBuilder.KindLabel(pack.Extras) == "pick any",
            "groups say how they are picked as the build window does");
        var files = new[] { "black", "red", "white" }.Select(key => Card(colour, $"1|tex1.0|v|{key}")).ToList();
        Require(files.All(card => card.Origin == NodeOrigin.Here && card.CopiesKey == null && card.Places.Count == 1),
            "each option's file is its own node in the group, naming its option");
        Require(files.Select(card => card.Places[0].Short).SequenceEqual(["Black", "Red", "White"]), "in the options' order");

        var extras = SetupSceneBuilder.ForGroup(pack.Extras, pack.Session, pack.Source);
        var glvModel = Card(extras, "2|model0");
        Require(glvModel.Origin == NodeOrigin.Here && glvModel.Places.Single().Key == "opt:" + Place(pack.Extras, 0), "a pick-any group lists the item in its option");
        var read = Card(extras, "1|tex0.0");
        Require(read.Origin == NodeOrigin.Elsewhere && read.From?.Key == "opt:", "the top's texture the gloves read comes from the default files");
        Require(extras.Find("1|model0") == null, "the top itself is not in the group");
    }

    private static void EmptyPlacesSaySo(string root)
    {
        var pack = Build(root);
        var empty = pack.Session.AddOption(pack.Extras, "Belt")!;
        var none = SetupSceneBuilder.ForPlace(PackPlace.Of(pack.Extras.Id, empty.Id), pack.Session, pack.Source);
        Require(none.Cards.Count == 0 && none.Note == SetupSceneBuilder.NothingChanged, "an empty option says nothing is changed in it");
        var spare = pack.Session.AddGroup("Spare", multi: false);
        Require(SetupSceneBuilder.ForGroup(spare, pack.Session, pack.Source).Note == "No options yet", "a group without options says so");
        pack.Session.AddOption(spare, "One");
        Require(SetupSceneBuilder.ForGroup(spare, pack.Session, pack.Source).Note == "Nothing added yet", "a group with nothing in it says so");
        pack.Session.Items.Clear();
        Require(SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source).Note == "Nothing in the default files yet.", "empty default files say so");
    }

    private static void IdsSurviveAnEdit(string root)
    {
        var pack = Build(root);
        var before = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        var placeBefore = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        var state = new NodeViewState();
        state.Folds[NodeViewState.FoldKey(before, Card(before, "mat1"))] = true;

        pack.Top.Materials[0].Textures[0].SourcePath = Path.Combine(root, "top_a_d_v2.png");
        pack.Top.Materials.Add(new MaterialSetup { Name = "mt_c0201e6000_top_e" });
        pack.Top.Models[0].SetLink(-1, 4, 2);

        var after = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);
        var placeAfter = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        var kept = Kept(pack.Top, C, MidF);
        Require(before.Cards.Where(card => card.Id != kept).All(card => after.Find(card.Id) != null), "every node keeps its id after an edit");
        Require(after.Find("mat2") != null && Card(after, "model0").Sockets[3].To.SequenceEqual(["mat2"]) && after.Find(kept) == null,
            "the new material is added and the relinked mesh points at it");
        Require(placeBefore.Cards.Where(card => card.Id != SetupSceneBuilder.InPack(TopKey, kept)).All(card => placeAfter.Find(card.Id) != null), "the options' ids survive it too");
        Require(after.Key == before.Key && NodeLayout.IsFolded(after, state, Card(after, "mat1")), "a fold made before the edit still applies");
    }

    // ── Menus and chips ──────────────────────────────────────────────────────

    private static List<SetupAction> Menu(NodeCard card, NodeScene scene, PortSession session, NodeViewState? state = null)
        => SetupActions.For(card, scene, session, state).Select(entry => entry.Action).ToList();

    private static void MenusKeepWhatTheTilesOffer(string root)
    {
        var pack = Build(root);
        var session = pack.Session;
        var scene = SetupSceneBuilder.ForItem(pack.Top, session, pack.Source);
        const SetupAction S = SetupAction.Separator;

        Require(Menu(Card(scene, "model0"), scene, session).SequenceEqual(
                [SetupAction.CopyGamePath, S, SetupAction.Handoff, SetupAction.ChooseModelFile, S, SetupAction.PasteMaterialOnto, S, SetupAction.RemoveRace, S, SetupAction.Fold]),
            "a race model: copy its path, hand off, choose a file, paste a material, remove the race, fold");
        Require(Menu(Card(scene, "model1"), scene, session).Last() == SetupAction.Unfold, "a folded race unfolds");

        var material = SetupActions.For(Card(scene, "mat0"), scene, session);
        Require(material.Select(e => e.Action).SequenceEqual(
                [SetupAction.CopyGamePath, S, SetupAction.CopyMaterial, SetupAction.PasteMaterial, S, SetupAction.MoveMaterialUp, SetupAction.MoveMaterialDown, S,
                 SetupAction.Handoff, SetupAction.AddTextureSlot, S, SetupAction.RemoveMaterial, S, SetupAction.Fold]),
            "a material: copy its path, the tile menu's copy, paste, moves and removal, its hand-off and an added texture slot");
        Require(!material[3].Enabled && !material[5].Enabled && material[6].Enabled, "paste waits for a copy; the first material can't move up");
        Require(SetupActions.For(Card(scene, "mat1"), scene, session).Single(e => e.Action == SetupAction.MoveMaterialDown).Enabled == false,
            "the last material can't move down");
        var matCard = Card(scene, "mat0");
        var raceCard = Card(scene, "model0");
        var slotCard = Card(scene, "tex0.0");
        Require(SetupActions.DeleteKey(matCard, (Target)matCard.Tag!, material)?.Action == SetupAction.RemoveMaterial, "Delete removes the selected material");
        Require(SetupActions.DeleteKey(matCard, new Target(TargetKind.Texture, TopKey, 0, 1), material) == null
                && SetupActions.DeleteKey(matCard, new Target(TargetKind.Item, TopKey), material) == null
                && SetupActions.DeleteKey(matCard, null, material) == null,
            "Delete leaves a material alone while one of its slot rows, or the item, is what is selected");
        Require(SetupActions.DeleteKey(raceCard, (Target)raceCard.Tag!, SetupActions.For(raceCard, scene, session))?.Action == SetupAction.RemoveRace
                && SetupActions.DeleteKey(slotCard, (Target)slotCard.Tag!, SetupActions.For(slotCard, scene, session))?.Action == SetupAction.RemoveTextureSlot,
            "Delete removes a selected race or texture slot too (the page asks first)");
        Require(SetupActions.DeleteKey(Card(scene, SetupSceneBuilder.EffectId), new Target(TargetKind.Item, TopKey),
                    SetupActions.For(Card(scene, SetupSceneBuilder.EffectId), scene, session)) == null,
            "Delete leaves the mod's own effect alone: nothing set up here to remove");
        var effectPack = Build(root);
        effectPack.Top.Meta.Effect = new ItemEffectSetup { GamePath = "vfx/test/eff/other_glow.avfx", Label = "Glow" };
        var effectScene = SetupSceneBuilder.ForItem(effectPack.Top, effectPack.Session, effectPack.Source);
        var effectCard = Card(effectScene, SetupSceneBuilder.EffectId);
        Require(SetupActions.DeleteKey(effectCard, new Target(TargetKind.Effect, TopKey), SetupActions.For(effectCard, effectScene, effectPack.Session))?.Action
                == SetupAction.RemoveEffect,
            "Delete removes an effect set up here");

        // The path "Copy game path" copies and a node's tooltip shows.
        string PathOf(string id, int socket = -1) => SetupActions.GamePath(Card(scene, id), socket, session, pack.Source);
        var subject = pack.Top.Subject;
        Require(PathOf("model0") == subject.ModelGamePath(MidF) && PathOf("model1") == subject.ModelGamePath(MidM), "a race model's path is its race's");
        Require(PathOf("mat0") == subject.MaterialGamePath("mt_c0201e6000_top_a", MidF), "a material's path is where a build writes it");
        Require(PathOf("tex0.0") == DiffusePath, "a texture slot with a path of its own has that one");
        Require(PathOf("tex0.1") == subject.TextureGamePath(MaterialNaming.ComposeTextureName("mt_c0201e6000_top_a", "n")), "any other is named after its material");
        Require(PathOf("mat1", 1) == PathOf("tex0.1") && PathOf("tex1.2") == SpecPath, "a slot that reads another file has that file's path");
        Require(PathOf(Kept(pack.Top, C, MidF)).EndsWith("top_c.mtrl") && PathOf(SetupSceneBuilder.EffectId) == EffectPath,
            "a kept material and the effect have their file's path");
        Require(PathOf(SetupSceneBuilder.MetadataId).Length == 0 && PathOf(SetupSceneBuilder.AddMaterialId).Length == 0, "Metadata and the add nodes have none");
        pack.Top.Materials[0].ModPaths[MidF.RaceCode] = "chara/test/own_a.mtrl";
        Require(PathOf("mat0") == "chara/test/own_a.mtrl", "a material the mod already has keeps the mod's path");
        pack.Top.Materials[0].ModPaths.Clear();

        Require(Menu(Card(scene, "tex0.0"), scene, session).SequenceEqual(
                [SetupAction.CopyGamePath, S, SetupAction.Handoff, SetupAction.ChooseSourceImage, S, SetupAction.RemoveTextureSlot]),
            "a texture: copy its path, hand off, choose an image, remove the slot");
        Require(Menu(Card(scene, "tex1.2"), scene, session).SequenceEqual(
                [SetupAction.CopyGamePath, S, SetupAction.SeparateTexture, S, SetupAction.RemoveTextureSlot]),
            "a shared slot's own node: no image to choose, separate instead");

        var b = Card(scene, "mat1");
        Require(SetupActions.ForSocket(b, 1, scene, session).Select(e => e.Action).SequenceEqual(
                [SetupAction.CopyGamePath, S, SetupAction.SeparateTexture, S, SetupAction.RemoveTextureSlot]),
            "a shared slot without a node has its menu on its socket");
        Require(SetupActions.ForSocket(b, 3, scene, session).Single().Action == SetupAction.AddTextureSlot, "the add row adds a texture slot");
        Require(SetupActions.ForSocket(b, 0, scene, session).Count == 0 && SetupActions.ForSocket(b, 2, scene, session).Count == 0,
            "a slot with its own node has its menu there");

        Require(Menu(Card(scene, Kept(pack.Top, C, MidF)), scene, session).SequenceEqual([SetupAction.CopyGamePath]), "a kept material only copies its path");
        Require(Menu(Card(scene, SetupSceneBuilder.EffectId), scene, session)
                .SequenceEqual([SetupAction.CopyGamePath, S, SetupAction.ChooseEffect, SetupAction.EditItemEffect]),
            "the mod's own effect can be replaced, and opens the effect editor");
        Require(Menu(Card(scene, SetupSceneBuilder.AddRaceId), scene, session).SequenceEqual([SetupAction.AddRace])
                && Menu(Card(scene, SetupSceneBuilder.AddMaterialId), scene, session).SequenceEqual([SetupAction.AddMaterial]),
            "add nodes add");
        var goGloves = SetupActions.For(Card(scene, "2|mat0"), scene, session).Single();
        Require(goGloves.Action == SetupAction.GoTo && SetupActions.Label(goGloves) == "Go to Gloves", "another item's node goes there");

        var face = SetupSceneBuilder.ForItem(pack.Face, session, pack.Source);
        Require(!Menu(Card(face, "model0"), face, session).Contains(SetupAction.RemoveRace), "a race that is the subject's own can't be removed");

        var defaults = SetupSceneBuilder.ForPlace(PackPlace.Default, session, pack.Source);
        Require(Menu(Card(defaults, "1|model0"), defaults, session).SequenceEqual([SetupAction.OpenInItem, S, SetupAction.Fold]),
            "in the options a node opens in its item");
        var loose = SetupActions.For(Card(defaults, "1|model3|v|loose"), defaults, session);
        Require(loose.Select(e => e.Action).SequenceEqual([SetupAction.OpenInItem, SetupAction.GoTo, S, SetupAction.ShowEveryCopy, S, SetupAction.Unfold])
                && SetupActions.Label(loose[1]) == "Go to Loose",
            "a copy from elsewhere goes to its option and shows the other copies");
        var colour = SetupSceneBuilder.ForGroup(pack.Colour, session, pack.Source);
        Require(SetupActions.For(Card(colour, "1|tex1.0|v|red"), colour, session).Select(e => (e.Action, e.Place?.Short)).SequenceEqual(
                [(SetupAction.OpenInItem, null), (SetupAction.GoTo, "Red")]),
            "a group's node goes to its option");

        var red = SetupSceneBuilder.ForPlace(Place(pack.Colour, 1), session, pack.Source);
        var header = SetupActions.ForScene(red, session, place: Place(pack.Colour, 1));
        Require(header.Select(e => e.Action).SequenceEqual([SetupAction.MoveOptionUp, SetupAction.MoveOptionDown, S, SetupAction.RemoveOption])
                && header.All(e => e.Enabled), "an option's header moves and removes it");
        Require(SetupActions.ForScene(defaults, session, place: PackPlace.Default).Count == 0, "the default files' header has nothing to do");
        var colourHeader = SetupActions.ForScene(colour, session, group: pack.Colour);
        Require(colourHeader.Select(e => e.Action).SequenceEqual(
                [SetupAction.AddOption, S, SetupAction.MoveGroupUp, SetupAction.MoveGroupDown, S, SetupAction.RemoveGroup]),
            "a group's header adds options, moves and removes the group");
        var sleevesHeader = SetupActions.ForScene(SetupSceneBuilder.ForGroup(pack.Sleeves, session, pack.Source), session, group: pack.Sleeves);
        Require(!colourHeader[2].Enabled && colourHeader[3].Enabled && sleevesHeader[2].Enabled && !sleevesHeader[3].Enabled,
            "the first group can't move up, the last can't move down");
        var first = SetupActions.ForOption(pack.Colour, 0, session);
        Require(first.Select(e => e.Action).SequenceEqual([SetupAction.GoTo, S, SetupAction.MoveOptionUp, SetupAction.MoveOptionDown])
                && !first[2].Enabled && first[3].Enabled, "an option of a group goes there and moves");

        Require(SetupActions.Without(SetupActions.For(Card(scene, "model0"), scene, session), e => e.Action == SetupAction.Handoff)
                .Select(e => e.Action).SequenceEqual([SetupAction.CopyGamePath, S, SetupAction.ChooseModelFile, S, SetupAction.PasteMaterialOnto, S, SetupAction.RemoveRace, S, SetupAction.Fold]),
            "leaving out the hand-off leaves no stray line");
        Require(Enum.GetValues<SetupAction>().Where(a => a != S).All(a => SetupActions.Label(new SetupMenuItem(a)).Length > 0),
            "every entry has words");
        Require(Enum.GetValues<SetupAction>().All(a => !SetupActions.Label(new SetupMenuItem(a)).Contains("...") && !SetupActions.Label(new SetupMenuItem(a)).Contains('…')),
            "no entry trails off");
        Require(SetupActions.Label(new SetupMenuItem(SetupAction.PasteMaterial), "top_a") == "Paste \"top_a\" below"
                && SetupActions.Label(new SetupMenuItem(SetupAction.PasteMaterial)) == "Paste material", "paste says what it pastes, as the tile menu does");
    }

    private static void PasteOntoAModelWithoutMaterials(string root)
    {
        var pack = Build(root);
        var session = pack.Session;
        const SetupAction S = SetupAction.Separator;
        var face = SetupSceneBuilder.ForItem(pack.Face, session, pack.Source);
        Require(pack.Face.Materials.Count == 0 && face.Find("mat0") == null, "the face has a model and no material of its own");

        var background = SetupActions.ForBackground(face, session);
        Require(background.Select(e => e.Action).SequenceEqual([SetupAction.PasteMaterialOnto, S, SetupAction.AddMaterial]) && !background[0].Enabled,
            "the empty canvas of a set-up pastes a material and adds one; paste waits for a copy");
        Require(!SetupActions.For(Card(face, "model0"), face, session).Single(e => e.Action == SetupAction.PasteMaterialOnto).Enabled,
            "so does the model's paste");

        session.CopyMaterial(pack.Top, 0);
        background = SetupActions.ForBackground(face, session);
        Require(background[0].Enabled && SetupActions.Label(background[0], session.CopiedMaterial!.Name) == $"Paste \"{session.CopiedMaterial.Name}\"",
            "after a copy the canvas pastes it, by name");
        Require(SetupActions.For(Card(face, "model0"), face, session).Single(e => e.Action == SetupAction.PasteMaterialOnto).Enabled,
            "and so does the model");

        session.PasteMaterial(pack.Face, keepTexturePaths: false);
        var after = SetupSceneBuilder.ForItem(pack.Face, session, pack.Source);
        Require(pack.Face.Materials.Count == 1 && after.Find("mat0") != null, "the paste gives the face its first material");

        var red = Place(pack.Colour, 1);
        var option = new NodeScene { Kind = NodeSceneKind.Option, Key = SetupSceneBuilder.PlaceKey(red), Draft = true, Viewed = red };
        var intoOption = SetupActions.ForBackground(option, session);
        Require(intoOption.Single() is { Action: SetupAction.PasteMaterialIntoOption, Enabled: true }
                && SetupActions.Label(intoOption[0], "top_a") == "Paste \"top_a\" here",
            "an option's view pastes the copy as the option's own");
        Require(SetupActions.ForBackground(SetupSceneBuilder.ForPlace(PackPlace.Default, session, pack.Source), session).Count == 0
                && SetupActions.ForBackground(SetupSceneBuilder.ForGroup(pack.Colour, session, pack.Source), session).Count == 0,
            "the default files and a group offer nothing there");
        var inMod = new NodeScene { Kind = NodeSceneKind.Option, Key = SetupSceneBuilder.PlaceKey(red), Draft = false, Viewed = red };
        Require(SetupActions.ForBackground(inMod, session).Count == 0, "an open mod's option view pastes files, not this");
    }

    private static List<NodeChip> Chips(NodeScene scene, string id, Pack pack, NodeViewState? state = null)
        => SetupChips.For(Card(scene, id), scene, pack.Session, pack.Source, state);

    private static NodeChip Chip(List<NodeChip> chips, string text)
    {
        var chip = chips.FirstOrDefault(c => c.Text == text);
        Require(chip != null, $"a chip \"{text}\" (has {string.Join(", ", chips.Select(c => c.Text))})");
        return chip!;
    }

    private static void ChipsKeepTheTileBadges(string root)
    {
        var pack = Build(root);
        var scene = SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source);

        Require(!Chips(scene, "model0", pack).Any(c => c.Tone != NodeChipTone.Text), "a native race in the item's place has no badge");
        Require(Chips(scene, "model0", pack).Last() is { Text: "Model · top_f.mdl", Tone: NodeChipTone.Text }, "the sub line comes last");
        Require(Chip(Chips(scene, "model2", pack), "override") is { Tone: NodeChipTone.Accent, Tooltip: "This race has no model by default. An EQDP entry tells the game to use this one." },
            "gear on a race without its own model is an override");
        Require(Chip(Chips(scene, "model3", pack), "Fit") is { Tone: NodeChipTone.Accent, Tooltip: "Each file becomes an option in Fit." },
            "a model of variants names its group");
        Require(Chip(Chips(scene, "model4", pack), "unreadable") is { Tone: NodeChipTone.Warn, Tooltip: "Could not be read: bad header" },
            "a file that can't be read says so");
        var goes = Chip(Chips(scene, "model1", pack), "Long");
        Require(goes is { Tone: NodeChipTone.Accent, Action: NodeChipAction.GoTo } && goes.Tooltip == $"Goes into {pack.Session.Label(Place(pack.Sleeves, 0))}."
                && SetupSceneBuilder.TargetOf(goes.Place!) == Target.ForPackOption(Place(pack.Sleeves, 0)),
            "a race put into an option says where it goes and leads there");

        var hair = SetupSceneBuilder.ForItem(pack.Hair, pack.Session, pack.Source);
        Require(Chip(Chips(hair, "model1", pack), "no vanilla") is { Tone: NodeChipTone.Warn } chip && chip.Tooltip == pack.Hair.Subject.NoVanillaModelHint,
            "a feature on a race the game has no model for warns");

        Require(Chip(Chips(scene, "mat0", pack), "slot 1") is { Tooltip: "Mesh slot 1: the model refers to this material by name." }, "a material names its slot");
        Require(Chip(Chips(scene, "mat0", pack), "in 3 models").Tone == NodeChipTone.Plain, "a material several models use says how many");
        Require(Chip(Chips(scene, "tex0.1", pack), "in 2 materials").Tone == NodeChipTone.Plain, "a texture two materials read says so");
        var spec = Chips(scene, "tex1.2", pack);
        Require(Chip(spec, "shared").Tooltip == $"Shares {SpecPath} with the source material without writing a separate file."
                && Chip(spec, "unusual").Tooltip == "Not normally used by Character. The shader may ignore it." && Chip(spec, "game file").Tone == NodeChipTone.Faint,
            "a shared slot of the game's says it is shared, unusual and the game's");
        Require(Chip(Chips(scene, "tex1.0", pack), "Colour").Tooltip == "Each image becomes an option in Colour.", "a texture of variants names its group");
        Require(Chip(Chips(scene, Kept(pack.Top, Bibo, MidF), pack), "kept") != null && Chip(Chips(scene, Kept(pack.Top, Bibo, MidF), pack), "body mod") != null,
            "the body mod's material is kept and the body mod's");
        Require(Chip(Chips(scene, Kept(pack.Top, C, MidF), pack), "game file") != null, "a kept game material says so");
        Require(Chip(Chips(scene, "2|mat0", pack), "Gloves") is { Action: NodeChipAction.GoTo }, "another item's node leads there");

        var defaults = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        var state = new NodeViewState();
        var black = Chips(defaults, "1|tex1.0|v|black", pack, state);
        Require(Chip(black, "Black").Action == NodeChipAction.GoTo && Chip(black, "+2").Action == NodeChipAction.ToggleCopies,
            "the copy in use names its option and how many others there are");
        state.OpenCopies.Add(NodeViewState.CopiesKey(defaults, "1|tex1.0"));
        Require(Chip(Chips(defaults, "1|tex1.0|v|black", pack, state), "-2") != null, "and folds them again once shown");
        Require(!Chips(defaults, "1|model0", pack).Any(c => c.Action == NodeChipAction.GoTo), "an option's own nodes need no place chip");

        var colour = SetupSceneBuilder.ForGroup(pack.Colour, pack.Session, pack.Source);
        Require(Chip(Chips(colour, "1|tex1.0|v|white", pack), "White").Action == NodeChipAction.GoTo, "a group's node names its option");
    }

    // ── Layout ───────────────────────────────────────────────────────────────

    private static void EveryScenePlacesItsNodes(string root)
    {
        var pack = Build(root);
        var s = pack.Session;
        var scenes = new List<(NodeScene Scene, string What)>
        {
            (SetupSceneBuilder.ForItem(pack.Top, s, pack.Source), "the top"),
            (SetupSceneBuilder.ForItem(pack.Gloves, s, pack.Source), "the gloves"),
            (SetupSceneBuilder.ForItem(pack.Hair, s, pack.Source), "the hair"),
            (SetupSceneBuilder.ForItem(pack.Face, s, pack.Source), "the face"),
            (SetupSceneBuilder.ForPlace(PackPlace.Default, s, pack.Source), "the default files"),
            (SetupSceneBuilder.ForPlace(Place(pack.Colour, 1), s, pack.Source), "an option of variants"),
            (SetupSceneBuilder.ForPlace(Place(pack.Fit, 0), s, pack.Source), "an option with a model"),
            (SetupSceneBuilder.ForGroup(pack.Colour, s, pack.Source), "a pick-one group"),
            (SetupSceneBuilder.ForGroup(pack.Extras, s, pack.Source), "a pick-any group"),
            (SetupSceneBuilder.ForGroup(pack.Fit, s, pack.Source), "a group of model variants"),
        };
        foreach (var (scene, what) in scenes)
        {
            Require(scene.Cards.Count > 0, $"{what}: has nodes");
            foreach (bool open in new[] { false, true })
            {
                var state = new NodeViewState { WholeChain = open };
                if (open)
                {
                    foreach (var copies in scene.Cards.Select(card => card.CopiesKey).OfType<string>().Distinct())
                        state.OpenCopies.Add(NodeViewState.CopiesKey(scene, copies));
                    foreach (var card in scene.Cards)
                        state.Folds[NodeViewState.FoldKey(scene, card)] = false;
                }
                var arranged = NodeLayout.Arrange(scene, state, M);
                var boxes = arranged.Boxes.Values.ToList();
                Require(!boxes.Any(one => boxes.Any(other => one != other && one.Overlaps(other))),
                    $"{what}: no two nodes overlap{(open ? " with everything open" : "")}");
                if (open)
                    Require(scene.Cards.All(card => arranged.Shows(card.Id)),
                        $"{what}: with everything open every node is placed (missing {string.Join(", ", scene.Cards.Where(c => !arranged.Shows(c.Id)).Select(c => c.Id))})");
            }
            Require(scene.Cards.All(card => card.Targets.All(to => scene.Find(to) != null)), $"{what}: every wire ends at a node of the scene");
        }
    }

    // ── What the page asks the scenes ────────────────────────────────────────

    private static void OptionsNameTheirItems(string root)
    {
        var pack = Build(root);
        var mitts = new PortItem(Gear(3, "Mitts", 6002, EquipSlot.Hands));
        mitts.Materials.Add(new MaterialSetup
        {
            Name = "mt_c0201e6002_glv_a",
            Textures = { new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = Path.Combine(root, "mitts_d.png") } },
        });
        pack.Session.Items.Add(mitts);

        var defaults = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        var model = Card(defaults, "1|model0");
        Require(model.Title == pack.Top.Subject.DisplayName && model.Sub == $"{MidF.DisplayName} · Model · top_f.mdl",
            $"among several items a model is named for its item and says its race (\"{model.Title}\", \"{model.Sub}\")");
        var loose = Card(defaults, "1|model3|v|loose");
        Require(loose.Title == pack.Top.Subject.DisplayName && loose.Sub.EndsWith(" · loose.mdl"), "a variant's file too");
        Require(Card(SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source), "model0").Title == MidF.DisplayName, "in its own set-up it is named for its race");

        Require(defaults.Tops.Contains("3|mat0") && Chips(defaults, "3|mat0", pack).First() is { Text: "Mitts", Tone: NodeChipTone.Plain },
            "a chain that starts at a material names its item first");
        Require(Chips(defaults, "1|mat0", pack).All(chip => chip.Text != pack.Top.Subject.DisplayName), "a material under its model doesn't");
        var own = SetupSceneBuilder.ForItem(mitts, pack.Session, pack.Source);
        Require(Chips(own, "mat0", pack).All(chip => chip.Text != "Mitts"), "nor does anything in the item's own set-up");
    }

    private static void VariantFilesOfOneNameAreOneNode(string root)
    {
        var pack = Build(root);
        // Two images of one name in one folder go into one option; a model file can be listed twice.
        pack.Top.Materials[1].Textures[0].VariantPaths.Add(Path.Combine(root, "Colour", "red.dds"));
        pack.Top.Models[3].VariantPaths.Add(Path.Combine(root, "Fit", "loose.mdl"));
        pack.Session.RefreshVariantFiles();

        var colour = SetupSceneBuilder.ForGroup(pack.Colour, pack.Session, pack.Source);
        Require(colour.Cards.Count(card => card.Id == "1|tex1.0|v|red") == 1 && Card(colour, "1|tex1.0|v|red").Title == "red.png",
            "two files that fill one option are one node, the first file's");
        var defaults = SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source);
        Require(defaults.CopiesOf("1|tex1.0").Count == 3 && defaults.CopiesOf("1|model3").Count == 2, "and one copy among the others");

        Require(SetupSceneBuilder.VariantFileOf(Card(colour, "1|tex1.0|v|red"), pack.Session) == Path.Combine(root, "Colour", "red.png")
                && SetupSceneBuilder.VariantFileOf(Card(colour, "1|tex1.0|v|white"), pack.Session) == Path.Combine(root, "Colour", "white.png"),
            "a variant's node names its file, for its thumbnail");
        Require(SetupSceneBuilder.VariantFileOf(Card(defaults, "1|model3|v|tight"), pack.Session) == Path.Combine(root, "Fit", "tight.mdl")
                && SetupSceneBuilder.VariantFileOf(Card(defaults, "1|model0"), pack.Session) == null
                && SetupSceneBuilder.VariantFileOf(Card(defaults, "1|tex0.0"), pack.Session) == null,
            "a model's variant too; a node that is no variant names none");
    }

    private static void ClicksSelectWhatTheInspectorShows(string root)
    {
        var pack = Build(root);
        var session = pack.Session;
        var scene = SetupSceneBuilder.ForItem(pack.Top, session, pack.Source);
        Target Picked(string id, int row = -1) => SetupSceneBuilder.SelectionFor(pack.Top, scene, Card(scene, id), row, session);
        var item = new Target(TargetKind.Item, TopKey);
        var b = new Target(TargetKind.Material, TopKey, 1);

        Require(Picked("model0") == new Target(TargetKind.Model, TopKey, 0) && Picked("model0", 1) == new Target(TargetKind.Model, TopKey, 0),
            "a race model selects itself, on any of its rows");
        Require(Picked("mat1") == b && Picked("mat1", 0) == b && Picked("mat1", 2) == b && Picked("mat1", 3) == b,
            "a material selects itself: on its name, on a slot that has a node of its own, on its add row");
        Require(Picked("mat1", 1) == new Target(TargetKind.Texture, TopKey, 1, 1),
            "the row of a slot that reads another slot's file selects that slot: it has no node of its own");
        Require(Picked("tex0.1") == new Target(TargetKind.Texture, TopKey, 0, 1) && Picked("tex1.2") == new Target(TargetKind.Texture, TopKey, 1, 2),
            "a texture selects its slot, one kept from the game too");
        Require(Picked(SetupSceneBuilder.MetadataId) == new Target(TargetKind.Meta, TopKey), "Metadata selects the item's metadata");
        Require(Picked(Kept(pack.Top, C, MidF)) == new Target(TargetKind.Model, TopKey, 0),
            "a kept material selects the model that keeps it: its mesh table sets it");
        Require(Picked("2|mat0") == item && Picked(SetupSceneBuilder.EffectId) == item
                && Picked(SetupSceneBuilder.AddRaceId) == item && Picked(SetupSceneBuilder.AddMaterialId) == item,
            "another item's node, the effect and the add nodes leave the item selected");

        var gloves = SetupSceneBuilder.ForItem(pack.Gloves, session, pack.Source);
        Require(SetupSceneBuilder.SelectionFor(pack.Gloves, gloves, Card(gloves, "mat0"), 0, session) == new Target(TargetKind.Texture, GlovesKey, 0, 0),
            "a slot reading another item's texture is selected on its row");
        Require(SetupSceneBuilder.SelectionFor(pack.Gloves, gloves, Card(gloves, "1|tex0.0"), -1, session) == new Target(TargetKind.Item, GlovesKey),
            "the other item's texture never becomes the selection");
    }

    private static void ScenesCompareBySignature(string root)
    {
        var pack = Build(root);
        string Top() => SetupSceneBuilder.Signature(SetupSceneBuilder.ForItem(pack.Top, pack.Session, pack.Source));
        string Defaults() => SetupSceneBuilder.Signature(SetupSceneBuilder.ForPlace(PackPlace.Default, pack.Session, pack.Source));

        var (top, defaults) = (Top(), Defaults());
        Require(top == Top() && defaults == Defaults(), "a scene built twice from one set-up has one signature");
        Require(top != defaults, "two scenes have two");
        pack.Top.Materials[0].Textures[1].SourcePath = Path.Combine(root, "top_n_v2.png");
        Require(top != Top() && defaults != Defaults(), "an edit a node shows changes it");
        var renamed = Top();
        pack.Top.Models[0].SetLink(-1, 0, 1);
        Require(renamed != Top(), "a wire that moves changes it");
    }

    // ── Wires ────────────────────────────────────────────────────────────────

    /// <summary>
    /// A wire dragged in an item's set-up (<see cref="SetupWires"/>), in either window: a model's socket sets
    /// every mesh of its name, in each of the model's files, to one of the item's materials or another
    /// item's; a material's socket makes its slot read the file another slot writes. The scene built again
    /// shows the wire where it was dropped.
    /// </summary>
    private static void WiresSetTheSetUp(string root)
    {
        var pack = Build(root);
        var (top, session, source) = (pack.Top, pack.Session, pack.Source);
        var (matA, matB) = (top.Materials[0], top.Materials[1]);
        top.Models[0].SetLink(-1, 1, ModelMaterialLinks.Auto);                              // both meshes named A are on A again
        matA.Textures.Add(new TextureSlot { Type = TextureType.Index, Postfix = "id" });   // no image yet
        matA.Textures[0].GamePath = "chara/test/texture/own_d.tex";                         // where an open mod has it
        pack.Gloves.Materials[0].Textures[0].SharedGamePath = "chara/test/texture/own_d.tex";

        NodeScene Scene(PortItem item) => SetupSceneBuilder.ForItem(item, session, source);
        bool Fits(PortItem item, NodeScene scene, string from, int socket, string to)
        {
            var (card, onto) = (Card(scene, from), Card(scene, to));
            return NodeRules.CanDrop(card, card.Sockets[socket], onto) && SetupWires.CanWire(item, session, card, card.Sockets[socket], onto);
        }
        bool Drop(PortItem item, NodeScene scene, string from, int socket, string to)
        {
            var (card, onto) = (Card(scene, from), Card(scene, to));
            return Fits(item, scene, from, socket, to) && SetupWires.Apply(item, session, source, card, card.Sockets[socket], onto);
        }
        static int Stored(RaceModelEntry model, int variant, int mesh) => ModelMaterialLinks.Stored(model.LinksOf(variant), mesh);

        // ── What a socket carries ──
        var scene = Scene(top);
        var mid = Card(scene, "model0");
        Require(mid.Sockets.Take(5).Select(s => s.Slot).SequenceEqual(new[] { A, B, Bibo, C, D }.Select(SetupSceneBuilder.PlainName))
                && mid.Sockets.Skip(5).All(s => s.Slot.Length == 0),
            $"a model's socket carries the material name its meshes have in the file ({string.Join(", ", mid.Sockets.Select(s => s.Slot))})");
        Require(Card(scene, "model2").Sockets.All(s => s.Takes == null && s.Slot.Length == 0)
                && !SetupWires.CanWire(top, session, Card(scene, "model2"), Card(scene, "model2").Sockets[0], Card(scene, "mat1")),
            "a generated dummy has no file to name materials in, and starts no wire");

        // ── A model's socket dropped on a material ──
        Require(!Fits(top, scene, "model0", 0, "mat0"), "no drop on the material the meshes of that name already have");
        Require(Drop(top, scene, "model0", 0, "mat1") && Stored(top.Models[0], -1, 0) == 1 && Stored(top.Models[0], -1, 1) == 1
                && Stored(top.Models[0], -1, 2) == ModelMaterialLinks.Auto,
            "a model's socket sets every mesh of its name, and no other");
        Require(Card(Scene(top), "model0").Sockets[0].To.SequenceEqual(["mat1"]), "built again, the socket points at the material dropped on");
        Require(Drop(top, scene, "model0", 3, "mat0") && Stored(top.Models[0], -1, 4) == 0 && Card(Scene(top), "model0").Sockets[3].To.SequenceEqual(["mat0"]),
            "a mesh that kept the game's material is set to one of the item's");
        Require(!Fits(top, scene, "model0", 0, Kept(top, Bibo, MidF)) && !Fits(top, scene, "model0", 1, Kept(top, C, MidF)),
            "no drop on a material a model only keeps: the mesh table sets that");

        Require(Drop(top, scene, "model0", 1, "2|mat0") && top.Models[0].SharedLink(-1, 2)?.Material == pack.Gloves.Materials[0].Id
                && top.Models[0].SharedLink(-1, 2)?.Item == GlovesKey && Card(Scene(top), "model0").Sockets[1].To.SequenceEqual(["2|mat0"]),
            "a drop on another item's material links the mesh to that item's");

        Require(Drop(top, scene, "model3", 0, "mat1") && Stored(top.Models[3], 0, 0) == 1 && Stored(top.Models[3], 1, 0) == 1
                && Stored(top.Models[3], 1, 1) == ModelMaterialLinks.Auto && Stored(top.Models[3], -1, 0) == ModelMaterialLinks.Auto,
            "a model of variants is set in each of its files, under that file's own links");
        Require(Card(Scene(top), "model3").Sockets[0].To.SequenceEqual(["mat1"]), "and its socket follows");

        // ── A material's socket dropped on a texture ──
        scene = Scene(top);
        Require(Card(scene, "tex0.3").Origin == NodeOrigin.Empty && !Fits(top, scene, "mat1", 0, "tex0.3"), "no drop on a slot with no image yet");
        Require(Card(scene, "tex1.2").RefusesWire && !Fits(top, scene, "mat0", 1, "tex1.2"), "no drop on a texture nothing in the pack writes");
        Require(!Fits(top, scene, "mat1", 1, "tex0.1") && !Fits(top, scene, "mat0", 0, "tex0.0"), "no drop on the texture a slot reads or writes already");
        Require(!Fits(top, scene, "mat0", 0, "tex0.1") && !Fits(top, scene, "mat0", 1, "tex0.0"),
            "no wire takes a slot elsewhere while other slots read its file (the gloves read A's diffuse, B's normal reads A's)");

        // ── Why a wire can't go somewhere ──
        string? Why(PortItem item, NodeScene on, string from, int socket, string to)
        {
            var (card, onto) = (Card(on, from), Card(on, to));
            return SetupWires.WhyNot(item, session, card, card.Sockets[socket], onto);
        }
        foreach (var card in scene.Cards)
            for (int s = 0; s < card.Sockets.Count; s++)
            {
                var socket = card.Sockets[s];
                foreach (var onto in scene.Cards)
                {
                    bool target = socket.Takes != null && socket.Takes == onto.Kind && onto.Column == card.Column + 1 && onto.Id != card.Id && !socket.To.Contains(onto.Id);
                    bool fits = NodeRules.CanDrop(card, socket, onto) && SetupWires.CanWire(top, session, card, socket, onto);
                    var why = SetupWires.WhyNot(top, session, card, socket, onto);
                    Require(target && !fits ? why is { Length: > 0 } : why == null,
                        $"a refused target says why, and nothing else does ({card.Id}:{s} on {onto.Id}: {why ?? "null"})");
                }
            }
        Require(Why(top, scene, "model0", 0, Kept(top, Bibo, MidF)) == "A kept material is set in the mesh table.", "a kept material says the mesh table sets it");
        Require(Why(top, scene, "mat1", 0, "tex0.3") == "This slot has no image yet.", "a slot with no image says so");
        Require(Why(top, scene, "mat0", 1, "tex1.2") == "Nothing in the mod writes this file.", "a texture from the game says nothing writes it");
        Require(Why(top, scene, "mat0", 0, "tex0.1") == "Other slots read this slot's file.", "a slot others read says so");
        Require(Why(pack.Gloves, scene, "mat0", 1, "tex0.0") == "Change this in its own item.", "another item's material is changed in that item");

        Require(Drop(top, scene, "mat1", 0, "tex0.0") && matB.Textures[0].SharedGamePath == "chara/test/texture/own_d.tex" && matB.Textures[0].SharedFrom == matA.Id,
            $"a slot dropped on another material's slot of its role reads that file where it is written, and follows it ({matB.Textures[0].SharedGamePath})");
        MaterialCopy.FollowOriginals(top.Materials.Select(material => (top.Subject, material)).ToList());
        Require(matB.Textures[0].SharedGamePath == "chara/test/texture/own_d.tex", "following its original keeps the path the mod has the file at");
        var wired = Scene(top);
        Require(Card(wired, "mat1").Sockets[0].To.SequenceEqual(["tex0.0"]) && wired.Find("tex1.0") == null
                && SetupActions.ForSocket(Card(wired, "mat1"), 0, wired, session).Any(entry => entry.Action == SetupAction.SeparateTexture),
            "built again, the socket points at the texture dropped on, and its row separates it again");

        matB.Textures[2].SharedFrom = Guid.NewGuid();   // left over from an earlier paste
        Require(Drop(top, scene, "mat1", 2, "tex0.1") && matB.Textures[2].SharedGamePath == SetupSceneBuilder.WrittenPath(top, matA, matA.Textures[1])
                && matB.Textures[2].SharedFrom == null,
            "a slot dropped on one of another role reads the file as it is called now, and follows nothing");
        Require(Drop(top, scene, "mat0", 2, "tex0.1") && matA.Textures[2].IsShared && matA.Textures[2].SharedFrom == null
                && Card(Scene(top), "mat0").Sockets[2].To.SequenceEqual(["tex0.1"]),
            "a slot can read another slot of its own material");

        // Another item's texture, where one of the item's slots reads it already.
        var glvMat = pack.Gloves.Materials[0];
        glvMat.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = Path.Combine(root, "glv_n.png") });
        var gloves = Scene(pack.Gloves);
        Require(Drop(pack.Gloves, gloves, "mat0", 1, "1|tex0.0") && glvMat.Textures[1].SharedGamePath == "chara/test/texture/own_d.tex" && glvMat.Textures[1].SharedFrom == null,
            "another item's texture is read where that item writes it");
        Require(!SetupWires.CanWire(top, session, Card(gloves, "mat0"), Card(gloves, "mat0").Sockets[0], Card(gloves, "1|tex0.0")),
            "a wire only sets the item whose set-up is open");

        // A dyeable material's diffuse becomes its colour table: no file to read.
        var dyed = Build(root);
        dyed.Top.Materials[0].Textures[0].UseDyeable = true;
        var dyeable = SetupSceneBuilder.ForItem(dyed.Top, dyed.Session, dyed.Source);
        Require(Card(dyeable, "tex0.0").RefusesWire && !NodeRules.CanDrop(Card(dyeable, "mat1"), Card(dyeable, "mat1").Sockets[0], Card(dyeable, "tex0.0")),
            "no drop on the diffuse a dyeable material is made from");
        var dyedCard = Card(dyeable, "mat1");
        Require(SetupWires.WhyNot(dyed.Top, dyed.Session, dyedCard, dyedCard.Sockets[0], Card(dyeable, "tex0.0")) == "A dyeable diffuse writes no file.",
            "and says why");
    }

    /// <summary>"Reset mesh materials": offered on a model whose meshes don't all use what Automatic gives them, and sets each back.</summary>
    private static void MeshMaterialsReset(string root)
    {
        var pack = Build(root);
        var (top, session, source) = (pack.Top, pack.Session, pack.Source);
        var scene = SetupSceneBuilder.ForItem(top, session, source);
        List<SetupAction> Model(string id) => SetupActions.For(Card(scene, id), scene, session, null, source).Select(e => e.Action).ToList();

        Require(SetupWires.MeshLinksChanged(top, top.Models[0], source) && Model("model0").Contains(SetupAction.ResetMeshMaterials),
            "a model with a mesh set to another material, and one linked to the gloves', offers the reset");
        Require(!SetupWires.MeshLinksChanged(top, top.Models[3], source) && !Model("model3").Contains(SetupAction.ResetMeshMaterials)
                && !Model("model1").Contains(SetupAction.ResetMeshMaterials),
            "a model on Automatic, and one with no file, offer none");
        Require(!SetupActions.For(Card(scene, "model0"), scene, session).Any(e => e.Action == SetupAction.ResetMeshMaterials),
            "without the files' facts the menu offers none");

        top.Models[3].SetLink(1, 0, 0);   // tight.mdl's A mesh on A: what Automatic gives it
        Require(!SetupWires.MeshLinksChanged(top, top.Models[3], source), "a mesh set to the material Automatic gives it is no change");

        SetupWires.ResetMeshLinks(top.Models[0]);
        var after = SetupSceneBuilder.ForItem(top, session, source);
        Require(!SetupWires.MeshLinksChanged(top, top.Models[0], source) && top.Models[0].SharedLink(-1, 5) == null
                && ModelMaterialLinks.Stored(top.Models[0].LinksOf(-1), 1) == ModelMaterialLinks.Auto
                && Card(after, "model0").Sockets[0].To.SequenceEqual(["mat0"]),
            "the reset puts every mesh back on Automatic: both A meshes on A, the gloves' link gone");
    }
}
