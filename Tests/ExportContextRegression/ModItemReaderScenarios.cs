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
        Scenarios.Run(() => IndexIds(root));                // Review Focus 4
        Scenarios.Run(() => KeptGroups(root));
        Scenarios.Run(() => PartToggleGroup(root));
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

    /// <summary>A material pasted into options of a group: the same .mtrl in the default files and in two options, each its own file.</summary>
    private static void MaterialCopiedIntoOptions(string root)
    {
        var mod = new TestMod(root, "option-copies");
        var looks = mod.Group("Looks", "Single", "Plain", "Shiny");
        var material = ModCheckFixtures.Mtrl([TopNormal]);
        mod.File(TopModel, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"])).File(TopNormal, ModCheckFixtures.Tex())
            .File(TopMaterial, material).File(TopMaterial, material, TestMod.Option(looks, 0)).File(TopMaterial, material, TestMod.Option(looks, 1));
        var item = mod.Read().Items.SingleOrDefault();
        var setUp = item?.Materials.SingleOrDefault();
        Require(item?.Meta.Option == PackPlace.Default && setUp is { Option: null },
            $"mod items: a material copied into options stays one set-up, the default files' own ({item?.Materials.Count} set-up(s), {setUp?.Option ?? "null"})");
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
