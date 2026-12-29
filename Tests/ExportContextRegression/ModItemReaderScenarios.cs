using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.TestSupport;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// An open mod's files read back as builder items: one item per gear slot, feature, weapon or emote
/// the files belong to, with its race models, materials, textures, variants and metadata, and what
/// no item takes left for Other files.
/// </summary>
internal static class ModItemReaderScenarios
{
    private const uint Bc7 = 0x6432;

    private const string SetRoot      = "set:chara/equipment/e6000";
    private const string TopModel     = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const string TopModelF    = "chara/equipment/e6000/model/c0201e6000_top.mdl";
    private const string LegsModel    = "chara/equipment/e6000/model/c0101e6000_dwn.mdl";
    private const string TopMaterial  = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
    private const string TopMaterialF = "chara/equipment/e6000/material/v0001/mt_c0201e6000_top_a.mtrl";
    private const string TopNormal    = "chara/equipment/e6000/texture/v01_c0101e6000_top_n.tex";
    private const string TopMask      = "chara/equipment/e6000/texture/v01_c0101e6000_top_m.tex";

    private const string HairModel    = "chara/human/c0101/obj/hair/h0005/model/c0101h0005_hir.mdl";
    private const string HairModelF   = "chara/human/c0801/obj/hair/h0005/model/c0801h0005_hir.mdl";
    private const string HairMaterial = "chara/human/c0101/obj/hair/h0005/material/v0001/mt_c0101h0005_hir_a.mtrl";
    private const string HairMaterialF = "chara/human/c0801/obj/hair/h0005/material/v0001/mt_c0801h0005_hir_a.mtrl";
    private const string HairNormal   = "chara/human/c0101/obj/hair/h0005/texture/c0101h0005_hir_n.tex";

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "ModItemReader");
        Directory.CreateDirectory(root);
        Scenarios.Run(() => GearItem(root));
        Scenarios.Run(() => ProvidedMaterialRead(root));
        Scenarios.Run(() => TwoSlotsOneSet(root));          // Review Focus 1
        Scenarios.Run(() => UnknownSet(root));              // Review Focus 2
        Scenarios.Run(() => RecolorItem(root));
        Scenarios.Run(() => UnnamedMaterialJoins(root));
        Scenarios.Run(() => TexturesOnly(root));
        Scenarios.Run(() => TexturesOnlyUnknown(root));
        Scenarios.Run(() => TexturesBothGenders(root));
        Scenarios.Run(() => ModelVariants(root));
        Scenarios.Run(() => TwoRaceVariants(root));
        Scenarios.Run(() => VariantKeysCollide(root));
        Scenarios.Run(() => TextureVariants(root));
        Scenarios.Run(() => PlacesNotVariants(root));       // Review Focus 3
        Scenarios.Run(() => MaterialCopiedIntoOptions(root));
        Scenarios.Run(() => OptionTextureIsAChange(root));
        Scenarios.Run(() => OptionMaterialFileIsItsOwn(root));
        Scenarios.Run(() => SharedOptionFileStaysOne(root));
        Scenarios.Run(() => MaleAndFemaleStillFold(root));
        Scenarios.Run(() => EstReadPerOption(root));
        Scenarios.Run(() => CoveredEqpIsTheTops(root));
        Scenarios.Run(() => DefaultMetaIsTheOptionItemsOwn(root));
        Scenarios.Run(() => ChangedInEveryOptionReadsAsCopies(root));
        Scenarios.Run(() => AnotherItemsSlotIsNoChange(root));
        Scenarios.Run(() => PlaceholderTakesNoChange(root));
        Scenarios.Run(() => OptionMaterialSwap(root));
        Scenarios.Run(() => ContainerFilesFold(root));
        Scenarios.Run(() => IndexIds(root));                // Review Focus 4
        Scenarios.Run(() => KeptGroups(root));
        Scenarios.Run(() => PartToggleGroup(root));
        Scenarios.Run(() => PartsSetupRead(root));
        Scenarios.Run(() => HairItem(root));
        Scenarios.Run(() => WeaponItem(root));
        Scenarios.Run(() => MinionItem(root));
        Scenarios.Run(() => Placeholder(root));
        Scenarios.Run(() => Metadata(root));
        Scenarios.Run(() => AddedItemNoFiles(root));
        Scenarios.Run(() => AddedItemWins(root));
        Scenarios.Run(() => Emote(root));
        Scenarios.Run(() => EmoteEntries(root));
        Scenarios.Run(() => OverlayUntilWritten(root));
        Scenarios.Run(() => DummyShowsAsDummy(root));
        Scenarios.Run(() => RemovesHidesNode(root));
    }

    private static void OverlayUntilWritten(string root)
    {
        var mod = AddTop(new TestMod(root, "overlay"));
        var own = mod.Read().Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault()?.SourcePath;
        var picked = new ResourceReplacement { GamePath = TopNormal, SourcePath = "C:/made/up/normal.png", Compression = TextureCompression.Bc7 };
        mod.Replacements.Add(picked);
        var slot = mod.Read().Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(slot is { SourcePath: "C:/made/up/normal.png", Compression: TextureCompression.Bc7, GamePath: TopNormal },
            $"mod items: a texture waiting for its write reads as the file picked, not the mod's file ({slot?.SourcePath}, {slot?.Compression})");

        // Written, the pick is let go of: the texture reads from the mod's own file again (the copy, in the mod).
        mod.Replacements.Remove(picked);
        var after = mod.Read().Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(own != null && after?.SourcePath == own && SourceLinks.IsInMod(own, mod.Folder),
            $"mod items: once its pick is let go of, a texture reads from the mod's own file ({after?.SourcePath})");

        var made = AddTop(new TestMod(root, "overlay-made"));
        made.Replacements.Add(new ResourceReplacement
        {
            GamePath  = TopNormal,
            Generated = new GeneratedFile { Kind = GeneratedKind.Texture, Slot = new TextureSlot { Type = TextureType.Normal, UseWhiteDummy = true, DummyPreset = "flat" } },
        });
        var placeholder = made.Read().Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(placeholder is { UseWhiteDummy: true, DummyPreset: "flat", GamePath: TopNormal },
            "mod items: a texture being made here reads as the slot it is made from");

        // A material edited in the Files view: a copy of the mod's own, or of another one, or of the game's.
        const string other = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_b.mtrl";
        foreach (var (clonesMod, template, name) in new[] { (true, string.Empty, "own"), (true, other, "other"), (false, string.Empty, "game") })
        {
            var edited = AddTop(new TestMod(root, "overlay-material-" + name));
            edited.Replacements.Add(new ResourceReplacement
            {
                GamePath = TopMaterial, CloneModMaterial = clonesMod, CloneGameMaterial = !clonesMod, TemplatePath = template,
                Authored = new MaterialSetup
                {
                    Name = "mt_c0101e6000_top_a", ShaderType = ShaderType.CharacterLegacy,
                    Textures = { new TextureSlot { Type = TextureType.Normal, SharedGamePath = TopNormal } },
                },
            });
            var origin = template.Length > 0 ? template : TopMaterial;
            Require(edited.Read().Items.SingleOrDefault()?.Materials.SingleOrDefault() is { ShaderType: ShaderType.CharacterLegacy, ModShader: ShaderType.CharacterLegacy } copy
                    && copy.FromMod == (clonesMod ? origin : string.Empty) && copy.FromGame == (clonesMod ? string.Empty : origin)
                    && copy.Origins.GetValueOrDefault(TopMaterial) == (template.Length > 0 ? template : null),
                $"mod items: a material made as a copy ({name}) reads as that copy, not as one from a preset");
        }
    }

    private static void DummyShowsAsDummy(string root)
    {
        var game = TestModels.TwoMeshModel();
        var dummy = DummyModelBuilder.Build(VanillaModelReader.Read(game), ["/mt_c0101e6000_top_a.mtrl"]);
        Require(DummyModelBuilder.IsDummy(dummy) && !DummyModelBuilder.IsDummy(game)
                && !DummyModelBuilder.IsDummy(ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"])),
            "dummy models: the shape the dummy builder writes is told apart from other models");

        var mod = new TestMod(root, "dummy")
            .File(TopModel, dummy)
            .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
            .File(TopNormal, ModCheckFixtures.Tex());
        var model = mod.Read().Items.SingleOrDefault()?.Models.SingleOrDefault();
        Require(model is { UseDummy: true, SourcePath: "" }, "mod items: a dummy model reads as a dummy race");
    }

    private static void RemovesHidesNode(string root)
    {
        var mod = new TestMod(root, "removes")
            .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .File(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]))
            .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal, TopMask]))
            .File(TopMaterialF, ModCheckFixtures.Mtrl([TopNormal, TopMask]))
            .File(TopNormal, ModCheckFixtures.Tex())
            .File(TopMask, ModCheckFixtures.Tex());
        mod.Replacements.Add(new ResourceReplacement { GamePath = TopModelF, Removes = true });
        mod.Replacements.Add(new ResourceReplacement { GamePath = TopMask, Removes = true });
        var item = mod.Read().Items.SingleOrDefault();
        Require(item != null && item.Models.Select(m => m.RaceGender.RaceCode).SequenceEqual(["0101"])
                && item.Materials.SingleOrDefault()?.Textures.Select(t => t.Type).SequenceEqual([TextureType.Normal]) == true,
            "mod items: a part being removed from the mod is not part of its item");
    }

    private static void GearItem(string root)
    {
        var mod = new TestMod(root, "gear")
            .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .File(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]))
            .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal, TopMask]))
            .File(TopMaterialF, ModCheckFixtures.Mtrl([TopNormal, TopMask]))
            .File(TopNormal, ModCheckFixtures.Tex(4, 4, Bc7))
            .File(TopMask, ModCheckFixtures.Tex());
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        Require(item?.Subject.DisplayName == "Top" && item.Models.Count == 2
                && item.Models.Select(m => m.RaceGender.RaceCode).SequenceEqual(["0101", "0201"])
                && item.Models.All(m => m.SourcePath.Length > 0 && m.Option == null && !m.UseVariants),
            "mod items: a gear set's models are one item, one race entry per model, read from the mod's files");
        var material = item?.Materials.SingleOrDefault();
        Require(material is { Name: "mt_c0101e6000_top_a", ShaderType: ShaderType.Character, FromMod: TopMaterial, Option: null },
            $"mod items: the male and female copies of a material are one set-up ({string.Join(", ", item?.Materials.Select(m => m.Name) ?? [])})");
        Require(material != null && material.Textures.Select(t => (t.Type, t.CompressionMode)).SequenceEqual(
                    [(TextureType.Normal, (TextureCompression?)TextureCompression.Bc7), (TextureType.Mask, TextureCompression.None)])
                && material.Textures.All(t => t.SourcePath.Length > 0 && !t.UseWhiteDummy)
                && material.Textures[0].GamePath == TopNormal,
            "mod items: each texture is a slot of its role, with the format its file is in");
        Require(item != null && item.Models.All(m => m.MaterialLinks.SequenceEqual([0])),
            "mod items: each mesh links to the set-up its material was folded into");
        Require(material != null && material.ModShader == ShaderType.Character && material.ModPaths.Count == 2
                && material.ModPaths.GetValueOrDefault("0101") == TopMaterial && material.ModPaths.GetValueOrDefault("0201") == TopMaterialF,
            "mod items: the set-up keeps each folded copy's path by race, and the shader it was read with");
        Require(!read.OtherRoots.Contains(SetRoot) && read.RootsByItem.GetValueOrDefault(1u)?.Contains(SetRoot) == true,
            "mod items: the set an item took is not left in Other files");
    }

    private static void TwoSlotsOneSet(string root)
    {
        var mod = new TestMod(root, "two-slots")
            .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .File(LegsModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_dwn_a.mtrl"]));
        var read = mod.Read();

        Require(read.Items.Select(i => i.Subject.DisplayName).SequenceEqual(["Top", "Bottoms"]),
            $"mod items: a top and legs in one set are two items ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))})");
        Require(read.RootsByItem.GetValueOrDefault(1u)?.SequenceEqual([SetRoot]) == true
                && read.RootsByItem.GetValueOrDefault(2u)?.SequenceEqual([SetRoot]) == true
                && !read.OtherRoots.Contains(SetRoot),
            "mod items: both items take the set's entry, and it is not left in Other files");
        Require(read.Items.All(i => i.Models.Single().MaterialLinks.SequenceEqual([ModelMaterialLinks.Keep]) && i.Materials.Count == 0),
            "mod items: a material neither the mod nor the game has is kept as the model names it");
    }

    private static void UnknownSet(string root)
    {
        var mod = new TestMod(root, "unknown-set")
            .File("chara/equipment/e9999/model/c0101e9999_top.mdl", ModCheckFixtures.Mdl(["/mt_c0101e9999_top_a.mtrl"]));
        var read = mod.Read();
        Require(read.Items.Count == 0 && read.OtherRoots.Contains("set:chara/equipment/e9999"),
            "mod items: a set no game item uses stays in Other files");
    }

    private static void RecolorItem(string root)
    {
        // A recolor: the game's model, the mod's material and textures.
        var mod = new TestMod(root, "recolor")
            .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal, TopMask]))
            .File(TopNormal, ModCheckFixtures.Tex(4, 4, Bc7))
            .File(TopMask, ModCheckFixtures.Tex());
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        Require(item?.Subject.DisplayName == "Top" && item.Models.Count == 0,
            $"mod items: a set's material with no model of the mod is an item with no models ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))})");
        var material = item?.Materials.SingleOrDefault();
        Require(material is { Name: "mt_c0101e6000_top_a", FromMod: TopMaterial, Option: null }
                && material.Textures.Select(t => t.Type).SequenceEqual([TextureType.Normal, TextureType.Mask]),
            "mod items: the material is the item's set-up, with its textures");
        Require(item?.Meta.Option == PackPlace.Default && !read.OtherRoots.Contains(SetRoot)
                && read.RootsByItem.GetValueOrDefault(1u)?.Contains(SetRoot) == true,
            $"mod items: the recolor's set is taken by the item ({string.Join(", ", read.OtherRoots)})");
    }

    private static void UnnamedMaterialJoins(string root)
    {
        // The model names material a; the mod also carries b, which no model of the mod names.
        const string other = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_b.mtrl";
        var mod = AddTop(new TestMod(root, "unnamed-material"))
            .File(other, ModCheckFixtures.Mtrl([TopNormal]));
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        Require(item != null && item.Materials.Select(m => m.Name).SequenceEqual(["mt_c0101e6000_top_a", "mt_c0101e6000_top_b"])
                && item.Models.Single().MaterialLinks.SequenceEqual([0]) && !read.OtherRoots.Contains(SetRoot),
            $"mod items: a material of the set and slot no model names joins the item ({string.Join(", ", item?.Materials.Select(m => m.Name) ?? [])})");
    }

    /// <summary>The game's top: its model, and its material loading a normal and a mask.</summary>
    private static FakeVanillaFiles GameTop(params string[] textures)
        => new FakeVanillaFiles()
            .Add(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .Add(TopMaterial, ModCheckFixtures.Mtrl(textures.Length > 0 ? textures : [TopNormal, TopMask]));

    private static void TexturesOnly(string root)
    {
        // A recolor of textures only: the mod's normal, over the game's material.
        var mod = new TestMod(root, "textures-only")
            .File(TopNormal, ModCheckFixtures.Tex(4, 4, Bc7));
        var read = mod.Read(vanilla: GameTop());

        var item = read.Items.SingleOrDefault();
        Require(item?.Subject.DisplayName == "Top" && item.Models.Count == 0,
            $"mod items: a set of textures the game's material loads is its item, with no models ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))})");
        var material = item?.Materials.SingleOrDefault();
        Require(material is { Name: "mt_c0101e6000_top_a", FromMod: "", FromGame: TopMaterial, ModShader: ShaderType.Character, Option: null }
                && material.ModPaths.Count == 1 && material.ModPaths.GetValueOrDefault("0101") == TopMaterial,
            "mod items: the game's material is the item's set-up, kept at its path");
        Require(material != null && material.Textures.Select(t => t.Type).SequenceEqual([TextureType.Normal, TextureType.Mask])
                && material.Textures[0] is { GamePath: TopNormal, IsShared: false, CompressionMode: TextureCompression.Bc7 } normal && normal.SourcePath.Length > 0
                && material.Textures[1] is { SharedGamePath: TopMask, SourcePath: "" },
            "mod items: the mod's texture fills its slot, the game's other textures are shared");
        Require(item?.Meta.Option == PackPlace.Default && !read.OtherRoots.Contains(SetRoot)
                && read.RootsByItem.GetValueOrDefault(1u)?.Contains(SetRoot) == true,
            $"mod items: the textures' set is taken by the item ({string.Join(", ", read.OtherRoots)})");
    }

    private static void TexturesOnlyUnknown(string root)
    {
        // Textures no material of the game's loads don't say which material they belong to.
        var alone = new TestMod(root, "textures-unknown").File(TopNormal, ModCheckFixtures.Tex());
        var none = alone.Read();
        var other = alone.Read(vanilla: GameTop("chara/equipment/e6000/texture/v01_c0101e6000_top_s.tex"));
        Require(none.Items.Count == 0 && none.OtherRoots.Contains(SetRoot) && other.Items.Count == 0 && other.OtherRoots.Contains(SetRoot),
            "mod items: a set with only textures no game material loads stays in Other files");

        var partly = new TestMod(root, "textures-partly")
            .File(TopNormal, ModCheckFixtures.Tex())
            .File("chara/equipment/e6000/texture/v01_c0101e6000_top_s.tex", ModCheckFixtures.Tex());
        var read = partly.Read(vanilla: GameTop());
        Require(read.Items.Count == 0 && read.OtherRoots.Contains(SetRoot),
            "mod items: a set with a texture the game's materials don't load stays in Other files whole");
    }

    /// <summary>The game's male and female tops, whose materials fold into one set-up: fine only when they load the same textures.</summary>
    private static void TexturesBothGenders(string root)
    {
        const string normalF = "chara/equipment/e6000/texture/v01_c0201e6000_top_n.tex";
        const string maskF   = "chara/equipment/e6000/texture/v01_c0201e6000_top_m.tex";
        FakeVanillaFiles Game(string[] male, string[] female) => new FakeVanillaFiles()
            .Add(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .Add(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]))
            .Add(TopMaterial, ModCheckFixtures.Mtrl(male))
            .Add(TopMaterialF, ModCheckFixtures.Mtrl(female));

        var own = new TestMod(root, "textures-genders")
            .File(TopNormal, ModCheckFixtures.Tex())
            .File(normalF, ModCheckFixtures.Tex());
        var differ = own.Read(vanilla: Game([TopNormal, TopMask], [normalF, maskF]));
        Require(differ.Items.Count == 0 && differ.OtherRoots.Contains(SetRoot),
            $"mod items: textures of two game materials that fold into one set-up but load different textures stay in Other files ({string.Join(", ", differ.Items.Select(i => i.Subject.DisplayName))})");

        var shared = new TestMod(root, "textures-genders-shared")
            .File(TopNormal, ModCheckFixtures.Tex())
            .File(maskF, ModCheckFixtures.Tex());
        var read = shared.Read(vanilla: Game([TopNormal, maskF], [TopNormal, maskF]));
        var material = read.Items.SingleOrDefault()?.Materials.SingleOrDefault();
        Require(material != null && material.ModPaths.GetValueOrDefault("0101") == TopMaterial && material.ModPaths.GetValueOrDefault("0201") == TopMaterialF
                && material.Textures.Select(t => (t.Type, t.GamePath)).SequenceEqual([(TextureType.Normal, TopNormal), (TextureType.Mask, maskF)])
                && material.Textures.All(t => !t.IsShared) && !read.OtherRoots.Contains(SetRoot),
            "mod items: when they load the same textures, they fold into one set-up holding both copies");
    }

    private static void ModelVariants(string root)
    {
        var mod = new TestMod(root, "variants");
        var group = mod.Group("Style", "Single", "Short", "Long", "Wide");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 0), "short/top_short.mdl")
           .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 1), "long/top_long.mdl")
           .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 2), "wide/top_wide.mdl")
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
           .File(TopNormal, ModCheckFixtures.Tex());
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        var entry = item?.Models.SingleOrDefault();
        var groupId = read.Ids.Group("#0");
        Require(entry is { UseVariants: true } && entry.VariantGroup == groupId
                && entry.VariantPaths.Select(Path.GetFileName).SequenceEqual(["top_short.mdl", "top_long.mdl", "top_wide.mdl"])
                && entry.VariantMaterialLinks.Count == 3 && entry.VariantMaterialLinks.All(l => l.SequenceEqual([0])),
            "mod items: one model in every option of a group is one entry with a variant per option, in option order");
        var pack = read.Groups.SingleOrDefault(g => g.Id == groupId);
        Require(pack != null && pack.Options.Select(o => o.Key).SequenceEqual(["top_short", "top_long", "top_wide"]),
            "mod items: each of those options is keyed by its variant's file name");
        Require(item?.Meta.Option == PackPlace.Default && item.Materials.SingleOrDefault()?.Option == null,
            "mod items: variants alone leave the item in the default files");
    }

    private static void TwoRaceVariants(string root)
    {
        // Each option carries the top for two races.
        var mod = new TestMod(root, "two-race-variants");
        var group = mod.Group("Style", "Single", "Short", "Long");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 0), "short/top_m.mdl")
           .File(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]), TestMod.Option(group, 0), "short/top_f.mdl")
           .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 1), "long/top_m.mdl")
           .File(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]), TestMod.Option(group, 1), "long/top_f.mdl");
        var read = mod.Read();

        var models = read.Items.SingleOrDefault()?.Models ?? [];
        Require(models.Count == 2 && models.All(m => m.UseVariants && m.VariantPaths.Count == 2)
                && models.Select(m => m.RaceGender.RaceCode).SequenceEqual(["0101", "0201"]),
            $"mod items: options carrying two races' models give one variant entry per race ({string.Join(", ", models.Select(m => m.RaceGender.RaceCode))})");
    }

    private static void VariantKeysCollide(string root)
    {
        // Penumbra's own layout: every option folder holds the file under the same name.
        var mod = new TestMod(root, "variant-keys");
        var group = mod.Group("Style", "Single", "Short", "Long");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 0))
           .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]), TestMod.Option(group, 1));
        var read = mod.Read();
        var keys = read.Groups.SingleOrDefault()?.Options.Select(o => o.Key).ToList() ?? [];
        Require(keys.Count == 2 && keys.All(k => k.Length > 0) && keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
            $"mod items: variants of the same file name still key their options apart ({string.Join(", ", keys)})");

        // The builder finds a variant's option by the name its file gives it.
        var model = read.Items.SingleOrDefault()?.Models.SingleOrDefault(m => m.UseVariants);
        var styles = read.Groups.SingleOrDefault();
        var fileKeys = model == null ? new Dictionary<string, string>() : PortSession.VariantKeys(model.VariantPaths);
        var found = model == null || styles == null ? [] : model.VariantPaths.Select(p => PortSession.OptionFor(styles, fileKeys[p])).ToList();
        Require(found.Count == 2 && found.All(o => o != null) && found.Distinct().Count() == 2,
            "mod items: each variant file finds its own option by the builder's key");
        var options = model?.VariantPaths.Select(p => read.VariantOptions.TryGetValue(p, out var o) ? o : (OptionRef?)null).ToList() ?? [];
        Require(options.Count == 2 && options.All(o => o is { IsDefault: false }) && options.Distinct().Count() == 2,
            "mod items: each variant file maps to the option it was read from");
    }

    private static void TextureVariants(string root)
    {
        var mod = new TestMod(root, "texture-variants");
        var group = mod.Group("Colour", "Single", "Red", "Blue");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
           .File(TopNormal, ModCheckFixtures.Tex(), TestMod.Option(group, 0), "red/top_n_red.tex")
           .File(TopNormal, ModCheckFixtures.Tex(), TestMod.Option(group, 1), "blue/top_n_blue.tex");
        var read = mod.Read();

        var slot = read.Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(slot is { UseVariants: true, Type: TextureType.Normal } && slot.VariantGroup == read.Ids.Group("#0")
                && slot.VariantPaths.Select(Path.GetFileName).SequenceEqual(["top_n_red.tex", "top_n_blue.tex"]),
            "mod items: a texture in every option of a group is one slot with a variant per option");
        Require(read.Groups.SingleOrDefault()?.Options.Select(o => o.Key).SequenceEqual(["top_n_red", "top_n_blue"]) == true,
            "mod items: those options are keyed by their texture's file name");
    }

    private static void PlacesNotVariants(string root)
    {
        var mod = new TestMod(root, "places");
        var a = mod.Group("Extra A", "Single", "A on", "A off");
        var b = mod.Group("Extra B", "Single", "B on", "B off");
        var model = ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]);
        mod.File(TopModel, model).File(TopModel, model, TestMod.Option(a, 0)).File(TopModel, model, TestMod.Option(b, 0));
        var read = mod.Read();

        var models = read.Items.SingleOrDefault()?.Models ?? [];
        var places = models.Select(m => m.Option).ToList();
        Require(models.Count == 3 && models.All(m => !m.UseVariants)
                && places.SequenceEqual([null, read.Ids.Place(new OptionRef("#0", "#0")), read.Ids.Place(new OptionRef("#1", "#0"))]),
            $"mod items: one model in the default files and in options of two groups is an entry per place ({string.Join(", ", places.Select(p => p ?? "null"))})");
        Require(read.Items.SingleOrDefault()?.Meta.Option == PackPlace.Default, "mod items: the item goes where most of its models are, the default files on a tie");
    }

    /// <summary>
    /// A material pasted into options of a group: the same .mtrl in the default files and in two options, each its own file.
    /// Each option's file is that option's own copy, after the default files' set-up, reading the textures the default files write.
    /// </summary>
    private static void MaterialCopiedIntoOptions(string root)
    {
        var mod = new TestMod(root, "option-copies");
        var looks = mod.Group("Looks", "Single", "Plain", "Shiny");
        var material = ModCheckFixtures.Mtrl([TopNormal]);
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"])).File(TopNormal, ModCheckFixtures.Tex())
            .File(TopMaterial, material).File(TopMaterial, material, TestMod.Option(looks, 0)).File(TopMaterial, material, TestMod.Option(looks, 1));
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        var places = item?.Materials.Select(m => m.Option).ToList() ?? [];
        Require(item?.Meta.Option == PackPlace.Default && item.Materials.All(m => m.Name == "mt_c0101e6000_top_a")
                && places.SequenceEqual([null, read.Ids.Place(new OptionRef("#0", "#0")), read.Ids.Place(new OptionRef("#0", "#1"))]),
            $"mod items: a material copied into options is the default files' set-up, then each option's own copy ({string.Join(", ", places.Select(p => p ?? "null"))})");
        Require(item != null && item.Models.Single().MaterialLinks.SequenceEqual([0])
                && item.Materials.Skip(1).All(m => m.Textures.SingleOrDefault() is { IsShared: true, SharedGamePath: TopNormal, SourcePath: "" })
                && item.Materials[0].Textures.SingleOrDefault() is { IsShared: false } own && own.Changes.Count == 0,
            "mod items: the model keeps the default files' material, and each copy reads the normal the default files write");
    }

    /// <summary>A texture an option has at the path the item's own slot writes: that slot's change in the option, no longer left in Other files.</summary>
    private static void OptionTextureIsAChange(string root)
    {
        var mod = AddTop(new TestMod(root, "option-texture"));
        var looks = mod.Group("Looks", "Single", "Plain", "Long");
        mod.File(TopNormal, ModCheckFixtures.Tex(8, 8, Bc7), TestMod.Option(looks, 1), "long/top_n_long.tex");
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        var slot = item?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        var change = slot?.Changes.SingleOrDefault();
        Require(slot is { UseVariants: false, Option: null, IsShared: false } && Path.GetFileName(slot.SourcePath) == Path.GetFileName(TopNormal)
                && change != null && change.Place == read.Ids.Place(new OptionRef("#0", "#1")) && Path.GetFileName(change.SourcePath) == "top_n_long.tex",
            $"mod items: an option's own file at the slot's path is that slot's change there ({slot?.Changes.Count} change(s), {change?.Place}, {change?.SourcePath})");
        Require(item?.Materials.Count == 1 && !read.OtherRoots.Contains(SetRoot),
            $"mod items: the option's texture is the item's, not Other files ({string.Join(", ", read.OtherRoots)})");
    }

    /// <summary>
    /// An option with its own .mtrl file and its own model: the material is that option's own copy, appended after the item's
    /// own materials, and the option's model links through it; the default files' model keeps the item's materials.
    /// </summary>
    private static void OptionMaterialFileIsItsOwn(string root)
    {
        const string materialB = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_b.mtrl";
        var mod = new TestMod(root, "option-material");
        var looks = mod.Group("Looks", "Single", "Plain", "Shiny");
        var model = ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl", "/mt_c0101e6000_top_b.mtrl"]);
        mod.File(TopModel, model).File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal])).File(materialB, ModCheckFixtures.Mtrl([TopMask]))
           .File(TopNormal, ModCheckFixtures.Tex()).File(TopMask, ModCheckFixtures.Tex())
           .File(TopModel, model, TestMod.Option(looks, 1), "shiny/top.mdl")
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]), TestMod.Option(looks, 1), "shiny/mt_a.mtrl")
           .File(TopNormal, ModCheckFixtures.Tex(8, 8), TestMod.Option(looks, 1), "shiny/top_n.tex");
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        var shiny = read.Ids.Place(new OptionRef("#0", "#1"));
        var materials = item?.Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}").ToList() ?? [];
        Require(materials.SequenceEqual(["mt_c0101e6000_top_a@null", "mt_c0101e6000_top_b@null", $"mt_c0101e6000_top_a@{shiny}"]),
            $"mod items: the option's material file is its own copy, after the item's own materials ({string.Join(", ", materials)})");
        var links = item?.Models.Select(m => $"{m.Option ?? "null"}:{string.Join("/", m.MaterialLinks)}").ToList() ?? [];
        Require(links.SequenceEqual(["null:0/1", $"{shiny}:2/1"]),
            $"mod items: the option's model links through its own copy, the default files' model through the item's ({string.Join(", ", links)})");
        Require(item?.Materials.ElementAtOrDefault(2)?.Textures.SingleOrDefault() is { IsShared: true, SharedGamePath: TopNormal },
            "mod items: the copy reads the normal at the path the original writes");
        var change = item?.Materials.ElementAtOrDefault(0)?.Textures.SingleOrDefault()?.Changes.SingleOrDefault();
        Require(change != null && change.Place == shiny && Path.GetFileName(change.SourcePath) == "top_n.tex",
            $"mod items: the option's own normal there is the original slot's change, not the copy's own texture ({change?.Place})");
    }

    /// <summary>
    /// The top's normal in the default files, and the legs, only in an option, with a material whose normal is at the same path:
    /// the option's file is the legs' slot's own, not a change of the top's.
    /// </summary>
    private static void AnotherItemsSlotIsNoChange(string root)
    {
        const string legsMaterial = "chara/equipment/e6000/material/v0001/mt_c0101e6000_dwn_a.mtrl";
        var mod = AddTop(new TestMod(root, "option-other-item"));
        var looks = mod.Group("Looks", "Single", "Plain", "Long");
        var longer = TestMod.Option(looks, 1);
        mod.File(LegsModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_dwn_a.mtrl"]), longer)
           .File(legsMaterial, ModCheckFixtures.Mtrl([TopNormal]), longer)
           .File(TopNormal, ModCheckFixtures.Tex(8, 8, Bc7), longer, "long/top_n_long.tex");
        var read = mod.Read();
        var top = read.Items.SingleOrDefault(i => i.Key == 1)?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        var legs = read.Items.SingleOrDefault(i => i.Key == 2)?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(top is { Changes.Count: 0 },
            $"mod items: another item's own file at the path is not this slot's change ({top?.Changes.Count} change(s): {string.Join(", ", top?.Changes.Select(c => Path.GetFileName(c.SourcePath)) ?? [])})");
        Require(legs is { IsShared: false } && Path.GetFileName(legs.SourcePath) == "top_n_long.tex" && legs.Changes.Count == 0,
            $"mod items: it is the legs' own ({legs?.SourcePath}, {legs?.Changes.Count} change(s))");
    }

    /// <summary>A placeholder slot takes no option's file as its change: the option's file stays under Other files.</summary>
    private static void PlaceholderTakesNoChange(string root)
    {
        var mod = new TestMod(root, "placeholder-option")
            .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
            .File(TopNormal, ModCheckFixtures.Tex(16, 16));
        var looks = mod.Group("Looks", "Single", "Plain", "Long");
        mod.File(TopNormal, ModCheckFixtures.Tex(8, 8, Bc7), TestMod.Option(looks, 1), "long/top_n_long.tex");
        var read = mod.Read();
        var slot = read.Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(slot is { UseWhiteDummy: true, Changes.Count: 0 } && read.OtherRoots.Contains(SetRoot),
            $"mod items: a placeholder takes no change; the option's file stays under Other files ({slot?.Changes.Count} change(s), {string.Join(", ", read.OtherRoots)})");
    }

    /// <summary>
    /// A material swap: the model and its material in the default files, and an option with only its own .mtrl at the material's
    /// path. The option's file is that option's own copy of the material, reading the normal the default files write.
    /// </summary>
    private static void OptionMaterialSwap(string root)
    {
        var mod = AddTop(new TestMod(root, "option-material-swap"));
        var looks = mod.Group("Looks", "Single", "Plain", "Swap");
        mod.File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal, TopMask]), TestMod.Option(looks, 1), "swap/mt_a.mtrl")
           .File(TopMask, ModCheckFixtures.Tex());
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        var swap = read.Ids.Place(new OptionRef("#0", "#1"));
        var materials = item?.Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}").ToList() ?? [];
        Require(materials.SequenceEqual(["mt_c0101e6000_top_a@null", $"mt_c0101e6000_top_a@{swap} copy"]),
            $"mod items: an option's own .mtrl at the material's path is its own copy ({string.Join(", ", materials)}; other files: {string.Join(", ", read.OtherRoots)})");
        Require(item?.Models.SingleOrDefault()?.MaterialLinks.SequenceEqual([0]) == true && !read.OtherRoots.Contains(SetRoot),
            $"mod items: the model keeps the default files' material, and nothing is left in Other files ({string.Join("/", item?.Models.SingleOrDefault()?.MaterialLinks ?? [])})");
    }

    /// <summary>A material and a skeleton entry in a Combining group's container, which the window shows no place for: folded into the item's, as before.</summary>
    private static void ContainerFilesFold(string root)
    {
        var mod = AddTop(new TestMod(root, "option-container")).File(HairModel, ModCheckFixtures.Mdl(["/mt_c0101h0005_hir_a.mtrl"]));
        var combo = mod.AddGroup(new JObject
        {
            ["Name"] = "Combo",
            ["Type"] = "Combining",
            ["Options"] = new JArray(new JObject { ["Name"] = "X" }),
            ["Containers"] = new JArray(new JObject { ["Files"] = new JObject() }, new JObject
            {
                ["Files"] = new JObject(),
                ["Manipulations"] = new JArray(
                    Manipulation("Est", new JObject { ["Entry"] = 61, ["Gender"] = "Male", ["Race"] = "Midlander", ["SetId"] = 5, ["Slot"] = "Hair" })),
            }),
        });
        mod.File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]), (JObject)((JArray)combo["Containers"]!)[1], "combo/mt_a.mtrl")
           .File(TopNormal, ModCheckFixtures.Tex(8, 8), (JObject)((JArray)combo["Containers"]!)[1], "combo/top_n.tex");
        var read = mod.Read();
        var top = read.Items.SingleOrDefault(i => i.Key == 1);
        var hair = read.Items.SingleOrDefault(i => i.Subject.Kind == SubjectKind.Hair);
        Require(top?.Materials is [{ Option: null } one] && one.Textures.SingleOrDefault()?.Changes.Count == 0,
            $"mod items: a container's own .mtrl and texture fold into the item's material ({top?.Materials.Count} set-up(s))");
        Require(hair?.Meta.EstByRace.GetValueOrDefault("0101") == 61 && hair.Meta.InPlaces.Count == 0,
            $"mod items: a container's skeleton entry is the item's ({hair?.Meta.EstByRace.GetValueOrDefault("0101")}, {hair?.Meta.InPlaces.Count} place(s))");
    }

    /// <summary>Options pointing at the default files' own .mtrl and .tex files: one material, and no change.</summary>
    private static void SharedOptionFileStaysOne(string root)
    {
        var mod = AddTop(new TestMod(root, "option-shared-file"));
        var looks = mod.Group("Looks", "Single", "Plain", "Long");
        mod.File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]), TestMod.Option(looks, 1), TopMaterial)
           .File(TopNormal, ModCheckFixtures.Tex(), TestMod.Option(looks, 1), TopNormal);
        var material = mod.Read().Items.SingleOrDefault()?.Materials;
        Require(material is [{ Option: null } one] && one.Textures.SingleOrDefault()?.Changes.Count == 0,
            $"mod items: an option pointing at the default files' own files stays one material, with no change ({material?.Count} set-up(s))");
    }

    /// <summary>The male and female files of one material in one place still fold into one set-up, in the default files and in an option.</summary>
    private static void MaleAndFemaleStillFold(string root)
    {
        var mod = new TestMod(root, "option-genders");
        var looks = mod.Group("Looks", "Single", "Plain", "Shiny");
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"])).File(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]))
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal])).File(TopMaterialF, ModCheckFixtures.Mtrl([TopNormal])).File(TopNormal, ModCheckFixtures.Tex())
           .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]), TestMod.Option(looks, 1), "shiny/m.mtrl")
           .File(TopMaterialF, ModCheckFixtures.Mtrl([TopNormal]), TestMod.Option(looks, 1), "shiny/f.mtrl");
        var read = mod.Read();
        var materials = read.Items.SingleOrDefault()?.Materials ?? [];
        Require(materials.Count == 2 && materials.All(m => m.ModPaths.Count == 2 && m.ModPaths.ContainsKey("0101") && m.ModPaths.ContainsKey("0201"))
                && materials[0].Option == null && materials[1].Option == read.Ids.Place(new OptionRef("#0", "#1")),
            $"mod items: male and female copies fold per place: the default files' set-up and the option's ({string.Join(", ", materials.Select(m => $"{m.Option ?? "null"}:{m.ModPaths.Count}"))})");
    }

    /// <summary>
    /// A top's set's EQP rows for the slots it covers are the top's, in the default files and in an option with an EQP row of its own;
    /// one for a slot it shows, or in an option without its own row, stays the mod's.
    /// </summary>
    private static void CoveredEqpIsTheTops(string root)
    {
        var mod = AddTop(new TestMod(root, "covered-eqp"));
        var looks = mod.Group("Looks", "Single", "Plain", "Long");
        JObject Eqp(ulong entry, string slot) => Manipulation("Eqp", new JObject { ["Entry"] = entry, ["SetId"] = 6000, ["Slot"] = slot });
        mod.Defaults["Manipulations"] = new JArray(Eqp(0x0600, "Body"), Eqp(0x10000, "Legs"), Eqp(3, "Feet"), Eqp(4, "Hands"));
        TestMod.Option(looks, 0)["Manipulations"] = new JArray(Eqp(7, "Legs"));
        TestMod.Option(looks, 1)["Manipulations"] = new JArray(Eqp(0x0500, "Body"), Eqp(8, "Hands"), Eqp(9, "Legs"));
        var read = mod.Read();
        var top = read.Items.Single(i => i.Key == 1);
        string Said(Dictionary<EquipSlot, ulong>? rows) => string.Join(" ", (rows ?? new()).OrderBy(r => r.Key.ToString(), StringComparer.Ordinal).Select(r => $"{r.Key}={r.Value:X}"));
        string plain = read.Ids.Place(new OptionRef("#0", "#0")), long_ = read.Ids.Place(new OptionRef("#0", "#1"));
        Require(Said(top.Meta.CoveredEqp) == "Feet=3 Legs=10000", $"mod items: the legs and feet a top covers are its rows, not the hands it shows ({Said(top.Meta.CoveredEqp)})");
        Require(Said(top.Meta.In(long_)?.CoveredEqp) == "Hands=8" && top.Meta.In(plain) == null,
            $"mod items: an option's own row says what is covered there ({Said(top.Meta.In(long_)?.CoveredEqp)}, {top.Meta.InPlaces.Count} place(s))");
        Require(read.ManipulationsByItem[top.Key].Count == 5, $"mod items: the top holds those rows and no others ({read.ManipulationsByItem[top.Key].Count})");
    }

    /// <summary>Skeleton (EST) and EQP rows of an option are that option's own, beside the item's in its place.</summary>
    private static void EstReadPerOption(string root)
    {
        var mod = AddTop(new TestMod(root, "option-meta")).File(HairModel, ModCheckFixtures.Mdl(["/mt_c0101h0005_hir_a.mtrl"]));
        var looks = mod.Group("Looks", "Single", "Plain", "Long");
        mod.Defaults["Manipulations"] = new JArray(
            Manipulation("Eqp", new JObject { ["Entry"] = 1UL, ["SetId"] = 6000, ["Slot"] = "Body" }),
            Manipulation("Est", new JObject { ["Entry"] = 42, ["Gender"] = "Male", ["Race"] = "Midlander", ["SetId"] = 5, ["Slot"] = "Hair" }));
        TestMod.Option(looks, 1)["Manipulations"] = new JArray(
            Manipulation("Eqp", new JObject { ["Entry"] = 3UL, ["SetId"] = 6000, ["Slot"] = "Body" }),
            Manipulation("Est", new JObject { ["Entry"] = 77, ["Gender"] = "Male", ["Race"] = "Midlander", ["SetId"] = 5, ["Slot"] = "Hair" }));
        TestMod.Option(looks, 0)["Manipulations"] = new JArray(
            Manipulation("Est", new JObject { ["Entry"] = 88, ["Gender"] = "Male", ["Race"] = "Midlander", ["SetId"] = 5, ["Slot"] = "Hair" }));
        var read = mod.Read();
        var top = read.Items.SingleOrDefault(i => i.Key == 1);
        var hair = read.Items.SingleOrDefault(i => i.Subject.Kind == SubjectKind.Hair);
        string plain = read.Ids.Place(new OptionRef("#0", "#0")), long_ = read.Ids.Place(new OptionRef("#0", "#1"));
        Require(hair?.Meta.EstByRace.GetValueOrDefault("0101") == 42 && hair.Meta.In(long_)?.EstByRace.GetValueOrDefault("0101") == 77
                && hair.Meta.In(plain)?.EstByRace.GetValueOrDefault("0101") == 88,
            $"mod items: each option's skeleton entry is its own, the default files' the item's ({hair?.Meta.EstByRace.GetValueOrDefault("0101")}, {hair?.Meta.InPlaces.Count} place(s))");
        Require(top?.Meta.EqpEntry == 1 && top.Meta.In(long_)?.EqpEntry == 3 && top.Meta.In(plain) == null,
            $"mod items: an option's EQP entry is its own ({top?.Meta.EqpEntry}, {top?.Meta.In(long_)?.EqpEntry})");
        Require(hair?.Meta.In(plain) is { OwnEqp: false, EqpEntry: null } && top?.Meta.In(long_)?.OwnEqp == true,
            $"mod items: an option with skeleton rows only has no EQP entry of its own, one with an EQP row has ({hair?.Meta.In(plain)?.EqpEntry}, {top?.Meta.In(long_)?.OwnEqp})");
    }

    /// <summary>
    /// A hair whose model is only in an option: the default files' skeleton entries are its own while its option has none,
    /// and the default files' own rows, read last, once its option has some.
    /// </summary>
    private static void DefaultMetaIsTheOptionItemsOwn(string root)
    {
        static JObject Est(int entry, string race) => Manipulation("Est", new JObject { ["Entry"] = entry, ["Gender"] = "Male", ["Race"] = race, ["SetId"] = 5, ["Slot"] = "Hair" });

        var bare = new TestMod(root, "option-hair-default-meta");
        var looks = bare.Group("Looks", "Single", "Plain", "Long");
        bare.File(HairModel, ModCheckFixtures.Mdl(["/mt_c0101h0005_hir_a.mtrl"]), TestMod.Option(looks, 1), "long/hair.mdl");
        bare.Defaults["Manipulations"] = new JArray(Est(42, "Midlander"));
        var read = bare.Read();
        var hair = read.Items.SingleOrDefault(i => i.Subject.Kind == SubjectKind.Hair);
        Require(hair?.Meta.Option == read.Ids.Place(new OptionRef("#0", "#1")) && hair.Meta.EstByRace.GetValueOrDefault("0101") == 42 && hair.Meta.InPlaces.Count == 0,
            $"mod items: an item in an option takes the default files' skeleton entry as its own when its option has none ({hair?.Meta.Option}, {hair?.Meta.EstByRace.Count}, {hair?.Meta.InPlaces.Count} place(s))");

        var both = new TestMod(root, "option-hair-both-meta");
        looks = both.Group("Looks", "Single", "Plain", "Long");
        both.File(HairModel, ModCheckFixtures.Mdl(["/mt_c0101h0005_hir_a.mtrl"]), TestMod.Option(looks, 1), "long/hair.mdl");
        both.Defaults["Manipulations"] = new JArray(Est(42, "Midlander"), Est(55, "Highlander"));
        TestMod.Option(looks, 1)["Manipulations"] = new JArray(Est(88, "Midlander"));
        read = both.Read();
        hair = read.Items.SingleOrDefault(i => i.Subject.Kind == SubjectKind.Hair);
        var under = hair?.Meta.In(PackPlace.Default);
        Require(hair?.Meta.EstByRace.GetValueOrDefault("0101") == 88 && hair.Meta.EstByRace.Count == 1
                && under?.EstByRace.GetValueOrDefault("0101") == 42 && under.EstByRace.GetValueOrDefault("0301") == 55,
            $"mod items: with rows in its option, the item's own are its option's and the default files keep theirs ({hair?.Meta.EstByRace.Count}, {under?.EstByRace.Count})");
        var highlander = new RaceGender(PlayerRace.Highlander, PlayerGender.Male);
        Require(hair != null && PortSession.EffectiveHairSkeleton(hair, highlander, null, hair.Meta.Option!, (_, _) => null, (_, _) => true) == 55,
            "mod items: a race its option sets nothing for reads the default files' entry, last");
    }

    /// <summary>
    /// The default files and every option of a pick-one group carry the model and the normal: the default files' model plus a copy
    /// in each option, and the normal changed in each, not variants. Without the default files' model, it is still variants (see <see cref="ModelVariants"/>).
    /// </summary>
    private static void ChangedInEveryOptionReadsAsCopies(string root)
    {
        var mod = AddTop(new TestMod(root, "option-every"));
        var style = mod.Group("Style", "Single", "Short", "Long");
        var model = ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]);
        mod.File(TopModel, model, TestMod.Option(style, 0), "short/top.mdl").File(TopModel, model, TestMod.Option(style, 1), "long/top.mdl")
           .File(TopNormal, ModCheckFixtures.Tex(8, 8), TestMod.Option(style, 0), "short/top_n.tex")
           .File(TopNormal, ModCheckFixtures.Tex(8, 8), TestMod.Option(style, 1), "long/top_n.tex");
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        string shortPlace = read.Ids.Place(new OptionRef("#0", "#0")), longPlace = read.Ids.Place(new OptionRef("#0", "#1"));
        var places = item?.Models.Select(m => m.Option).ToList() ?? [];
        Require(item?.Meta.Option == PackPlace.Default && item.Models.All(m => !m.UseVariants) && places.SequenceEqual([null, shortPlace, longPlace]),
            $"mod items: the default files' model and a copy in each option, not variants ({string.Join(", ", places.Select(p => p ?? "null"))})");
        var slot = item?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(slot is { UseVariants: false } && slot.Changes.Select(c => c.Place).Order(StringComparer.Ordinal).SequenceEqual(new[] { shortPlace, longPlace }.Order(StringComparer.Ordinal)),
            $"mod items: the normal in every option is a change in each, not variants ({slot?.Changes.Count} change(s))");
        Require(read.Groups.SingleOrDefault()?.Options.All(o => o.Key.Length == 0) == true, "mod items: the options are not keyed as variants");
    }

    private static void IndexIds(string root)
    {
        var mod = new TestMod(root, "ids");
        mod.Group("Colour", "Single", "Red", "Blue");
        var guid = new Guid("5b0e8f3a-7c41-4d2e-9a16-c38f02d4e7b5");
        var named = mod.Group("Size", "Multi", "Big");
        named["Id"] = guid.ToString();
        var first = mod.Read();
        var second = mod.Read();

        var option = new OptionRef("#0", "#1");
        Require(first.Ids.Group("#0") != Guid.Empty && first.Ids.Group("#0") == second.Ids.Group("#0")
                && first.Groups.Select(g => g.Id).SequenceEqual(second.Groups.Select(g => g.Id))
                && first.Groups[0].Options.Select(o => o.Id).SequenceEqual(second.Groups[0].Options.Select(o => o.Id)),
            "mod items: groups and options without ids get the same ids every time the mod is read");
        Require(first.Ids.Group(guid.ToString()) == guid && first.Groups.Count == 2 && first.Groups[1] is { Multi: true, Name: "Size" },
            "mod items: a group's own id is kept, and a Multi group stays Multi");
        Require(first.Ids.OptionOf(first.Ids.Place(option)) == option && first.Ids.OptionOf(PackPlace.Default) == OptionRef.Default
                && first.Ids.OptionOf(null) == null && first.Ids.OptionOf(PackPlace.Of(Guid.NewGuid(), Guid.NewGuid())) == null,
            "mod items: a place reads back as the option it names");
    }

    private static void KeptGroups(string root)
    {
        var mod = new TestMod(root, "kept")
            .File("sound/fake/test.scd", [1, 2, 3, 4])
            .File("vfx/fake/test.avfx", [1, 2, 3, 4]);
        mod.ImcGroup("Other parts", 7000, "Body", 1, 2);
        mod.AddGroup(new JObject
        {
            ["Name"] = "Combo",
            ["Type"] = "Combining",
            ["Options"] = new JArray(new JObject { ["Name"] = "X" }, new JObject { ["Name"] = "Y" }),
            ["Containers"] = new JArray(Enumerable.Range(0, 4).Select(_ => new JObject { ["Files"] = new JObject() })),
        });
        mod.Defaults["FileSwaps"] = new JObject { [TopModel] = "chara/equipment/e0001/model/c0101e0001_top.mdl" };
        var read = mod.Read();

        Require(read.KeptGroups.Select(g => g.Name).Order().SequenceEqual(["Combo", "Other parts"]) && read.Groups.Count == 0,
            "mod items: Imc and Combining groups are kept as the mod has them");
        Require(read.Items.Count == 0 && read.OtherRoots.Contains("file:sound/fake/test.scd") && read.OtherRoots.Contains("file:vfx/fake/test.avfx")
                && read.OtherRoots.Contains("meta"),
            $"mod items: sounds, effects and file swaps stay in Other files ({string.Join(", ", read.OtherRoots)})");
    }

    private static void PartToggleGroup(string root)
    {
        var mod = AddTop(new TestMod(root, "parts"));
        mod.ImcGroup("Parts", 6000, "Body", 1, 2);
        mod.ImcGroup("Mixed", 6000, "Body", 3, 4);
        var read = mod.Read();
        Require(read.PartToggles.GetValueOrDefault(1u) == "#0" && read.KeptGroups.Select(g => g.Name).SequenceEqual(["Mixed"]),
            "mod items: an Imc group of single attributes on the item's model is its part toggles; one with a mixed mask is kept");
    }

    /// <summary>
    /// The Parts group a build or a save made for the top (its id is the one a build gives it) reads back as the top's set-up:
    /// the group's name, each option's name by the letter of its tag, and the parts not on by default. A group as made by
    /// default reads as none, and so does a toggle group of the mod's own.
    /// </summary>
    private static void PartsSetupRead(string root)
    {
        var made = PartToggleGroups.IdFor(EquipSlot.Body, 6000).ToString();
        PortItem? TopOf(string name, string id, string group, string[] options, long defaults)
        {
            var mod = AddTop(new TestMod(root, name));
            var parts = mod.ImcGroup(group, 6000, "Body", 1, 4);
            parts["Id"] = id;
            parts["DefaultSettings"] = defaults;
            for (int i = 0; i < options.Length; i++)
                TestMod.Option(parts, i)["Name"] = options[i];
            return mod.Read().Items.SingleOrDefault();
        }

        // Tags a and c; a renamed, c off.
        var top = TopOf("parts-setup", made, "Top Bits", ["Sleeves", "C"], 1);
        var setup = top?.Meta.Parts;
        Require(setup is { LeftOut: false, Name: "Top Bits" } && setup.Parts.Keys.SequenceEqual(["a", "c"])
                && setup.Parts["a"] is { Name: "Sleeves", Off: false } && setup.Parts["c"] is { Name: "", Off: true },
            $"mod items: a Parts group made here reads back as the item's set-up ({setup?.Name}; {string.Join(", ", setup?.Parts.Select(p => $"{p.Key}={p.Value.Name}/{p.Value.Off}") ?? [])})");

        var plain = TopOf("parts-default", made, "Top Parts", ["A", "C"], 3);
        Require(plain != null && plain.Meta.Parts == null, "mod items: a Parts group as made by default reads as no set-up");

        var own = TopOf("parts-own", "6b0e2d94-3c71-4f58-a2e6-81d5c4f7b039", "Top Bits", ["Sleeves", "C"], 1);
        Require(own != null && own.Meta.Parts == null, "mod items: a toggle group of the mod's own gives the item no set-up");

        // What is saved of the item changes with its set-up, so a renamed group is saved again.
        var print = top == null ? string.Empty : ItemFingerprint.Of(top, top.IdentitySlots(), _ => null);
        if (top != null)
            top.Meta.Parts = PartToggleSetup.Normalised(new PartToggleSetup { Name = "Top Pieces" }, PartToggleGroups.DefaultName("Top"));
        Require(top != null && ItemFingerprint.Of(top, top.IdentitySlots(), _ => null) != print, "mod items: the item's print takes in its Parts set-up");
    }

    private static void HairItem(string root)
    {
        var mod = new TestMod(root, "hair")
            .File(HairModel, ModCheckFixtures.Mdl(["/mt_c0101h0005_hir_a.mtrl"]))
            .File(HairModelF, ModCheckFixtures.Mdl(["/mt_c0801h0005_hir_a.mtrl"]))
            .File(HairMaterial, ModCheckFixtures.Mtrl([HairNormal], shader: "hair.shpk"))
            .File(HairMaterialF, ModCheckFixtures.Mtrl([HairNormal], shader: "hair.shpk"))
            .File(HairNormal, ModCheckFixtures.Tex());
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        Require(item?.Subject is FeatureSubject { Kind: SubjectKind.Hair, Id: 5 } hair && hair.Race.RaceCode == "0101"
                && item.Models.Select(m => m.RaceGender.RaceCode).SequenceEqual(["0101", "0801"]),
            "mod items: a hairstyle's models for two races are one item, of the lowest race");
        Require(item?.Materials.SingleOrDefault() is { Name: "mt_c0101h0005_hir_a", ShaderType: ShaderType.Hair },
            $"mod items: each race's copy of a hair material is one set-up, on the hair shader ({string.Join(", ", item?.Materials.Select(m => m.Name) ?? [])})");
        Require(!read.OtherRoots.Contains("set:chara/human/c****/obj/hair/h0005"), "mod items: the hairstyle's entry is not left in Other files");
    }

    private static void WeaponItem(string root)
    {
        var mod = new TestMod(root, "weapon")
            .File("chara/weapon/w0201/obj/body/b0001/model/w0201b0001.mdl", ModCheckFixtures.Mdl(["/mt_w0201b0001_a.mtrl"]))
            .File("chara/weapon/w0201/obj/body/b0001/material/v0001/mt_w0201b0001_a.mtrl", ModCheckFixtures.Mtrl([]));
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        Require(item?.Subject is WeaponSubject { DisplayName: "Sword" } && item.Models.Count == 1
                && item.Materials.SingleOrDefault()?.Name == "mt_w0201b0001_a",
            "mod items: a weapon model is its weapon's item, with its material");
    }

    private static void MinionItem(string root)
    {
        var mod = new TestMod(root, "minion")
            .File("chara/monster/m8002/obj/body/b0001/model/m8002b0001.mdl", ModCheckFixtures.Mdl(["/mt_m8002b0001_a.mtrl"]))
            .File("chara/monster/m8002/obj/body/b0001/material/v0001/mt_m8002b0001_a.mtrl", ModCheckFixtures.Mtrl([]));
        var read = mod.Read();
        var item = read.Items.SingleOrDefault();
        Require(item?.Subject is CreatureSubject { DisplayName: "Fluffy chick", Kind: SubjectKind.Minion } && item.Models.Count == 1
                && item.Materials.SingleOrDefault()?.Name == "mt_m8002b0001_a",
            "mod items: a monster model is the minion that shows it, with its material");
    }

    private static void Placeholder(string root)
    {
        var mod = new TestMod(root, "placeholder")
            .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
            .File(TopNormal, ModCheckFixtures.Tex(16, 16));
        var slot = mod.Read().Items.SingleOrDefault()?.Materials.SingleOrDefault()?.Textures.SingleOrDefault();
        Require(slot is { UseWhiteDummy: true, Type: TextureType.Normal }, "mod items: a 16 x 16 texture reads as a placeholder");
    }

    private static void Metadata(string root)
    {
        const ulong eqp = 0x1_0000_0001UL;
        var mod = AddTop(new TestMod(root, "metadata"))
            .File(HairModel, ModCheckFixtures.Mdl(["/mt_c0101h0005_hir_a.mtrl"]))
            .File("chara/human/c0101/skeleton/hair/h7480/skl_c0101h7480.sklb", [1, 2, 3, 4])
            .File("chara/human/c0101/skeleton/hair/h7480/phy_c0101h7480.phyb", [1, 2, 3, 4]);
        mod.Defaults["Manipulations"] = new JArray(
            Manipulation("Eqp", new JObject { ["Entry"] = eqp, ["SetId"] = 6000, ["Slot"] = "Body" }),
            Manipulation("Est", new JObject { ["Entry"] = 42, ["Gender"] = "Male", ["Race"] = "Midlander", ["SetId"] = 5, ["Slot"] = "Hair" }),
            Manipulation("Eqdp", new JObject { ["Entry"] = 1, ["Gender"] = "Female", ["Race"] = "Miqote", ["SetId"] = 6000, ["Slot"] = "Body" }),
            Manipulation("Eqdp", new JObject { ["Entry"] = 8, ["Gender"] = "Male", ["Race"] = "Elezen", ["SetId"] = 6000, ["Slot"] = "Body" }));
        var read = mod.Read();

        var top = read.Items.SingleOrDefault(i => i.Key == 1);
        var hair = read.Items.SingleOrDefault(i => i.Subject.Kind == SubjectKind.Hair);
        Require(top?.Meta.EqpEntry == eqp, $"mod items: an EQP entry on the item's set and slot is its EQP, all 64 bits ({top?.Meta.EqpEntry})");
        Require(top != null && top.Meta.VanillaModelsOff.SetEquals(["0801"]),
            $"mod items: an EQDP entry without the model bit switches that race's own model off ({string.Join(", ", top?.Meta.VanillaModelsOff ?? [])})");
        Require(hair?.Meta.EstByRace.GetValueOrDefault("0101") == 42 && hair.Meta.EstByRace.Count == 1,
            "mod items: an EST entry on the hairstyle is its skeleton for that race");
        var midlander = RaceInfo.FromCode(101)!.Value;
        Require(hair != null && hair.Meta.ShipsHairSkeleton(midlander, 7480) && !hair.Meta.ShipsHairSkeleton(midlander, 7481)
                && hair.Meta.ModHairSkeletons.Count == 1 && top?.Meta.ModHairSkeletons.Count == 0,
            $"mod items: a hair skeleton the mod maps counts as the hair's own ({string.Join(", ", hair?.Meta.ModHairSkeletons ?? [])})");
        Require(!ItemFingerprint.Of(hair!, [], _ => null).Contains(nameof(ItemMeta.ModHairSkeletons)),
            "mod items: the mod's own hair skeletons are not part of what the item is set up to make");
        Require(read.OtherRoots.Contains("meta"), "mod items: the metadata entry stays in Other files");
    }

    private static void AddedItemNoFiles(string root)
    {
        var added = new AddedItem { Key = 1, Name = "Top", Models = [TopModel] };
        var read = new TestMod(root, "added").Read([added]);
        var item = read.Items.SingleOrDefault();
        Require(item?.Subject.DisplayName == "Top" && item.Models.Count == 1 && item.Models.All(m => m.SourcePath.Length == 0),
            "mod items: an item added with no files yet is still an item, its models without a file");
    }

    private static void AddedItemWins(string root)
    {
        var mod = new TestMod(root, "added-wins").File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]));
        var read = mod.Read([new AddedItem { Key = 7, Name = "Dyed Top", Models = [TopModel] }]);
        Require(read.Items.SingleOrDefault()?.Key == 7u && read.RootsByItem.ContainsKey(7u),
            "mod items: the item a model was added as wins over the first item of its set");
    }

    private static void Emote(string root)
    {
        const string male = "chara/human/c0101/animation/a0001/bt_common/emote/fake_dance.pap";
        const string female = "chara/human/c0201/animation/a0001/bt_common/emote/fake_dance.pap";
        var mod = new TestMod(root, "emote")
            .File(male, [1, 2, 3, 4])
            .File(female, [1, 2, 3, 5])
            .File("chara/human/c0101/animation/a0001/bt_common/emote/not_an_emote.pap", [1, 2, 3, 6]);
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        var animation = item?.Animation;
        Require(animation != null && animation.Timelines.FirstOrDefault()?.Key == "emote/fake_dance"
                && animation.Races.SequenceEqual(["0101", "0201"])
                && animation.Timelines[0].PapSource == Path.Combine(mod.Folder, male.Replace('/', Path.DirectorySeparatorChar))
                && animation.Timelines[0].Races == null,
            "mod items: an emote's animations for two races are one item, with those races");
        Require(!read.OtherRoots.Contains("file:chara/human/c****/animation/a0001/bt_common/emote/fake_dance.pap")
                && read.OtherRoots.Contains("file:chara/human/c****/animation/a0001/bt_common/emote/not_an_emote.pap"),
            "mod items: an animation no emote plays stays in Other files");
    }

    private static void EmoteEntries(string root)
    {
        // Each timeline's file is an entry of its own; the item's Files switch opens only the first.
        const string loop = "chara/human/c0101/animation/a0001/bt_common/emote/fake_dance.pap";
        const string start = "chara/human/c0101/animation/a0001/bt_common/emote/fake_dance_start.pap";
        var mod = new TestMod(root, "emote-entries")
            .File(loop, [1, 2, 3, 4])
            .File(start, [1, 2, 3, 5]);
        var read = mod.Read();

        var item = read.Items.SingleOrDefault();
        var roots = item == null ? [] : read.RootsByItem.GetValueOrDefault(item.Key) ?? [];
        Require(roots.Count == 2 && roots.All(read.OtherRoots.Contains),
            $"mod items: an item made of several entries keeps each listed in Other files ({string.Join(", ", read.OtherRoots)})");
    }

    /// <summary>A material provided elsewhere has no file: its record brings it back, its textures from the mod's own files.</summary>
    private static void ProvidedMaterialRead(string root)
    {
        var mod = new TestMod(root, "provided")
            .File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
            .File(TopNormal, ModCheckFixtures.Tex());
        var subject = mod.Read().Items.Single().Subject;
        var set = new MaterialSetup { Name = "mt_c0101e6000_top_a", ShaderType = ShaderType.Character, Provided = true };
        set.Textures.Add(new TextureSlot { Type = TextureType.Normal, GamePath = TopNormal, SourcePath = @"C:\made\up\n.png" });
        var record = ProvidedMaterial.Of(new PortItem(subject), set, OptionRef.Default);
        Require(record.Material.Textures.Single().SourcePath.Length == 0, "mod items: a provided material's record keeps no source file");

        var (_, graph, meta) = mod.Open();
        var read = ModItemReader.Read(graph, meta, [], new FakeCatalog(), [record]);
        var item = read.Items.Single();
        var material = item.Materials.SingleOrDefault();
        var slot = material?.Textures.SingleOrDefault();
        Require(material is { Provided: true } && slot?.SourcePath.EndsWith("_top_n.tex", StringComparison.OrdinalIgnoreCase) == true,
            $"mod items: a provided material is read back with the mod's textures ({slot?.SourcePath})");
        Require(item.Models.Single().MaterialLinks.SequenceEqual([0]), "mod items: a mesh naming a provided material is linked to it");

        // A woman's gear names its material for c0201, and the record keeps that name.
        var woman = new TestMod(root, "provided-female")
            .File(TopModelF, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"]))
            .File(TopNormal, ModCheckFixtures.Tex());
        set.Name = "mt_c0201e6000_top_a";
        var (_, graphF, metaF) = woman.Open();
        var female = ModItemReader.Read(graphF, metaF, [], new FakeCatalog(), [ProvidedMaterial.Of(new PortItem(subject) { Materials = { set } }, set, OptionRef.Default)]);
        Require(female.Items.Single().Models.Single().MaterialLinks.SequenceEqual([0]),
            "mod items: a woman's mesh is linked to its provided material");
        Require(read.OtherRoots.Count == 0, $"mod items: a provided material's textures are the item's ({string.Join(", ", read.OtherRoots)})");
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    /// <summary>A top for Midlander, with its material and a normal.</summary>
    private static TestMod AddTop(TestMod mod)
        => mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]))
              .File(TopMaterial, ModCheckFixtures.Mtrl([TopNormal]))
              .File(TopNormal, ModCheckFixtures.Tex());

    private static JObject Manipulation(string type, JObject body) => new() { ["Type"] = type, ["Manipulation"] = body };

    /// <summary>A made-up mod folder: files written to disk and listed in a meta.json kept in memory.</summary>
    internal sealed class TestMod
    {
        private readonly JArray _groups = [];

        public TestMod(string root, string name)
        {
            Folder = Path.Combine(root, name);
            Directory.CreateDirectory(Folder);
        }

        public string Folder { get; }

        public JObject Defaults { get; } = new() { ["Files"] = new JObject() };

        /// <summary>The sidecar's replacements the graph is built with.</summary>
        public List<ResourceReplacement> Replacements { get; } = new();

        /// <summary>The files the sidecar's ledger keeps (comparison keys): never listed as unused.</summary>
        public IReadOnlySet<string>? Kept { get; set; }

        /// <summary>Writes a file and lists it in the default files, or in <paramref name="option"/> (in a folder of its name).</summary>
        public TestMod File(string gamePath, byte[] content, JObject? option = null, string? rel = null)
        {
            rel ??= option == null ? gamePath : $"{(string)option["Name"]!}/{gamePath}";
            var full = Path.Combine(Folder, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllBytes(full, content);
            ((JObject)(option ?? Defaults)["Files"]!)[gamePath] = rel;
            return this;
        }

        public JObject Group(string name, string type, params string[] options)
            => AddGroup(new JObject
            {
                ["Name"] = name,
                ["Type"] = type,
                ["Options"] = new JArray(options.Select(o => new JObject { ["Name"] = o, ["Files"] = new JObject() })),
            });

        public JObject ImcGroup(string name, int setId, string slot, params int[] masks)
            => AddGroup(new JObject
            {
                ["Name"] = name,
                ["Type"] = "Imc",
                ["Identifier"] = new JObject
                {
                    ["ObjectType"] = "Equipment", ["PrimaryId"] = setId, ["SecondaryId"] = 0, ["Variant"] = 1,
                    ["EquipSlot"] = slot, ["BodySlot"] = "Unknown",
                },
                ["DefaultEntry"] = new JObject { ["MaterialId"] = 1, ["AttributeMask"] = 0 },
                ["Options"] = new JArray(masks.Select((m, i) => new JObject { ["Name"] = $"Part {i + 1}", ["AttributeMask"] = m })),
            });

        public JObject AddGroup(JObject group)
        {
            _groups.Add(group);
            return group;
        }

        public static JObject Option(JObject group, int index) => (JObject)((JArray)group["Options"]!)[index];

        public ModItems Read(IReadOnlyList<AddedItem>? added = null, FakeVanillaFiles? vanilla = null, IItemCatalog? catalog = null)
            => Open(added, vanilla, catalog).Items;

        /// <summary>The mod read as the window reads it: its items, and the graph and meta.json they were read from.</summary>
        public (ModItems Items, ResourceGraph Graph, PenumbraModMeta Meta) Open(IReadOnlyList<AddedItem>? added = null, FakeVanillaFiles? vanilla = null,
            IItemCatalog? catalog = null)
        {
            added ??= [];
            var meta = PenumbraModMeta.Parse(new JObject
            {
                ["FileVersion"] = 3, ["Name"] = "Test Mod", ["DefaultData"] = Defaults.DeepClone(), ["Groups"] = _groups.DeepClone(),
            }.ToString());
            var graph = ResourceGraphBuilder.Build(GraphInput.ForMod(Folder, meta, added, Replacements, null, 1, kept: Kept),
                new ModFileFactsCache(), vanilla ?? new FakeVanillaFiles(), CancellationToken.None);
            return (ModItemReader.Read(graph, meta, added, catalog ?? new FakeCatalog()), graph, meta);
        }
    }

    /// <summary>The game's items as far as these scenarios need them.</summary>
    private sealed class FakeCatalog : IItemCatalog
    {
        private static readonly GameDataService.GameItem Top = new() { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body };
        private static readonly GameDataService.GameItem Bottoms = new() { RowId = 2, Name = "Bottoms", ModelId = 6000, Slot = EquipSlot.Legs };
        private static readonly GameDataService.GameItem DyedTop = new() { RowId = 7, Name = "Dyed Top", ModelId = 6000, Slot = EquipSlot.Body };
        private static readonly WeaponModel Sword = new(3, "Sword", 0, "Gladiator's Arm", 201, 1, 1, false);
        private static readonly AnimationTarget Dance = new(AnimationSubject.EmoteTag | 900, "Fake Dance", 0, "/fakedance",
            [new AnimationTimelineRef(1, "emote/fake_dance", "Loop", true, null),
             new AnimationTimelineRef(2, "emote/fake_dance_start", "Start", true, null)]);

        private static readonly GameDataService.GameItem[] Items = [Top, Bottoms, DyedTop];

        public bool Ready => true;

        public GameDataService.GameItem? Gear(EquipSlot slot, ushort setId)
            => Items.Where(i => i.Slot == slot && i.ModelId == setId).MinBy(i => i.RowId);

        public WeaponModel? Weapon(ushort id, ushort body) => id == Sword.Id && body == Sword.Body ? Sword : null;

        private static readonly CreatureModel Chick = new(CreatureKind.Minion, 21, "Fluffy chick", 0, false, 8002, 1, 1, null);

        public CreatureModel? Creature(GameModelKind kind, ushort id, ushort body, EquipSlot? part)
            => kind == GameModelKind.Monster && id == Chick.Id && body == Chick.Body ? Chick : null;

        public AnimationTarget? AnimationFor(string timelineKey) => Dance.Timelines.Any(t => t.Key == timelineKey) ? Dance : null;

        public bool Has(FeatureSubject feature) => feature.Kind != SubjectKind.Body || RaceInfo.SkinOwner(feature.Race) == feature.Race;

        public PortSubject? Subject(uint key)
        {
            if (Items.FirstOrDefault(i => i.RowId == key) is { } item)
                return new GearSubject(item);
            if (key == Sword.RowId)
                return new WeaponSubject(Sword);
            if (key == Dance.Key)
                return new AnimationSubject(Dance);
            if (key == CreatureSubject.KeyOf(Chick))
                return new CreatureSubject(Chick);
            return FeatureSubject.TryDecode(key, out var feature) ? feature : null;
        }
    }
}
