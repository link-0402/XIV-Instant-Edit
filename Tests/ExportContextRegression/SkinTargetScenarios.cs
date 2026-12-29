using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using InstantEdit.TestSupport;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Face and body skin as Add from game targets: a body's key and paths, which features have materials only, the set-ups of the
/// game's, Bibo+'s and Gen3's skin, that they are made from the game's own material, and how a mod with such materials reads back.
/// </summary>
internal static class SkinTargetScenarios
{
    private static readonly RaceGender HyurF  = RaceInfo.BaseFor(PlayerGender.Female);
    private static readonly RaceGender HyurM  = RaceInfo.BaseFor(PlayerGender.Male);
    private static readonly RaceGender RaenF  = RaceInfo.FromCode(1401)!.Value;

    private const string BodyFolder = "chara/human/c0201/obj/body/b0001";
    private const string GameBody   = $"{BodyFolder}/material/v0001/mt_c0201b0001_a.mtrl";
    private static readonly string[] SkinTextures = [$"{BodyFolder}/texture/c0201b0001_norm.tex", "chara/common/texture/skin_mask.tex"];

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "skin-targets");
        Scenarios.Run(KeysAndPaths);
        Scenarios.Run(MaterialsOnly);
        Scenarios.Run(SkinSetups);
        Scenarios.Run(MadeFromTheGames);
        Scenarios.Run(GameTextureNames);
        Scenarios.Run(MaleBodySkins);
        Scenarios.Run(() => ReadBack(root));
        Scenarios.Run(() => AddedBody(root));
        Scenarios.Run(() => FaceBesideAnotherRacesModel(root));
    }

    private static FeatureSubject Body(RaceGender race, ushort id = 1) => new(SubjectKind.Body, race, id);

    private static IReadOnlyList<(string, MtrlInfo)> Game(params string[] paths)
        => paths.Select(path => (path, MtrlReader.Read(ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk")))).ToList();

    private static void KeysAndPaths()
    {
        foreach (var kind in new[] { SubjectKind.Hair, SubjectKind.Face, SubjectKind.Tail, SubjectKind.Ear, SubjectKind.Body })
        {
            var subject = new FeatureSubject(kind, RaenF, 101) { StartSkin = SkinKind.Gen3 };
            Require(PortSubject.KeyTag(subject.Key) == KeyTagKind.Feature && FeatureSubject.TryDecode(subject.Key, out var back)
                    && back is { Id: 101 } && back.Kind == kind && back.Race == RaenF && back.Key == new FeatureSubject(kind, RaenF, 101).Key,
                $"skin targets: a {kind} key reads back as the same feature");
        }
        Require(Body(HyurF).MaterialGamePath("mt_c0201b0001_a", HyurF) == GameBody
                && Body(HyurF).MaterialGamePath("mt_c0201b0001_bibo", HyurF) == $"{BodyFolder}/material/v0001/mt_c0201b0001_bibo.mtrl"
                && Body(HyurF).TextureGamePath("skin_d") == $"{BodyFolder}/texture/skin_d.tex",
            "skin targets: a body's files go to its race's body folder");
        Require(RaceInfo.SkinOwner(RaceInfo.FromCode(801)!.Value) == HyurF && RaceInfo.SkinOwner(RaenF) == RaenF,
            "skin targets: a race without its own skin stands for the race whose skin it wears");
        Require(!FeatureNaming.TryReadRaceCode(SubjectKind.Tail, "/mt_c0201b0001_a.mtrl", out _)
                && FeatureNaming.TryReadRaceCode(SubjectKind.Body, "/mt_c0201b0001_a.mtrl", out var code) && code == "0201",
            "skin targets: a body skin named by a tail doesn't say where the tail's materials are");
    }

    /// <summary>The game's skin materials name their textures without "mt_" and "_a".</summary>
    private static void GameTextureNames()
    {
        string? Path(FeatureSubject subject, string name, TextureType type)
            => MaterialCopy.WrittenPath(subject, new MaterialSetup { Name = name }, new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type) });
        var face = new FeatureSubject(SubjectKind.Face, RaenF, 104);
        const string faceFolder = "chara/human/c1401/obj/face/f0104/texture";
        Require(Path(face, "mt_c1401f0104_fac_a", TextureType.Diffuse) == $"{faceFolder}/c1401f0104_fac_base.tex"
                && Path(face, "mt_c1401f0104_fac_a", TextureType.Normal) == $"{faceFolder}/c1401f0104_fac_norm.tex"
                && Path(face, "mt_c1401f0104_fac_a", TextureType.Mask) == $"{faceFolder}/c1401f0104_fac_mask.tex",
            $"skin targets: a face's textures take the game's names ({Path(face, "mt_c1401f0104_fac_a", TextureType.Diffuse)})");
        var hroth = RaceInfo.FromCode(1501)!.Value;
        Require(Path(Body(HyurF), "mt_c0201b0001_a", TextureType.Normal) == $"{BodyFolder}/texture/c0201b0001_norm.tex"
                && Path(Body(hroth), "mt_c1501b0001_a", TextureType.Mask) == "chara/human/c1501/obj/body/b0001/texture/v01_c1501b0001_mask.tex",
            "skin targets: so do a body's");
    }

    /// <summary>A male body has the game's skin and its body mod's _b, with the textures that mod's material reads.</summary>
    private static void MaleBodySkins()
    {
        FeatureSubject Male(ushort code, ushort id = 1) => Body(RaceInfo.FromCode(code)!.Value, id);
        // As the materials of Bibo+ itself have them.
        string Bibo(RaceGender race, ushort id, string ending) => string.Join(" ", new[] { TextureType.Diffuse, TextureType.Normal, TextureType.Mask }
            .Select(t => SkinMaterials.TexturePath(Body(race, id), new MaterialSetup { Name = $"mt_c{race.RaceCode}b{id:D4}_{ending}" }, t) ?? "none"));
        Require(Bibo(HyurF, 1, "bibo") == "chara/bibo_mid_base.tex chara/bibo_mid_norm.tex chara/bibo_mid_mask.tex"
                && Bibo(HyurF, 91, "bibo") == "chara/bibo_old_mid_base.tex chara/bibo_old_mid_norm.tex chara/bibo_old_mid_mask.tex"
                && Bibo(RaenF, 91, "bibo") == "chara/bibo_old_raen_base.tex chara/bibo_old_raen_norm.tex chara/bibo_old_raen_multi.tex"
                && Bibo(RaenF, 191, "bibo") == "chara/bibo_old_xaela_base.tex chara/bibo_old_xaela_norm.tex chara/bibo_old_xaela_multi.tex",
            $"skin targets: Bibo+'s old bodies have textures of their own ({Bibo(RaenF, 91, "bibo")})");
        // Every choice offered for any body has a path of its mod's, never one composed from the material's name.
        foreach (var race in RaceInfo.AllRaces)
            foreach (ushort id in new ushort[] { 1, 91, 101, 191, 201 })
                foreach (var skin in SkinMaterials.Choices(Body(race, id)).Where(s => s != SkinKind.Vanilla))
                    if (Bibo(race, id, skin == SkinKind.Bibo ? "bibo" : "b").Contains("none"))
                        Require(false, $"skin targets: {skin} is offered for c{race.RaceCode} b{id:D4} without a path");
        Require(SkinMaterials.Choices(Body(RaenF, 201)).SequenceEqual([SkinKind.Vanilla]) && SkinMaterials.Choices(Body(HyurF, 91)).SequenceEqual([SkinKind.Vanilla, SkinKind.Bibo]),
            "skin targets: a body is offered only the skins a body mod has for it");
        Require(SkinMaterials.Choices(Male(101)).SequenceEqual([SkinKind.Vanilla, SkinKind.Gen3])
                && SkinMaterials.Choices(Male(1101)).SequenceEqual([SkinKind.Vanilla])
                && SkinMaterials.Choices(Male(301, 91)).SequenceEqual([SkinKind.Vanilla])
                && SkinMaterials.Choices(Body(HyurF)).Count == 3,
            "skin targets: only a female body has Bibo+, and a body without a known body mod has the game's alone");
        string Path(FeatureSubject subject, string name, TextureType type)
            => MaterialCopy.WrittenPath(subject, new MaterialSetup { Name = name }, new TextureSlot { Type = type });
        const string folder = "chara/human/c0301/obj/body/b0001/texture";
        Require(Path(Male(301), "mt_c0301b0001_b", TextureType.Diffuse) == $"{folder}/c0301b0001_b_d.tex"
                && Path(Male(301), "mt_c0301b0001_b", TextureType.Normal) == $"{folder}/c0301b0001_b_n.tex"
                && Path(Male(301), "mt_c0301b0001_b", TextureType.Mask) == $"{folder}/c0301b0001_b_s.tex"
                && Path(Male(1501), "mt_c1501b0001_b", TextureType.Mask) == "chara/human/c1501/obj/body/b0001/texture/v01_c1501b0001_b_s.tex",
            $"skin targets: a male body mod's skin reads its textures ({Path(Male(301), "mt_c0301b0001_b", TextureType.Diffuse)})");
    }

    private static void MaterialsOnly()
    {
        FeatureSubject Face(ushort race, ushort id) => new(SubjectKind.Face, RaceInfo.FromCode(race)!.Value, id);
        Require(Body(HyurF).MaterialsOnly && Face(1401, 101).MaterialsOnly && Face(1501, 105).MaterialsOnly
                && !Face(1401, 1).MaterialsOnly && !Face(201, 101).MaterialsOnly && !new FeatureSubject(SubjectKind.Hair, RaenF, 101).MaterialsOnly,
            "skin targets: bodies and the second clan's Au Ra and Hrothgar faces have no model");
        Require(AddedItemModels.Paths(Body(HyurF), []).Count == 0 && AddedItemModels.Paths(Face(201, 1), []).Count == 1,
            "skin targets: a body is added to a mod without models, a face with its own");

        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var body = new PortItem(Body(HyurF));
        body.Models.Add(new RaceModelEntry { Race = HyurF.Race, Gender = HyurF.Gender });
        session.EnsureFixedModel(body);
        var face = new PortItem(Face(201, 1));
        session.EnsureFixedModel(face);
        Require(body.Models.Count == 0 && face.Models.Count == 1, "skin targets: a body gets no model row, a face keeps its one");
    }

    private static void SkinSetups()
    {
        var game = Game(GameBody);
        string Names(PortSubject subject, SkinKind skin) => string.Join(", ", SkinMaterials.For(subject, skin, game).Select(m => m.Name));
        Require(Names(Body(HyurF), SkinKind.Vanilla) == "mt_c0201b0001_a" && Names(Body(HyurF), SkinKind.Bibo) == "mt_c0201b0001_bibo"
                && Names(Body(HyurF), SkinKind.Gen3) == "mt_c0201b0001_b",
            "skin targets: each body skin has the name its models ask for");
        var bibo = SkinMaterials.For(Body(HyurF), SkinKind.Bibo, game).Single();
        Require(bibo is { ShaderType: ShaderType.Skin, GameTemplate: GameBody } && bibo.Textures.Select(t => t.Type).SequenceEqual([TextureType.Normal, TextureType.Mask]),
            "skin targets: a body mod's skin is made from the game's, with its texture slots");

        var face = new FeatureSubject(SubjectKind.Face, RaenF, 1);
        const string folder = "chara/human/c1401/obj/face/f0001/material";
        var both = SkinMaterials.For(face, SkinKind.Vanilla, Game($"{folder}/mt_c1401f0001_fac_a.mtrl", $"{folder}/mt_c1401f0001_fac_b.mtrl"));
        Require(both.Select(m => m.Name).SequenceEqual(["mt_c1401f0001_fac_a"]) && SkinMaterials.For(face, SkinKind.Bibo, game).Count == 0,
            "skin targets: a face takes its _a skin material only, and no body mod's");
    }

    private static void MadeFromTheGames()
    {
        var mat = SkinMaterials.For(Body(HyurF), SkinKind.Bibo, Game(GameBody)).Single();
        Require(mat.Provided, "skin targets: a body mod's skin starts as provided by that mod");
        mat.Provided = false;   // the rest is for one the user writes themself
        Require(MaterialPresetLibrary.FindPresetPath(mat) == null, "skin targets: a skin made from the game's takes no bundled material");
        var other = mat.Clone();
        other.ShaderType = ShaderType.Hair;
        Require(MaterialPresetLibrary.FindPresetPath(other) != null, "skin targets: with another shader it takes that one's bundled material");

        mat.Textures[0].SourcePath = "C:/made/up/normal.png";
        Require(PortValidator.KeepsGameTexture(mat, mat.Textures[1]) && !PortValidator.KeepsGameTexture(mat, mat.Textures[0])
                && !PortValidator.KeepsGameTexture(SkinMaterials.For(Body(HyurF), SkinKind.Bibo, Game(GameBody)).Single(), mat.Textures[1]),
            "skin targets: an empty slot keeps the game's texture once another has a file");

        var asked = new List<string>();
        var data = new ItemRequestData(_ => 0, (_, _) => null, _ => null, _ => null,
            (_, _) => [HyurF], (_, race) => race, (_, name, _) => { asked.Add(name); return Game(name)[0]; }, _ => [HyurF], (_, _, _) => 0,
            (_, _) => null, (_, _) => true, (_, _) => null, _ => false, _ => null, _ => null, _ => []);
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var item = new PortItem(Body(HyurF));
        item.Materials.Add(mat);
        session.Items.Add(item);
        var request = session.ItemRequest(item, data)!;
        Require(asked.SequenceEqual([GameBody]), $"skin targets: a build looks up the game's material it is made from ({string.Join(", ", asked)})");

        var recipe = LiveCompiler.Compile(request, new LiveCompileInputs
        {
            Held           = new Dictionary<Target, string>(),
            OptionOf       = place => place == PackPlace.Default ? OptionRef.Default : null,
            PresetPath     = MaterialPresetLibrary.FindPresetPath,
            Groups         = [],
            VariantOptions = new Dictionary<string, OptionRef>(),
        }).Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(recipe is { CloneGameMaterial: true } && PathNormalizer.GamePath(recipe.TemplateGamePath) == GameBody
                && PathNormalizer.GamePath(recipe.GamePath) == $"{BodyFolder}/material/v0001/mt_c0201b0001_bibo.mtrl",
            $"skin targets: a mod window writes it from the game's material, under its own name ({recipe?.GamePath} from {recipe?.TemplateGamePath})");
    }

    private static void ReadBack(string root)
    {
        const string bibo = $"{BodyFolder}/material/v0001/mt_c0201b0001_bibo.mtrl";
        const string gen3 = $"{BodyFolder}/material/v0001/mt_c0201b0001_b.mtrl";
        const string raen = "chara/human/c1401/obj/body/b0001/material/v0001/mt_c1401b0001_bibo.mtrl";
        const string face = "chara/human/c0101/obj/face/f0002/material/mt_c0101f0002_fac_a.mtrl";
        const string worn = "chara/human/c0801/obj/body/b0001/material/v0001/mt_c0801b0001_bibo.mtrl";
        const string npc  = "chara/human/c0104/obj/body/b0003/material/v0001/mt_c0104b0003_a.mtrl";
        var own = $"{BodyFolder}/texture/skin_n.tex";
        var mod = new ModItemReaderScenarios.TestMod(root, "skins")
            .File(worn, ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk"))
            .File(bibo, ModCheckFixtures.Mtrl([own, SkinTextures[1]], "skin.shpk")).File(gen3, ModCheckFixtures.Mtrl([own], "skin.shpk"))
            .File(raen, ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk")).File(face, ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk"))
            .File(npc, ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk")).File(own, ModCheckFixtures.Tex());
        var read = mod.Read();
        string Of(PortSubject subject) => string.Join(", ", read.Items.SingleOrDefault(i => i.Key == subject.Key)?.Materials.Select(m => m.Name).Order().ToList() ?? []);
        Require(read.Items.Count == 3 && Of(Body(HyurF)) == "mt_c0201b0001_b, mt_c0201b0001_bibo" && Of(Body(RaenF)) == "mt_c1401b0001_bibo"
                && Of(new FeatureSubject(SubjectKind.Face, HyurM, 2)) == "mt_c0101f0002_fac_a",
            $"skin targets: body and face materials read as the body or face of the race they are named for ({string.Join("; ", read.Items.Select(i => i.Subject.DisplayName))})");
        var material = read.Items.Single(i => i.Key == Body(HyurF).Key).Materials.Single(m => m.Name.EndsWith("_bibo", StringComparison.Ordinal));
        Require(material is { FromMod: bibo, ShaderType: ShaderType.Skin } && material.ModPaths.GetValueOrDefault("0201") == bibo
                && material.Textures.Single(t => t.Type == TextureType.Normal) is { SourcePath.Length: > 0 } normal && normal.GamePath == own,
            "skin targets: it keeps its place in the mod and its texture");
        Require(material.Textures.Single(t => t.Type == TextureType.Mask) is { SourcePath: "", GamePath: "" },
            "skin targets: a texture it takes from the game has no path, so a file put there never replaces the game's");
        Require(read.Items.All(i => i.Key != Body(RaceInfo.FromCode(801)!.Value).Key) && read.OtherRoots.Any(id => id.EndsWith("b0001", StringComparison.Ordinal)),
            "skin targets: a skin of a race that wears another race's is no item");
        Require(read.OtherRoots.Any(id => id.EndsWith("b0003", StringComparison.Ordinal)),
            $"skin targets: only an NPC's body stays in Other files ({string.Join(", ", read.OtherRoots)})");
    }

    private static void AddedBody(string root)
    {
        var mod = new ModItemReaderScenarios.TestMod(root, "added-body");
        mod.Group("Skin", "Single", "Off", "On");
        var on = mod.Open().Meta.Groups.Single().Options[1].Ref;
        var added = new AddedItem { Key = Body(HyurF).Key, Name = "Body", Option = on.Serialize() };
        var read = mod.Read([added]);
        Require(read.Items.SingleOrDefault() is { Models.Count: 0, Materials.Count: 0 } item && item.Meta.Option == read.Ids.Place(on),
            "skin targets: a body just added is an empty item in the option it was added into");
    }

    private static void FaceBesideAnotherRacesModel(string root)
    {
        const string model    = "chara/human/c0101/obj/face/f0002/model/c0101f0002_fac.mdl";
        const string modelOwn = "chara/human/c0101/obj/face/f0002/material/mt_c0101f0002_fac_a.mtrl";
        const string other    = "chara/human/c0201/obj/face/f0002/material/mt_c0201f0002_fac_a.mtrl";
        var mod = new ModItemReaderScenarios.TestMod(root, "face-two-races")
            .File(model, ModCheckFixtures.Mdl(["/mt_c0101f0002_iri_a.mtrl"])).File(modelOwn, ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk"))
            .File(other, ModCheckFixtures.Mtrl(SkinTextures, "skin.shpk"));
        var added = new AddedItem { Key = new FeatureSubject(SubjectKind.Face, HyurM, 2).Key, Name = "Face", Models = [model] };
        foreach (var items in new[] { mod.Read().Items, mod.Read([added]).Items })
            Require(items.Count == 2 && items.Single(i => i.Subject.BaseRace == HyurM) is { Models.Count: 1, Materials.Count: 1 }
                    && items.Single(i => i.Subject.BaseRace == HyurF) is { Models.Count: 0, Materials.Count: 1 },
                "skin targets: a face's material joins the model of its own race, another race's is a face of its own");
    }
}
