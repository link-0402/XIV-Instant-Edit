using System.Text.Json.Nodes;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// A mashup into a mod the user already has lays out only its own group, and the generated attribute
/// groups belong to an item (set ID and slot), not to one race's model of it.
/// </summary>
internal static class MashupSharedGroupScenarios
{
    private const string MashupName = "Ring Mod Mashup";
    private const string FirstRace = "chara/equipment/e0123/model/c0201e0123_top.mdl";
    private const string SecondRace = "chara/equipment/e0123/model/c0401e0123_top.mdl";

    public static void Run(string root)
    {
        CleanupLeavesExistingMappings(Path.Combine(root, "SharedGroupCleanup"));
        SecondRaceMergesIntoOneGroup(Path.Combine(root, "SharedGroupSecondRace"));
        ReExportReplacesOwnShare(Path.Combine(root, "SharedGroupReExport"));
        LegacyRaceMarkersStayManaged(Path.Combine(root, "SharedGroupLegacy"));
        StableOptionOrder(Path.Combine(root, "SharedGroupOrder"));
        ImcRefusalRemovesSharedGroup(Path.Combine(root, "SharedGroupImcRefusal"));
        KeeperMappedByAnotherGroup(Path.Combine(root, "SharedGroupKeeper"));
        EmptyFoldersOutsideGroupStay(Path.Combine(root, "SharedGroupFolders"));
        LostSharesKeepOptions(Path.Combine(root, "SharedGroupLostShares"));
        ZeroTagsRemoveShare(Path.Combine(root, "SharedGroupZeroTags"));
        MashupGetsOwnShare(Path.Combine(root, "SharedGroupMashupShare"));
        UntaggedMashupKeepsOriginalShare(Path.Combine(root, "SharedGroupUntaggedMashup"));
        RenamedOptionsKeepNames(Path.Combine(root, "SharedGroupRenamed"));
        FailedWriteIsReported(Path.Combine(root, "SharedGroupFailedWrite"));
    }

    private static void WriteMod(string folder, params JsonObject[] groups)
    {
        Directory.CreateDirectory(folder);
        var meta = ModMetadata.CreateV4ModMetadata("Ring Mod", "Author", "", "1.0", new JsonObject());
        meta["Groups"] = new JsonArray(groups.Select(group => (JsonNode)group).ToArray());
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta.ToJsonString());
    }

    private static JsonObject Group(string name, string option, string gamePath, string relative)
        => new()
        {
            ["Id"] = Guid.NewGuid(),
            ["Type"] = "Single",
            ["Name"] = name,
            ["Options"] = new JsonArray(new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Name"] = option,
                ["Files"] = new JsonObject { [gamePath] = relative },
            }),
        };

    private static void WriteFile(string folder, string relative, string content)
    {
        var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string FileOf(JsonNode meta, int group, string gamePath)
        => meta["Groups"]![group]!["Options"]![0]!["Files"]![gamePath]!.GetValue<string>();

    private static void CleanupLeavesExistingMappings(string mod)
    {
        const string userGame = "chara/common/texture/ring_mod_a.tex";
        const string mashupGame = "chara/common/texture/ring_mod_b.tex";
        const string userRelative = "Ring Group/Ring Option/chara/common/texture/ring_mod_a.tex";
        const string mashupRelative = "Files/xiv-instant-edit/mashups/0123456789ab/ring_mod_b.tex";
        WriteFile(mod, userRelative, "user file");
        WriteFile(mod, mashupRelative, "mashup file");
        WriteMod(mod,
            Group("Ring Group", "Ring Option", userGame, userRelative),
            Group(MashupName, "Mashup", mashupGame, mashupRelative));

        var result = ModCleanup.NormalizeAndDeduplicateModForRegression(mod, "ring-mod", MashupName);
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        Require(result.Warnings.Count == 0 && FileOf(meta, 0, userGame) == userRelative &&
                File.Exists(Path.Combine(mod, "Ring Group", "Ring Option", "chara", "common", "texture", "ring_mod_a.tex")),
            $"mashup cleanup: the user's own mapping and file stay where they are ({string.Join("; ", result.Warnings)})");
        var moved = FileOf(meta, 1, mashupGame);
        Require(moved.StartsWith("Files/" + MashupName + "/", StringComparison.Ordinal) &&
                File.ReadAllText(Path.Combine(mod, moved.Replace('/', Path.DirectorySeparatorChar))) == "mashup file" &&
                !File.Exists(Path.Combine(mod, "Files", "xiv-instant-edit", "mashups", "0123456789ab", "ring_mod_b.tex")) &&
                result.PathRemap is not null && !result.PathRemap.RelativePaths.ContainsKey(userRelative),
            "mashup cleanup: the mashup's own group is laid out and remapped");

        var whole = Path.Combine(mod + "Whole");
        WriteFile(whole, userRelative, "user file");
        WriteMod(whole, Group("Ring Group", "Ring Option", userGame, userRelative));
        ModCleanup.NormalizeAndDeduplicateModForRegression(whole, "ring-mod-whole");
        Require(FileOf(JsonNode.Parse(File.ReadAllText(Path.Combine(whole, "meta.json")))!, 0, userGame) !=
                userRelative,
            "mashup cleanup: a new mod is still laid out whole");
    }

    private static Dictionary<string, int> Masks(params (string Tag, int Mask)[] masks)
        => masks.ToDictionary(pair => pair.Tag, pair => pair.Mask);

    private static JsonArray SourceImc() => new(new JsonObject
    {
        ["Type"] = "Imc",
        ["Manipulation"] = new JsonObject
        {
            ["ObjectType"] = "Equipment", ["PrimaryId"] = 123, ["Variant"] = 1, ["EquipSlot"] = "Body",
            ["Entry"] = new JsonObject
            {
                ["MaterialId"] = 3, ["DecalId"] = 0, ["VfxId"] = 0, ["MaterialAnimationId"] = 0,
                ["AttributeMask"] = 511, ["SoundId"] = 0,
            },
        },
    });

    private static JsonObject[] Managed(string folder)
        => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))!["Groups"]!.AsArray()
            .OfType<JsonObject>().Where(group => group["Type"]?.GetValue<string>() is "Imc" or "Multi").ToArray();

    private static string[] OptionNames(JsonObject group)
        => group["Options"]!.AsArray().Select(option => option!["Name"]!.GetValue<string>()).Order().ToArray();

    private static void SecondRaceMergesIntoOneGroup(string mod)
    {
        WriteMod(mod);
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace,
                    ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)), SourceImc()) is null,
            "attribute groups: the first race's model writes its groups");
        var before = Managed(mod);
        var error = AttributeGroupService.WriteAttributeGroupsForRegression(mod, SecondRace,
            ["atr_tv_b", "atrx_hood"], Masks(("atr_tv_b", 2)), SourceImc());
        Require(AttributeGroupService.ValidateAttributeGroups(mod, SecondRace, ["atrx_hood"], null) is null,
            "attribute groups: another race's model of the same item is not a conflict");
        Require(error is null, $"attribute groups: a second race's model of the item is accepted ({error})");
        var after = Managed(mod);
        Require(after.Length == 2 && after.Count(group => group["Type"]!.GetValue<string>() == "Imc") == 1,
            "attribute groups: the second race's model adds no duplicate IMC or ATR group");
        var imc = after.Single(group => group["Type"]!.GetValue<string>() == "Imc");
        var atr = after.Single(group => group["Type"]!.GetValue<string>() == "Multi");
        Require(OptionNames(imc).SequenceEqual(["A", "B"]) && OptionNames(atr).SequenceEqual(["atrx_belt", "atrx_hood"]),
            "attribute groups: the second race's tags are merged into the one group");
        Require(imc["Id"]!.GetValue<string>() == before.Single(group => group["Type"]!.GetValue<string>() == "Imc")["Id"]!.GetValue<string>() &&
                imc["Name"]!.GetValue<string>() == "XIV Instant Edit c0201e0123_top Parts (IMC)" &&
                atr["Name"]!.GetValue<string>() == "XIV Instant Edit c0201e0123_top Parts (ATR)",
            "attribute groups: the group keeps its id and name");
        var defaults = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!["DefaultData"]!["Manipulations"]!.AsArray();
        Require(defaults.Count == 2, "attribute groups: both toggles are switched off by default, once each");

        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, SecondRace,
                    ["atr_tv_a"], Masks(("atr_tv_a", 1)), SourceImc()) is null &&
                Managed(mod).Length == 2 &&
                OptionNames(Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Multi")).SequenceEqual(["atrx_belt"]) &&
                OptionNames(Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["A"]),
            "attribute groups: an export without custom toggles takes out only its own model's share");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace,
                    ["atr_tv_a"], Masks(("atr_tv_a", 1)), SourceImc()) is null &&
                Managed(mod).Select(group => group["Type"]!.GetValue<string>()).SequenceEqual(["Imc"]),
            "attribute groups: the ATR group goes once no model has toggles in it");
    }

    private static void ReExportReplacesOwnShare(string mod)
    {
        WriteMod(mod);
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace,
                    ["atr_tv_a", "atr_tv_b", "atrx_belt", "atrx_cape"], Masks(("atr_tv_a", 1), ("atr_tv_b", 2)), SourceImc()) is null &&
                AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace,
                    ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)), SourceImc()) is null,
            "attribute groups: one race re-exports with toggles removed");
        var single = Managed(mod);
        Require(single.Length == 2 &&
                OptionNames(single.Single(group => group["Type"]!.GetValue<string>() == "Multi")).SequenceEqual(["atrx_belt"]) &&
                OptionNames(single.Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["A"]),
            "attribute groups: a single race's removed toggles leave its groups");

        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, SecondRace,
                    ["atr_tv_b", "atr_tv_c", "atrx_hood", "atrx_scarf"], Masks(("atr_tv_b", 2), ("atr_tv_c", 4)), SourceImc()) is null &&
                AttributeGroupService.WriteAttributeGroupsForRegression(mod, SecondRace,
                    ["atr_tv_b", "atrx_hood"], Masks(("atr_tv_b", 2)), SourceImc()) is null,
            "attribute groups: the second race re-exports with toggles removed");
        var two = Managed(mod);
        Require(two.Length == 2 &&
                OptionNames(two.Single(group => group["Type"]!.GetValue<string>() == "Multi")).SequenceEqual(["atrx_belt", "atrx_hood"]) &&
                OptionNames(two.Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["A", "B"]),
            "attribute groups: the second race drops only its own removed toggles");
        var defaults = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!["DefaultData"]!["Manipulations"]!.AsArray();
        Require(defaults.Select(item => item!["Manipulation"]!["Attribute"]!.GetValue<string>()).Order()
                    .SequenceEqual(["atrx_belt", "atrx_hood"]),
            "attribute groups: the defaults follow the merged toggles");
    }

    private static void LegacyRaceMarkersStayManaged(string mod)
    {
        WriteMod(mod);
        AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace,
            ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)), SourceImc());
        // Groups of earlier builds carry the model path in their marker, one set per race.
        var metaPath = Path.Combine(mod, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        foreach (var group in meta["Groups"]!.AsArray().OfType<JsonObject>())
            group["Description"] = group["Type"]!.GetValue<string>() == "Imc"
                ? "Managed by XIV Instant Edit attribute group v1: imc|" + FirstRace
                : "Managed by XIV Instant Edit attribute group v1: atr|" + FirstRace;
        File.WriteAllText(metaPath, meta.ToJsonString());
        var oldIds = Managed(mod).Select(group => group["Id"]!.GetValue<string>()).Order().ToArray();

        Require(AttributeGroupService.ValidateAttributeGroups(mod, FirstRace, ["atrx_belt"], null) is null &&
                AttributeGroupService.ValidateAttributeGroups(mod, SecondRace, ["atrx_belt"], null) is null,
            "attribute groups: a group with an old race-specific marker is not a conflict for that set ID and slot");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, SecondRace,
                    ["atr_tv_b", "atrx_hood"], Masks(("atr_tv_b", 2)), SourceImc()) is null,
            "attribute groups: the other race's model updates the old group");
        var after = Managed(mod);
        Require(after.Length == 2 && after.Select(group => group["Id"]!.GetValue<string>()).Order().SequenceEqual(oldIds) &&
                OptionNames(after.Single(group => group["Type"]!.GetValue<string>() == "Multi"))
                    .SequenceEqual(["atrx_belt", "atrx_hood"]) &&
                OptionNames(after.Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["A", "B"]),
            "attribute groups: the old group is kept, not duplicated or orphaned, and gains the new tags");

        // An old group re-exported by its own model replaces its toggles.
        var own = Path.Combine(mod, "..", "SharedGroupLegacyOwn");
        WriteMod(own);
        AttributeGroupService.WriteAttributeGroupsForRegression(own, FirstRace,
            ["atr_tv_a", "atr_tv_b", "atrx_belt"], Masks(("atr_tv_a", 1), ("atr_tv_b", 2)), SourceImc());
        var ownMeta = JsonNode.Parse(File.ReadAllText(Path.Combine(own, "meta.json")))!;
        foreach (var group in ownMeta["Groups"]!.AsArray().OfType<JsonObject>())
            group["Description"] = "Managed by XIV Instant Edit attribute group v1: " +
                (group["Type"]!.GetValue<string>() == "Imc" ? "imc|" : "atr|") + FirstRace;
        File.WriteAllText(Path.Combine(own, "meta.json"), ownMeta.ToJsonString());
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(own, FirstRace,
                    ["atr_tv_a", "atrx_cape"], Masks(("atr_tv_a", 1)), SourceImc()) is null &&
                OptionNames(Managed(own).Single(group => group["Type"]!.GetValue<string>() == "Multi")).SequenceEqual(["atrx_cape"]) &&
                OptionNames(Managed(own).Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["A"]),
            "attribute groups: an old group re-exported by its own model replaces its toggles");

        // Two old groups, one per race, collapse into one.
        var twin = Path.Combine(mod, "..", "SharedGroupLegacyTwin");
        WriteMod(twin);
        AttributeGroupService.WriteAttributeGroupsForRegression(twin, FirstRace,
            ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)), SourceImc());
        var twinMeta = JsonNode.Parse(File.ReadAllText(Path.Combine(twin, "meta.json")))!;
        var groups = twinMeta["Groups"]!.AsArray();
        foreach (var copy in groups.OfType<JsonObject>().Select(group => (JsonObject)group.DeepClone()).ToArray())
        {
            copy["Id"] = Guid.NewGuid();
            copy["Name"] = copy["Name"]!.GetValue<string>().Replace("c0201", "c0401");
            copy["Description"] = copy["Description"]!.GetValue<string>();
            groups.Add(copy);
        }
        foreach (var group in groups.OfType<JsonObject>())
            group["Description"] = group["Description"]!.GetValue<string>() is { } text && text.Contains("imc|")
                ? "Managed by XIV Instant Edit attribute group v1: imc|" + (group["Name"]!.GetValue<string>().Contains("c0401") ? SecondRace : FirstRace)
                : "Managed by XIV Instant Edit attribute group v1: atr|" + (group["Name"]!.GetValue<string>().Contains("c0401") ? SecondRace : FirstRace);
        File.WriteAllText(Path.Combine(twin, "meta.json"), twinMeta.ToJsonString());
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(twin, SecondRace,
                    ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)), SourceImc()) is null &&
                Managed(twin).Length == 2,
            "attribute groups: one old group per race collapses into one");
    }

    private static string? Write(string mod, string model, string[] tags, Dictionary<string, int>? masks = null)
        => AttributeGroupService.WriteAttributeGroupsForRegression(mod, model, tags, masks, SourceImc());

    private static JsonObject Atr(string mod) => Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Multi");

    // The options as Penumbra lists them: its Multi settings are a bitmask by this order.
    private static string[] RawOptionNames(JsonObject group)
        => group["Options"]!.AsArray().Select(option => option!["Name"]!.GetValue<string>()).ToArray();

    private static void EditAtrGroup(string mod, Action<JsonObject> edit)
    {
        var metaPath = Path.Combine(mod, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        edit(meta["Groups"]!.AsArray().OfType<JsonObject>().Single(group => group["Type"]!.GetValue<string>() == "Multi"));
        File.WriteAllText(metaPath, meta.ToJsonString());
    }

    private static string[] DefaultOffTags(string mod)
        => JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!["DefaultData"]!["Manipulations"]!.AsArray()
            .Select(item => item!["Manipulation"]!["Attribute"]!.GetValue<string>()).Order().ToArray();

    private static void StableOptionOrder(string mod)
    {
        WriteMod(mod);
        Write(mod, SecondRace, ["atrx_hood"]);
        Write(mod, FirstRace, ["atrx_belt"]);
        var afterFirst = RawOptionNames(Atr(mod));
        Write(mod, SecondRace, ["atrx_hood"]);
        var afterSecond = RawOptionNames(Atr(mod));
        Write(mod, FirstRace, ["atrx_belt"]);
        Require(afterFirst.SequenceEqual(["atrx_hood", "atrx_belt"]) && afterSecond.SequenceEqual(["atrx_hood", "atrx_belt"]) &&
                RawOptionNames(Atr(mod)).SequenceEqual(["atrx_hood", "atrx_belt"]),
            $"attribute groups: the options keep their order whichever race exports ({string.Join(", ", afterFirst)} / {string.Join(", ", afterSecond)})");

        // The group's default (belt on) follows its option when the options around it change.
        EditAtrGroup(mod, group => group["DefaultSettings"] = 2);
        Write(mod, FirstRace, ["atrx_belt", "atrx_cape"]);
        var grown = RawOptionNames(Atr(mod));
        var grownDefault = Atr(mod)["DefaultSettings"]?.GetValue<int>();
        Write(mod, SecondRace, ["atrx_scarf"]);
        Require(grown.SequenceEqual(["atrx_hood", "atrx_belt", "atrx_cape"]) && grownDefault == 2 &&
                RawOptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_cape", "atrx_scarf"]) &&
                Atr(mod)["DefaultSettings"]?.GetValue<int>() == 1,
            "attribute groups: new tags go last and the default settings follow their options");

        // The IMC group is shared the same way: another race's new suffix must not move C's setting onto B.
        var imcMod = mod + "Imc";
        WriteMod(imcMod);
        JsonObject Imc() => Managed(imcMod).Single(group => group["Type"]!.GetValue<string>() == "Imc");
        Write(imcMod, FirstRace, ["atr_tv_a", "atr_tv_c"], Masks(("atr_tv_a", 1), ("atr_tv_c", 4)));
        var metaPath = Path.Combine(imcMod, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        meta["Groups"]!.AsArray().OfType<JsonObject>().Single(group => group["Type"]!.GetValue<string>() == "Imc")["DefaultSettings"] = 2;
        File.WriteAllText(metaPath, meta.ToJsonString());
        Write(imcMod, SecondRace, ["atr_tv_b"], Masks(("atr_tv_b", 2)));
        Require(RawOptionNames(Imc()).SequenceEqual(["A", "C", "B"]) && Imc()["DefaultSettings"]?.GetValue<int>() == 6,
            $"attribute groups: IMC options keep their places, the default follows them and a new suffix starts on ({string.Join(", ", RawOptionNames(Imc()))})");
    }

    private static void ImcRefusalRemovesSharedGroup(string mod)
    {
        WriteMod(mod);
        Require(Write(mod, FirstRace, ["atr_tv_a"], Masks(("atr_tv_a", 1))) is null && Managed(mod).Length == 1,
            "attribute groups: the first race's model writes the item's IMC group");
        // The second import didn't read the mod's variant settings, and the item has several variants.
        IReadOnlyList<JsonObject> variants = [AttributeGroupService.ImcEntry(1, 0, 0, 0, 0, 0), AttributeGroupService.ImcEntry(1, 0, 0, 0, 0, 0),
            AttributeGroupService.ImcEntry(2, 0, 0, 0, 0, 0)];
        var refusal = AttributeGroupService.WriteAttributeGroupsForRegression(mod, SecondRace,
            ["atr_tv_b", "atrx_hood"], Masks(("atr_tv_b", 2)), null, variants);
        Require(refusal?.StartsWith("attribute_group_imc_unknown:", StringComparison.Ordinal) == true &&
                Managed(mod).Select(group => group["Type"]!.GetValue<string>()).SequenceEqual(["Multi"]),
            $"attribute groups: a refused IMC plan removes the item's IMC group, another race's share too, and still writes the ATR group ({refusal})");
    }

    private static void KeeperMappedByAnotherGroup(string mod)
    {
        const string game = "chara/common/texture/ring_mod_b.tex";
        // An earlier mashup group, renamed in Penumbra, still maps its files under the default group name.
        const string earlier = "Files/" + MashupName + "/Mashup/" + game;
        const string fresh = "Files/xiv-instant-edit/mashups/0123456789ab/ring_mod_b.tex";
        WriteFile(mod, earlier, "earlier mashup");
        WriteFile(mod, fresh, "new mashup");
        WriteMod(mod, Group("Ring A", "Mashup", game, earlier), Group(MashupName, "Mashup", game, fresh));
        var result = ModCleanup.NormalizeAndDeduplicateModForRegression(mod, "ring-mod", MashupName);
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        Require(File.ReadAllText(Path.Combine(mod, earlier.Replace('/', Path.DirectorySeparatorChar))) == "earlier mashup" &&
                FileOf(meta, 0, game) == earlier && FileOf(meta, 1, game) == fresh &&
                File.ReadAllText(Path.Combine(mod, fresh.Replace('/', Path.DirectorySeparatorChar))) == "new mashup" &&
                result.Warnings.Count == 1 && result.PathRemap is null,
            $"mashup cleanup: a path another group maps is left alone and the mashup stays where it was ({string.Join("; ", result.Warnings)})");

        // A group already laid out keeps its own paths.
        var again = Path.Combine(mod + "Again");
        WriteFile(again, earlier, "earlier mashup");
        WriteMod(again, Group(MashupName, "Mashup", game, earlier));
        var repeat = ModCleanup.NormalizeAndDeduplicateModForRegression(again, "ring-mod-again", MashupName);
        Require(repeat.Warnings.Count == 0 && File.Exists(Path.Combine(again, earlier.Replace('/', Path.DirectorySeparatorChar))),
            $"mashup cleanup: a group whose files are already in place passes ({string.Join("; ", repeat.Warnings)})");
    }

    private static void EmptyFoldersOutsideGroupStay(string mod)
    {
        const string mashupGame = "chara/common/texture/ring_mod_b.tex";
        const string mashupRelative = "Files/xiv-instant-edit/mashups/0123456789ab/ring_mod_b.tex";
        WriteFile(mod, mashupRelative, "mashup file");
        var placeholder = Path.Combine(mod, "Ring Group", "Ring Option");
        Directory.CreateDirectory(placeholder);
        WriteMod(mod, Group(MashupName, "Mashup", mashupGame, mashupRelative));
        var result = ModCleanup.NormalizeAndDeduplicateModForRegression(mod, "ring-mod", MashupName);
        Require(result.Warnings.Count == 0 && Directory.Exists(placeholder) &&
                !Directory.Exists(Path.Combine(mod, "Files", "xiv-instant-edit")),
            "mashup cleanup: only the folders the mashup emptied go; the mod's own empty folder stays");
    }

    private static void LostSharesKeepOptions(string mod)
    {
        WriteMod(mod);
        Write(mod, FirstRace, ["atrx_belt"]);
        Write(mod, SecondRace, ["atrx_hood"]);
        // The user trims the group's description in Penumbra to its first line.
        EditAtrGroup(mod, group => group["Description"] = group["Description"]!.GetValue<string>().Split('\n')[0]);
        Write(mod, FirstRace, ["atrx_belt"]);
        Write(mod, FirstRace, ["atrx_belt"]);
        Require(OptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_hood"]) && DefaultOffTags(mod).SequenceEqual(["atrx_belt", "atrx_hood"]),
            "attribute groups: toggles of a model no from line names stay after another model's exports");
        Write(mod, SecondRace, ["atrx_hood"]);
        Write(mod, SecondRace, ["atrx_scarf"]);
        Require(OptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_scarf"]),
            "attribute groups: once that model exports again, its share is its own and it can drop a toggle");
    }

    private static void ZeroTagsRemoveShare(string mod)
    {
        WriteMod(mod);
        Write(mod, FirstRace, ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)));
        Write(mod, SecondRace, ["atr_tv_b", "atrx_hood"], Masks(("atr_tv_b", 2)));
        var error = Write(mod, SecondRace, []);
        Require(error is null && Managed(mod).Length == 2 && OptionNames(Atr(mod)).SequenceEqual(["atrx_belt"]) &&
                OptionNames(Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["A"]) &&
                DefaultOffTags(mod).SequenceEqual(["atrx_belt"]),
            $"attribute groups: a re-export without tags takes out that model's share ({error})");
        Require(Write(mod, FirstRace, []) is null && Managed(mod).Length == 0 && DefaultOffTags(mod).Length == 0,
            "attribute groups: the groups go once no model has a share left");
        var metaPath = Path.Combine(mod, "meta.json");
        var before = File.ReadAllBytes(metaPath);
        Require(Write(mod, FirstRace, []) is null &&
                Write(mod, "chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl", []) is null &&
                File.ReadAllBytes(metaPath).SequenceEqual(before),
            "attribute groups: an export without tags and without a share changes nothing");
    }

    /// <summary>A mashup group's model made without tags has no share yet; its exports still never touch the original model's.</summary>
    private static void UntaggedMashupKeepsOriginalShare(string mod)
    {
        const string original = "Files/c0201e0123_top.mdl";
        const string mashup = "Files/" + MashupName + "/Mashup/c0201e0123_top.mdl";
        var group = Group(MashupName, "Mashup", FirstRace, mashup.Replace('/', '\\'));
        group["Description"] = MashupPlanning.FormatMashupDescription([]);
        WriteMod(mod, group);
        string? WriteFile(string file, string[] tags) => AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace, tags, null, modelFile: file);
        WriteFile(original, ["atrx_belt"]);
        Require(WriteFile(mashup, []) is null && OptionNames(Atr(mod)).SequenceEqual(["atrx_belt"]),
            "attribute groups: an export into an untagged mashup option without tags keeps the original model's toggles");
        Require(WriteFile(mashup, ["atrx_hood"]) is null && OptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_hood"]),
            "attribute groups: an untagged mashup option's first tags are its own share");
        Require(WriteFile(mashup, []) is null && WriteFile(mashup, ["atrx_scarf"]) is null &&
                OptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_scarf"]),
            "attribute groups: tags given again after an export without any are still the mashup's own share");
    }

    /// <summary>Picks go back by name after a reload, so an option renamed in Penumbra keeps its name.</summary>
    private static void RenamedOptionsKeepNames(string mod)
    {
        WriteMod(mod);
        Write(mod, FirstRace, ["atr_tv_a", "atr_tv_b", "atrx_belt", "atrx_hood"], Masks(("atr_tv_a", 1), ("atr_tv_b", 2)));
        var metaPath = Path.Combine(mod, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        foreach (var group in meta["Groups"]!.AsArray())
            group!["Options"]![1]!["Name"] = "Renamed";
        File.WriteAllText(metaPath, meta.ToJsonString());
        Write(mod, FirstRace, ["atr_tv_b", "atr_tv_c", "atrx_hood", "atrx_scarf"], Masks(("atr_tv_b", 2), ("atr_tv_c", 4)));
        Require(RawOptionNames(Atr(mod)).SequenceEqual(["Renamed", "atrx_scarf"]) &&
                RawOptionNames(Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["Renamed", "C"]),
            $"attribute groups: a renamed option keeps its name ({string.Join(", ", Managed(mod).SelectMany(RawOptionNames))})");

        // Renamed to what a later part is called by default: two options of one name can't be told apart when picks go back.
        meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        foreach (var group in meta["Groups"]!.AsArray())
            group!["Options"]![0]!["Name"] = group["Type"]!.GetValue<string>() == "Imc" ? "D" : "atrx_vest";
        File.WriteAllText(metaPath, meta.ToJsonString());
        Write(mod, FirstRace, ["atr_tv_b", "atr_tv_d", "atrx_hood", "atrx_vest"], Masks(("atr_tv_b", 2), ("atr_tv_d", 8)));
        Require(RawOptionNames(Atr(mod)).SequenceEqual(["atrx_vest", "atrx_vest (2)"]) &&
                RawOptionNames(Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Imc")).SequenceEqual(["D", "D (2)"]),
            $"attribute groups: a new option never takes a renamed one's name ({string.Join(", ", Managed(mod).SelectMany(RawOptionNames))})");
    }

    /// <summary>The model is written before its groups, so a failure in them comes back as a warning instead of ending the export.</summary>
    private static void FailedWriteIsReported(string mod)
    {
        var last = Group("Ring Group", "Ring Option", FirstRace, "Files/ring.mdl");
        last["Priority"] = int.MaxValue;
        WriteMod(mod, last);
        string? error = null;
        try { error = Write(mod, FirstRace, ["atrx_belt"]); }
        catch (InvalidDataException) { }
        Require(error?.StartsWith("attribute_group_write_failed:", StringComparison.Ordinal) == true && Managed(mod).Length == 0,
            $"attribute groups: a group that can't be placed is reported, not thrown ({error})");
    }

    private static void MashupGetsOwnShare(string mod)
    {
        const string original = "Files/c0201e0123_top.mdl";
        const string mashup = "Files/" + MashupName + "/Mashup/c0201e0123_top.mdl";
        string? WriteFile(string file, string[] tags, Dictionary<string, int>? masks = null, bool own = false)
            => AttributeGroupService.WriteAttributeGroupsForRegression(mod, FirstRace, tags, masks, SourceImc(),
                modelFile: file, ownShare: own);
        string Imc() => string.Join(",", OptionNames(Managed(mod).Single(group => group["Type"]!.GetValue<string>() == "Imc")));
        WriteMod(mod);
        WriteFile(original, ["atr_tv_a", "atrx_belt"], Masks(("atr_tv_a", 1)));
        Require(WriteFile(mashup, ["atr_tv_b", "atrx_hood"], Masks(("atr_tv_b", 2)), own: true) is null &&
                OptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_hood"]) && Imc() == "A,B",
            "attribute groups: a mashup group's model adds its own share and keeps the original model's");
        Require(WriteFile(mashup, ["atr_tv_b", "atrx_scarf"], Masks(("atr_tv_b", 2))) is null &&
                OptionNames(Atr(mod)).SequenceEqual(["atrx_belt", "atrx_scarf"]) && Imc() == "A,B",
            "attribute groups: an export into the mashup option replaces only the mashup's share");
        Require(WriteFile(original, ["atr_tv_c"], Masks(("atr_tv_c", 4))) is null &&
                OptionNames(Atr(mod)).SequenceEqual(["atrx_scarf"]) && Imc() == "B,C",
            "attribute groups: the original model's export still replaces its own share, not the mashup's");
        Require(WriteFile(mashup, []) is null && Managed(mod).Length == 1 && Imc() == "C",
            "attribute groups: an export into the mashup option without tags takes out only its share");
    }
}