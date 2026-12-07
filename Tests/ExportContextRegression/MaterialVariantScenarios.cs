using System.Text.Json.Nodes;
using InstantEdit.Services.Materials;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The Material window's "Save as variant": the group a material's variants go into (made once,
/// found again by its marker), the options it gets, where their files go, and that the original
/// file, the mod's other groups and every collection's default stay as they were.
/// </summary>
internal static class MaterialVariantScenarios
{
    public static void Run(string testRoot)
    {
        const string material = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl";
        const string other = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_b.mtrl";
        const string texture = "chara/equipment/e0001/texture/v01_c0101e0001_top_fx.tex";
        const string shared = @"Files\materials\top_a.mtrl";
        const string groupName = "mt_c0101e0001_top_a variants";

        var root = Path.Combine(testRoot, "VariantMod");
        Directory.CreateDirectory(Path.Combine(root, "Files", "materials"));
        File.WriteAllText(Path.Combine(root, shared), "original");
        File.WriteAllText(Path.Combine(root, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = Guid.NewGuid(),
            ["Name"] = "Variant Mod",
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [material] = shared } },
            ["Groups"] = new JsonArray(
                new JsonObject
                {
                    ["Type"] = "Single",
                    ["Id"] = Guid.NewGuid(),
                    ["Name"] = "Style",
                    ["Priority"] = 3,
                    ["DefaultSettings"] = 1,
                    ["Options"] = new JsonArray(
                        new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "Plain" },
                        new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "Fancy", ["Files"] = new JsonObject { [other] = @"Files\materials\top_b.mtrl" } }),
                },
                // A group of the user's own that only shares the name a new variant group would get.
                new JsonObject
                {
                    ["Type"] = "Multi",
                    ["Id"] = Guid.NewGuid(),
                    ["Name"] = groupName,
                    ["Priority"] = 7,
                    ["Options"] = new JsonArray(new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "Extra" }),
                }),
        }.ToJsonString());

        var meta = PenumbraModMeta.Load(root);
        Require(MaterialVariants.FindGroup(meta, material) == null && MaterialVariants.SuggestName(meta, material) == "Variant"
                && MaterialVariants.NewGroupName(meta, material) == groupName + " 2",
            "a mod without variants of the material has no group for them; the new one is named after the material, numbered past a group of that name");
        Require(MaterialVariants.NameProblem(meta, material, "  ") != null && MaterialVariants.NameProblem(meta, material, "original") != null
                && MaterialVariants.NameProblem(meta, material, new string('x', 121)) != null && MaterialVariants.NameProblem(meta, material, "Red") == null,
            "a variant needs a name, and not the one the mod's own material has");

        // The first variant makes the group: Original first and picked by default, above every other group.
        var red = MaterialVariants.WriteInto(root, "Red", [(material, "red"u8.ToArray()), (texture, "pattern"u8.ToArray())]);
        var after = PenumbraModMeta.Load(root);
        var group = after.FindGroupView(red.GroupId);
        var json = Group(root, red.GroupId);
        Require(red.NewGroup && red.GroupName == groupName + " 2" && group is { Type: ModGroupType.Single }
                && group.Options.Select(o => o.Name).SequenceEqual([MaterialVariants.OriginalOption, "Red"]),
            "the first variant makes a single-select group with Original and the variant");
        Require((int?)json["DefaultSettings"] == 0 && (int?)json["Priority"] == 8
                && ((string?)json["Description"])?.StartsWith(ModOptionGroups.VariantGroupDescriptionPrefix, StringComparison.Ordinal) == true
                && ((string?)json["Description"])?.EndsWith(" -> " + material, StringComparison.Ordinal) == true,
            "collections that never chose keep the mod's own material, and the group wins over the mod's other groups");
        var original = group!.Options[0].Ref;
        Require(!after.FilesOf(original).Any(), "Original carries no file, so the mod's own material shows with it");
        after.TryGetFile(red.Option, material, out var redRel);
        Require(red.Files.Count == 2 && PathNormalizer.SameRel(redRel, red.Files[0].RelPath)
                && PathNormalizer.SameRel(redRel, ModWriter.ReplacementRel(after, material, red.Option))
                && after.TryGetFile(red.Option, texture, out var redTex) && PathNormalizer.SameRel(redTex, red.Files[1].RelPath)
                && File.ReadAllText(red.Files[0].DiskPath) == "red" && File.ReadAllText(red.Files[1].DiskPath) == "pattern",
            "the variant's material and its new texture are written into the option's folder, and the option points at them");
        Require(File.ReadAllText(Path.Combine(root, shared)) == "original" && after.TryGetFile(OptionRef.Default, material, out var defaultRel) && defaultRel == shared
                && after.Groups.Count == 3 && after.FindGroupView(after.Groups[1].Id)!.Options.Count == 1,
            "the original file, the default files and the mod's other groups stay as they were");
        Require(File.Exists(Path.Combine(root, "meta.json" + PenumbraModMeta.BackupSuffix)), "meta.json as it was is kept beside it");
        Require(MaterialVariants.NameProblem(after, material, "RED") != null && MaterialVariants.SuggestName(after, material) == "Variant",
            "a name the group has already is refused");

        // The next variant joins the same group, also once the group is renamed in Penumbra.
        var renamed = PenumbraModMeta.Load(root);
        renamed.RenameGroup(red.GroupId, "Colours");
        renamed.Save(root, backupFirst: false);
        var blue = MaterialVariants.WriteInto(root, "Blue", [(material, "blue"u8.ToArray())]);
        after = PenumbraModMeta.Load(root);
        Require(!blue.NewGroup && blue.GroupId == red.GroupId && blue.GroupName == "Colours"
                && after.FindGroupView(red.GroupId)!.Options.Select(o => o.Name).SequenceEqual([MaterialVariants.OriginalOption, "Red", "Blue"])
                && (int?)Group(root, red.GroupId)["DefaultSettings"] == 0,
            "another variant joins the group, found by its marker, and the group's default stays Original");
        Require(after.TryGetFile(blue.Option, material, out var blueRel) && !PathNormalizer.SameRel(blueRel, redRel)
                && File.ReadAllText(red.Files[0].DiskPath) == "red" && File.ReadAllText(blue.Files[0].DiskPath) == "blue",
            "each variant has its own file");
        Require(MaterialVariants.FindGroup(after, other) == null, "another material of the mod has no variant group yet");

        // A variant that can't be written leaves no file behind and meta.json as it was.
        var before = File.ReadAllText(Path.Combine(root, "meta.json"));
        var greenTexture = Path.Combine(root, "Colours", "Green", texture.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(greenTexture);   // a folder where the texture would go: it can't be written
        Require(Throws<IOException>(() => MaterialVariants.WriteInto(root, "Green", [(material, "x"u8.ToArray()), (texture, "y"u8.ToArray())])),
            "a variant whose file can't be written fails");
        Require(File.ReadAllText(Path.Combine(root, "meta.json")) == before
                && !File.Exists(Path.Combine(root, "Colours", "Green", material.Replace('/', Path.DirectorySeparatorChar))),
            "the files written are deleted again and meta.json is not touched");
        Require(Throws<InvalidOperationException>(() => MaterialVariants.WriteInto(root, "Original", [(material, "x"u8.ToArray())]))
                && File.ReadAllText(Path.Combine(root, "meta.json")) == before,
            "a name that can't be used writes nothing");
        Require(!Directory.EnumerateFiles(root, "*" + PenumbraModMeta.TempSuffix, SearchOption.AllDirectories).Any(), "no half-written file is left behind");

        var merged = MergedMod(testRoot);
        AMergedGroupIsFound(merged);
        AVariantJoinsTheOptionOfItsName(merged);
        ANameThatAlreadyHasThisMaterialIsRefused(merged);
        ARenamedDefaultOptionIsRefused(testRoot);
    }

    /// <summary>
    /// A variant group whose default option ("Original" once) was renamed in Penumbra and moved: the
    /// name of the option Penumbra picks by default is refused as "Original" is; the group's other names still join.
    /// </summary>
    private static void ARenamedDefaultOptionIsRefused(string testRoot)
    {
        var root = Path.Combine(testRoot, "RenamedDefaultVariantMod");
        Directory.CreateDirectory(Path.Combine(root, "Shine"));
        File.WriteAllText(Path.Combine(root, "Shine", "top_a.mtrl"), "top less");
        File.WriteAllText(Path.Combine(root, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = "8d3f0a52-6c19-4e7b-b2a4-91e5c07d3b40",
            ["Name"] = "Renamed Default Variant Mod",
            ["Groups"] = new JsonArray(new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = "8d3f0a52-6c19-4e7b-b2a4-91e5c07d3b41",
                ["Name"] = "Shine",
                ["Description"] = ModOptionGroups.VariantGroupDescriptionPrefix + "Shine -> " + TopMaterial,
                ["Priority"] = 1,
                ["DefaultSettings"] = 1,
                ["Options"] = new JsonArray(
                    new JsonObject
                    {
                        ["Id"] = "8d3f0a52-6c19-4e7b-b2a4-91e5c07d3b42",
                        ["Name"] = "Less Glossy",
                        ["Files"] = new JsonObject { [TopMaterial] = @"Shine\top_a.mtrl" },
                    },
                    new JsonObject { ["Id"] = "8d3f0a52-6c19-4e7b-b2a4-91e5c07d3b43", ["Name"] = "Plain" },
                    new JsonObject { ["Id"] = "8d3f0a52-6c19-4e7b-b2a4-91e5c07d3b44", ["Name"] = "Matte" }),
            }),
        }.ToJsonString());
        var meta = PenumbraModMeta.Load(root);
        var before = File.ReadAllText(Path.Combine(root, "meta.json"));
        Require(MaterialVariants.NameProblem(meta, TopMaterial, "Plain") == "\"Plain\" is the mod's own material. Pick another name."
                && MaterialVariants.NameProblem(meta, TopMaterial, " plain ") != null
                && Throws<InvalidOperationException>(() => MaterialVariants.WriteInto(root, "Plain", [(TopMaterial, "x"u8.ToArray())]))
                && File.ReadAllText(Path.Combine(root, "meta.json")) == before,
            "the group's default option, renamed, is refused as Original is");
        Require(MaterialVariants.NameProblem(meta, TopMaterial, "Matte") == null && MaterialVariants.NameProblem(meta, TopMaterial, MaterialVariants.OriginalOption) != null,
            "another option of the group still takes the variant, and Original is still refused");
    }

    private const string MergedGroupId = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a10";
    private const string LessGlossyId  = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a12";
    private const string TopMaterial   = "chara/equipment/e0404/material/v0001/mt_c0101e0404_top_a.mtrl";
    private const string DwnMaterial   = "chara/equipment/e0404/material/v0001/mt_c0101e0404_dwn_a.mtrl";
    private const string ShoMaterial   = "chara/equipment/e0404/material/v0001/mt_c0101e0404_sho_a.mtrl";
    private const string GlvMaterial   = "chara/equipment/e0404/material/v0001/mt_c0101e0404_glv_a.mtrl";
    private const string MetMaterial   = "chara/equipment/e0404/material/v0001/mt_c0101e0404_met_a.mtrl";
    private const string MetModel      = "chara/equipment/e0404/model/c0101e0404_met.mdl";

    /// <summary>
    /// A mod whose variant groups were dragged into one: a Single group keeping the marker of the
    /// first material only, whose "Less Glossy" maps two materials and "Matte" a third; and a Single
    /// group of the user's own, without a marker, that switches a fourth; and a sizes group, marked
    /// for a model, whose options carry the model's material as well.
    /// </summary>
    private static string MergedMod(string testRoot)
    {
        var root = Path.Combine(testRoot, "MergedVariantMod");
        Directory.CreateDirectory(Path.Combine(root, "Gloss", "Less Glossy"));
        Directory.CreateDirectory(Path.Combine(root, "Gloss", "Matte"));
        File.WriteAllText(Path.Combine(root, "Gloss", "Less Glossy", "top_a.mtrl"), "top less");
        File.WriteAllText(Path.Combine(root, "Gloss", "Less Glossy", "dwn_a.mtrl"), "dwn less");
        File.WriteAllText(Path.Combine(root, "Gloss", "Matte", "sho_a.mtrl"), "sho matte");
        Directory.CreateDirectory(Path.Combine(root, "Gloves"));
        File.WriteAllText(Path.Combine(root, "Gloves", "glv_a.mtrl"), "glv long");
        Directory.CreateDirectory(Path.Combine(root, "Hat sizes"));
        File.WriteAllText(Path.Combine(root, "Hat sizes", "met_small.mdl"), "met small");
        File.WriteAllText(Path.Combine(root, "Hat sizes", "met_a.mtrl"), "met");
        File.WriteAllText(Path.Combine(root, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a00",
            ["Name"] = "Merged Variant Mod",
            ["Groups"] = new JsonArray(new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a30",
                ["Name"] = "Hat sizes",
                ["Description"] = ModOptionGroups.VariantGroupDescriptionPrefix + "Hat sizes -> " + MetModel,
                ["Priority"] = 3,
                ["DefaultSettings"] = 0,
                ["Options"] = new JsonArray(
                    new JsonObject { ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a31", ["Name"] = "None" },
                    new JsonObject
                    {
                        ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a32",
                        ["Name"] = "Small",
                        ["Files"] = new JsonObject
                        {
                            [MetModel] = @"Hat sizes\met_small.mdl",
                            [MetMaterial] = @"Hat sizes\met_a.mtrl",
                        },
                    }),
            }, new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a20",
                ["Name"] = "Gloves",
                ["Description"] = "Pick the glove length.",
                ["Priority"] = 2,
                ["DefaultSettings"] = 0,
                ["Options"] = new JsonArray(
                    new JsonObject { ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a21", ["Name"] = "Short" },
                    new JsonObject
                    {
                        ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a22",
                        ["Name"] = "Long",
                        ["Files"] = new JsonObject { [GlvMaterial] = @"Gloves\glv_a.mtrl" },
                    }),
            }, new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = MergedGroupId,
                ["Name"] = "Gloss",
                ["Description"] = ModOptionGroups.VariantGroupDescriptionPrefix + "mt_c0101e0404_top_a variants -> " + TopMaterial,
                ["Priority"] = 1,
                ["DefaultSettings"] = 0,
                ["Options"] = new JsonArray(
                    new JsonObject { ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a11", ["Name"] = MaterialVariants.OriginalOption },
                    new JsonObject
                    {
                        ["Id"] = LessGlossyId,
                        ["Name"] = "Less Glossy",
                        ["Files"] = new JsonObject
                        {
                            [TopMaterial] = @"Gloss\Less Glossy\top_a.mtrl",
                            [DwnMaterial] = @"Gloss\Less Glossy\dwn_a.mtrl",
                        },
                    },
                    new JsonObject
                    {
                        ["Id"] = "c4e81f6a-27b9-4d03-9a5e-3f0b6d2c7a13",
                        ["Name"] = "Matte",
                        ["Files"] = new JsonObject { [ShoMaterial] = @"Gloss\Matte\sho_a.mtrl" },
                    }),
            }),
        }.ToJsonString());
        return root;
    }

    private static void AMergedGroupIsFound(string root)
    {
        var meta = PenumbraModMeta.Load(root);
        Require(MaterialVariants.FindGroup(meta, TopMaterial)?.Id == MergedGroupId && MaterialVariants.FindGroup(meta, DwnMaterial)?.Id == MergedGroupId,
            "a group variant groups were merged into is found for each of its materials, also those its marker doesn't name");
        Require(MaterialVariants.FindGroup(meta, GlvMaterial) == null,
            "a Single group of the user's own that switches the material is not a variant group");
        Require(MaterialVariants.FindGroup(meta, MetMaterial) == null,
            "a sizes group, marked for a model, whose options carry the material is not a variant group");
    }

    private static void AVariantJoinsTheOptionOfItsName(string root)
    {
        var meta = PenumbraModMeta.Load(root);
        Require(MaterialVariants.NameProblem(meta, ShoMaterial, "Less Glossy") == null && MaterialVariants.NameProblem(meta, ShoMaterial, "less glossy") == null,
            "a name the group has is fine for a material its option doesn't switch yet");

        var written = MaterialVariants.WriteInto(root, "less glossy", [(ShoMaterial, "sho less"u8.ToArray())]);
        var after = PenumbraModMeta.Load(root);
        var group = after.FindGroupView(MergedGroupId)!;
        var less = new OptionRef(MergedGroupId, LessGlossyId);
        Require(!written.NewGroup && written.GroupId == MergedGroupId && written.OptionName == "Less Glossy"
                && written.Option == less && after.Groups.Count == 3
                && group.Options.Select(o => o.Name).SequenceEqual([MaterialVariants.OriginalOption, "Less Glossy", "Matte"]),
            "the variant joins the option of its name: no new option or group");
        Require(after.TryGetFile(less, ShoMaterial, out var rel) && PathNormalizer.SameRel(rel, written.Files[0].RelPath)
                && File.ReadAllText(written.Files[0].DiskPath) == "sho less"
                && after.TryGetFile(less, TopMaterial, out var top) && top == @"Gloss\Less Glossy\top_a.mtrl"
                && after.TryGetFile(less, DwnMaterial, out var dwn) && dwn == @"Gloss\Less Glossy\dwn_a.mtrl"
                && after.TryGetFile(group.Options[2].Ref, ShoMaterial, out var matte) && matte == @"Gloss\Matte\sho_a.mtrl",
            "that option now switches the material too, and keeps the files it had");
    }

    private static void ANameThatAlreadyHasThisMaterialIsRefused(string root)
    {
        var meta = PenumbraModMeta.Load(root);
        var before = File.ReadAllText(Path.Combine(root, "meta.json"));
        Require(MaterialVariants.NameProblem(meta, TopMaterial, "Less Glossy") != null
                && Throws<InvalidOperationException>(() => MaterialVariants.WriteInto(root, "Less Glossy", [(TopMaterial, "x"u8.ToArray())]))
                && File.ReadAllText(Path.Combine(root, "meta.json")) == before,
            "a name whose option switches this material already is refused");
    }

    private static JsonObject Group(string root, string id)
        => (JsonNode.Parse(File.ReadAllText(Path.Combine(root, "meta.json")))!["Groups"] as JsonArray)!
            .OfType<JsonObject>().Single(group => string.Equals((string?)group["Id"], id, StringComparison.OrdinalIgnoreCase));

    private static bool Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }
}
