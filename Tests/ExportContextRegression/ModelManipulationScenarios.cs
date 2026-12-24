using System.Text.Json.Nodes;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// An import captures only the source mod's meta entries about the imported model. A mod that changes a
/// whole character (thousands of other items' IMC, EQDP, EST and attribute entries) went past the capture's
/// 4096-entry cap, so the import had no manifest and no mashup could be made of it.
/// </summary>
internal static class ModelManipulationScenarios
{
    private const string EarPath = "chara/human/c1801/obj/zear/z0001/model/c1801z0001_zer.mdl";
    private const string TopPath = "chara/equipment/e0123/model/c0101e0123_top.mdl";
    private const string HatPath = "chara/equipment/e0123/model/c0201e0123_met.mdl";
    private const string EarringPath = "chara/accessory/a0045/model/c0101a0045_ear.mdl";
    private const string LeftRingPath = "chara/accessory/a0045/model/c0101a0045_ril.mdl";
    private const string HairPath = "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl";
    private const string FacePath = "chara/human/c0101/obj/face/f0001/model/c0101f0001_fac.mdl";
    private const string TailPath = "chara/human/c1401/obj/tail/t0004/model/c1401t0004_til.mdl";
    private const string WeaponPath = "chara/weapon/w2001/obj/body/b0003/model/w2001b0003.mdl";
    private const string DemihumanPath = "chara/demihuman/d1001/obj/equipment/e0002/model/d1001e0002_top.mdl";

    public static void Run(string root)
    {
        RunWholeCharacterMod(root);
        RunEquipment(root);
        RunAccessory(root);
        RunHairAndFace(root);
        RunOtherKinds(root);
        RunOwnAttributeGroups();
        RunOrder(root);
    }

    // Of entries about the same thing the one Penumbra applies is captured: of equal group priority the later group's, of a
    // Multi's picks the one of highest option priority, then the one listed first, whatever order they were picked in.
    private static void RunOrder(string root)
    {
        JsonObject Entry(string tag)
        {
            var entry = Imc("same", "Equipment", 123, "Body");
            entry["Manipulation"]!["Entry"] = tag;
            return entry;
        }
        JsonObject Option(string name, int priority) => new() { ["Name"] = name, ["Priority"] = priority, ["Manipulations"] = new JsonArray(Entry(name)) };
        JsonObject Group(string name, string type, params JsonObject[] options) => new()
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = name, ["Type"] = type, ["Priority"] = 1, ["Options"] = new JsonArray(options),
        };
        string Captured(JsonObject[] groups, params (string Group, string[] Picks)[] picks)
        {
            var mod = WriteMod(root, "Order", []);
            var path = Path.Combine(mod, "meta.json");
            var meta = JsonNode.Parse(File.ReadAllText(path))!;
            meta["Groups"] = new JsonArray(groups);
            File.WriteAllText(path, meta.ToJsonString());
            var captured = ModOptionGroups.CaptureEffectiveManipulations(mod,
                picks.ToDictionary(pick => pick.Group, pick => (IReadOnlyList<string>)pick.Picks, StringComparer.Ordinal), TopPath);
            return string.Join(", ", captured.Select(item => item!["Manipulation"]!["Entry"]!.GetValue<string>()));
        }

        var later = Captured([Group("First", "Single", Option("one", 0)), Group("Second", "Single", Option("two", 0))], ("First", ["one"]), ("Second", ["two"]));
        Require(later == "two", $"model capture: of two groups of equal priority the later one's entry is captured ({later})");
        var highest = Captured([Group("Parts", "Multi", Option("low", 0), Option("high", 5))], ("Parts", ["low", "high"]));
        Require(highest == "high", $"model capture: of a Multi group's picks the highest priority's entry is captured ({highest})");
        var first = Captured([Group("Parts", "Multi", Option("one", 2), Option("two", 2))], ("Parts", ["two", "one"]));
        Require(first == "one", $"model capture: of equal option priority the option listed first is captured ({first})");
    }

    // A mod with far more than 4096 entries for other items and a few for the imported ear.
    private static void RunWholeCharacterMod(string root)
    {
        var manipulations = new JsonArray();
        for (var set = 1; set <= 3000; ++set)
            manipulations.Add(Imc("other", "Equipment", set, "Body"));
        for (var set = 1; set <= 1500; ++set)
            manipulations.Add(Eqdp("other", "Midlander", "Male", set, "Legs"));
        for (var set = 1; set <= 400; ++set)
            manipulations.Add(Est("other", "Hair", set));
        manipulations.Add(Atr("ear", "Ear", 1));
        manipulations.Add(Atr("earring", "Ears", 1));
        manipulations.Add(Atr("other ear", "Ear", 2));
        manipulations.Add(Atr("hair", "Hair", 1));
        manipulations.Add(new JsonObject
        {
            ["Type"] = "Atr", ["Tag"] = "character-wide",
            ["Manipulation"] = new JsonObject { ["Entry"] = true, ["Attribute"] = "atrx_whole" },
        });
        var mod = WriteMod(root, "WholeCharacter", manipulations);

        var captured = Capture(mod, EarPath);
        Require(captured is not null && Tags(captured).SequenceEqual(["ear"]),
            $"model capture: a whole-character mod keeps only the ear's own attribute ({Describe(captured)})");
        Require(captured is not null && captured.Count <= 4096 && captured.ToJsonString().Length <= 4 * 1024 * 1024,
            "model capture: and the kept entries fit the saved manifest's bounds");

        var unfilteredRefused = false;
        try
        {
            ModOptionGroups.CaptureEffectiveManipulations(mod, NoPicks);
        }
        catch (InvalidDataException)
        {
            unfilteredRefused = true;
        }
        Require(unfilteredRefused, "model capture: without a model path the same mod is still too large");

        var notAModel = Capture(mod, "chara/common/texture/dummy.tex");
        Require(notAModel is null, "model capture: a path that isn't a model keeps every entry, so the cap still applies");
    }

    private static void RunEquipment(string root)
    {
        var mod = WriteMod(root, "Equipment", new JsonArray(
            Eqp("eqp", 123, "Body"),
            Eqp("eqp other slot", 123, "Legs"),
            Eqp("eqp other set", 124, "Body"),
            Eqdp("eqdp midlander", "Midlander", "Male", 123, "Body"),
            Eqdp("eqdp viera", "Viera", "Female", 123, "Body"),
            Eqdp("eqdp other slot", "Midlander", "Male", 123, "Hands"),
            Imc("imc", "Equipment", 123, "Body"),
            Imc("imc other slot", "Equipment", 123, "Legs"),
            Imc("imc accessory", "Accessory", 123, "Body"),
            Est("est body", "Body", 123),
            Est("est head", "Head", 123),
            Est("est hair", "Hair", 123),
            Atr("atr", "Body", 123),
            Atr("atr other set", "Body", 124),
            Atr("atr other slot", "Legs", 123),
            new JsonObject
            {
                ["Type"] = "Eqp", ["Tag"] = "eqp string",
                ["Manipulation"] = new JsonObject { ["SetId"] = "123", ["Slot"] = "Body", ["Entry"] = 5 },
            },
            new JsonObject
            {
                ["Type"] = "Imc", ["Tag"] = "imc string",
                ["Manipulation"] = new JsonObject
                {
                    ["ObjectType"] = "equipment", ["PrimaryId"] = "123", ["SecondaryId"] = 0, ["Variant"] = "2",
                    ["EquipSlot"] = "body", ["Entry"] = new JsonObject { ["MaterialId"] = 2 },
                },
            },
            new JsonObject
            {
                ["Type"] = "Eqdp", ["Tag"] = "eqdp lower case",
                ["Manipulation"] = new JsonObject
                {
                    ["Gender"] = "Male", ["Race"] = "Hrothgar", ["SetId"] = 123, ["Slot"] = "body", ["Entry"] = 3,
                },
            },
            new JsonObject
            {
                ["Type"] = "Eqp", ["Tag"] = "eqp no set",
                ["Manipulation"] = new JsonObject { ["Slot"] = "Body", ["Entry"] = 5 },
            },
            new JsonObject { ["Type"] = "Imc", ["Tag"] = "no body" }));

        var top = Capture(mod, TopPath);
        Require(top is not null && Tags(top).Order(StringComparer.Ordinal).SequenceEqual(
                ["atr", "eqdp lower case", "eqdp midlander", "eqdp viera", "eqp", "eqp string", "est body", "imc", "imc string"],
                StringComparer.Ordinal),
            $"model capture: a top keeps its EQP, every race's EQDP, IMC, Body EST and attribute, numbers as text too ({Describe(top)})");

        var hat = Capture(mod, HatPath);
        Require(hat is not null && Tags(hat).SequenceEqual(["est head"]),
            $"model capture: a hat of the same set keeps only its Head EST there ({Describe(hat)})");
    }

    private static void RunAccessory(string root)
    {
        var mod = WriteMod(root, "Accessory", new JsonArray(
            Eqp("eqp", 45, "Ears"),
            Eqdp("eqdp", "Elezen", "Female", 45, "Ears"),
            Eqdp("eqdp neck", "Elezen", "Female", 45, "Neck"),
            Imc("imc", "Accessory", 45, "Ears"),
            Imc("imc equipment", "Equipment", 45, "Head"),
            Est("est", "Head", 45),
            Atr("atr", "Ears", 45),
            Atr("atr ear", "Ear", 45)));
        var earring = Capture(mod, EarringPath);
        Require(earring is not null && Tags(earring).Order(StringComparer.Ordinal).SequenceEqual(["atr", "eqdp", "imc"]),
            $"model capture: an earring keeps its EQDP, IMC and Ears attribute only ({Describe(earring)})");
    }

    private static void RunHairAndFace(string root)
    {
        var mod = WriteMod(root, "HairFace", new JsonArray(
            Est("est hair", "Hair", 154),
            Est("est face", "Face", 154),
            Est("est other hair", "Hair", 155),
            Atr("atr hair", "Hair", 154),
            Atr("atr legacy", "Unknown", 154),
            Atr("atr legacy other", "Unknown", 155),
            Imc("imc", "Equipment", 154, "Head"),
            Est("est face 1", "Face", 1),
            Atr("atr face 1", "Face", 1)));
        var hair = Capture(mod, HairPath);
        Require(hair is not null && Tags(hair).Order(StringComparer.Ordinal).SequenceEqual(["atr hair", "atr legacy", "est hair"]),
            $"model capture: a hair keeps its Hair EST and attributes, the pre-2.0.0 Unknown slot too ({Describe(hair)})");
        var face = Capture(mod, FacePath);
        Require(face is not null && Tags(face).Order(StringComparer.Ordinal).SequenceEqual(["atr face 1", "est face 1"]),
            $"model capture: a face keeps its Face EST and attribute ({Describe(face)})");
    }

    private static void RunOtherKinds(string root)
    {
        var mod = WriteMod(root, "OtherKinds", new JsonArray(
            Imc("weapon", "Weapon", 2001, null, 3),
            Imc("weapon other body", "Weapon", 2001, null, 4),
            Imc("monster", "Monster", 2001, null, 3),
            Imc("demihuman", "DemiHuman", 1001, "Body", 2),
            Imc("demihuman other slot", "DemiHuman", 1001, "Legs", 2),
            Est("est", "Hair", 4),
            Atr("atr", "Body", 4),
            Atr("atr tail", "Ear", 4)));
        var weapon = Capture(mod, WeaponPath);
        Require(weapon is not null && Tags(weapon).SequenceEqual(["weapon"]),
            $"model capture: a weapon keeps the IMC of its own body only ({Describe(weapon)})");
        var demihuman = Capture(mod, DemihumanPath);
        Require(demihuman is not null && Tags(demihuman).SequenceEqual(["demihuman"]),
            $"model capture: a demihuman keeps the IMC of its own equipment and slot ({Describe(demihuman)})");
        var tail = Capture(mod, TailPath);
        Require(tail is { Count: 0 }, $"model capture: a tail keeps nothing ({Describe(tail)})");
    }

    // The attribute entries Instant Edit's own attribute groups write stay with their model.
    private static void RunOwnAttributeGroups()
    {
        foreach (var path in new[] { TopPath, LeftRingPath, HairPath, FacePath })
        {
            var written = AttributeGroupService.ManipulationsWithAtrDefaults(null, path, ["atrx_part"]);
            var model = ModelNaming.Parse(path)!;
            Require(written.Count == 1 && ModelManipulations.TargetsModel(written[0]!.AsObject(), model),
                $"model capture: the attribute group's own entry for {path} is kept ({written.ToJsonString()})");
        }
    }

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoPicks =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    private static JsonArray? Capture(string mod, string path)
    {
        try
        {
            return ModOptionGroups.CaptureEffectiveManipulations(mod, NoPicks, path);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string[] Tags(JsonArray manipulations)
        => manipulations.Select(item => item!["Tag"]!.GetValue<string>()).ToArray();

    private static string Describe(JsonArray? manipulations)
        => manipulations is null ? "refused" : string.Join(", ", Tags(manipulations));

    private static string WriteMod(string root, string name, JsonArray manipulations)
    {
        var folder = Path.Combine(root, "ModelManipulations", name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = Guid.NewGuid(),
            ["Name"] = name,
            ["DefaultData"] = new JsonObject { ["Manipulations"] = manipulations },
            ["Groups"] = new JsonArray(),
        }.ToJsonString());
        return folder;
    }

    private static JsonObject Entry(string type, string tag, JsonObject body)
        => new() { ["Type"] = type, ["Tag"] = tag, ["Manipulation"] = body };

    private static JsonObject Eqp(string tag, int set, string slot)
        => Entry("Eqp", tag, new JsonObject { ["SetId"] = set, ["Slot"] = slot, ["Entry"] = 1 });

    private static JsonObject Eqdp(string tag, string race, string gender, int set, string slot)
        => Entry("Eqdp", tag, new JsonObject
        {
            ["Gender"] = gender, ["Race"] = race, ["SetId"] = set, ["Slot"] = slot, ["Entry"] = 3,
        });

    private static JsonObject Imc(string tag, string objectType, int primary, string? slot, int secondary = 0)
    {
        var body = new JsonObject
        {
            ["ObjectType"] = objectType, ["PrimaryId"] = primary, ["SecondaryId"] = secondary, ["Variant"] = 1,
            ["Entry"] = new JsonObject { ["MaterialId"] = 1 },
        };
        if (slot is not null)
            body["EquipSlot"] = slot;
        return Entry("Imc", tag, body);
    }

    private static JsonObject Est(string tag, string slot, int set)
        => Entry("Est", tag, new JsonObject
        {
            ["Gender"] = "Female", ["Race"] = "Miqote", ["SetId"] = set, ["Slot"] = slot, ["Entry"] = 7,
        });

    private static JsonObject Atr(string tag, string slot, int id)
        => Entry("Atr", tag, new JsonObject
        {
            ["Entry"] = true, ["Attribute"] = "atrx_part", ["Slot"] = slot, ["Id"] = id, ["GenderRaceCondition"] = 0,
        });
}
