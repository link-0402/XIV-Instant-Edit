using System.IO.Compression;
using InstantEdit.Services.Testing;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// XIV Bridge's build tool: its draft keeps its own author and mod id, the build needs the folder name as its confirmation,
/// the dyeable question takes only the caller's answers, and the .pmp it writes.
/// </summary>
internal static class BuildToolScenarios
{
    public static void Run(string testRoot)
    {
        Registration();
        DraftKeepsItsOwnSettings();
        Races();
        Confirm();
        DyeableAnswers();
        DyeableAnswersPickDiffusesAndMasks();
        NameLookup();
        PmpPath(testRoot);
        PmpWrite(testRoot);
    }

    private static void Registration()
    {
        // The bridge rejects the whole registration when the JSON or a "writes" marker doesn't parse.
        var tools = System.Text.Json.Nodes.JsonNode.Parse(BridgeTools.RegistrationJson)!.AsArray();
        Require(tools.All(tool => tool?["name"] is not null && tool["description"] is not null && tool["inputSchema"] is not null),
            "build tool: the registration parses and every tool has a name, description and schema");
        var build = tools.Single(tool => (string?)tool!["name"] == "build")!;
        Require(build["writes"]?.ToJsonString() == """{"action":["build","write_pmp"]}"""
                && tools.Count(tool => tool!["writes"] is not null) == 1,
            "build tool: only its build and write_pmp actions are marked as writing");
    }

    private static void DraftKeepsItsOwnSettings()
    {
        var saves = 0;
        var mine = new StudioSettings { ModAuthor = "Ring Maker" };
        mine.AttachSave(() => saves++);
        var scratch = new StudioSettings { ModAuthor = mine.ModAuthor, ModVersion = "2.0", ModId = Guid.NewGuid() };
        var store = new DraftStore(scratch, () => { });
        scratch.ModAuthor = "Someone Else";
        store.ForgetModId();
        Require(store.ModAuthor == "Someone Else" && store.ModVersion == "2.0" && scratch.ModId == null
                && mine.ModAuthor == "Ring Maker" && saves == 0,
            "build tool: a draft over settings of its own reads its own author and version and forgets its own mod id, never saving the user's");

        var user = new DraftStore(mine, () => { });
        mine.ModId = Guid.NewGuid();
        user.ForgetModId();
        Require(mine.ModId == null && saves == 1, "build tool: the user's draft forgets its mod id after a build and saves, as before");
    }

    private static void Races()
    {
        Require(BuildToolRules.ParseRace("0201") == new RaceGender(PlayerRace.Midlander, PlayerGender.Female)
                && BuildToolRules.ParseRace("c1801") == new RaceGender(PlayerRace.Viera, PlayerGender.Female)
                && BuildToolRules.ParseRace("101") == new RaceGender(PlayerRace.Midlander, PlayerGender.Male)
                && BuildToolRules.ParseRace("0104") == null && BuildToolRules.ParseRace("Viera") == null && BuildToolRules.ParseRace(null) == null,
            "build tool: races are read from codes (0201, c0201, 201); NPC codes and names are refused");
    }

    private static void Confirm()
    {
        Require(BuildToolRules.ConfirmProblem("Ring Mod", "Ring Mod") == null
                && BuildToolRules.ConfirmProblem("ring mod", "Ring Mod") != null
                && BuildToolRules.ConfirmProblem(null, "Ring Mod") != null
                && BuildToolRules.ConfirmProblem("true", "Ring Mod")!.Contains("\"Ring Mod\"", StringComparison.Ordinal),
            "build tool: a build starts only with confirm = the exact folder it makes, and the refusal names that folder");
    }

    private static void DyeableAnswers()
    {
        var candidates = new List<DyeableCandidate>
        {
            new(0, "top_diffuse.png", OnlyDiffuse: true, HasNormal: false, HasVariants: false),
            new(2, "belt_diffuse.png", OnlyDiffuse: false, HasNormal: true, HasVariants: false),
        };
        var names = new List<string> { "mt_top_a", "mt_top_b", "mt_top_c" };

        var choices = BuildToolRules.Choices(candidates, names, [new("mt_top_a", false, true), new("2", true, false)], out var error);
        Require(error == null && choices is [{ Material: 0, Dyeable: false, Normal: true }, { Material: 2, Dyeable: true, Normal: false }],
            "build tool: dyeable answers are taken by material name or index, exactly as given (no default turns a material dyeable)");

        Require(BuildToolRules.Choices(candidates, names, [new("MT_TOP_A", true, true)], out error) == null && error!.Contains("mt_top_c", StringComparison.Ordinal),
            "build tool: an answer that leaves out a material the fit asks about is refused, naming it");
        Require(BuildToolRules.Choices(candidates, names, [new("mt_top_b", true, true), new("0", true, true), new("2", true, true)], out _) == null,
            "build tool: an answer for a material the fit doesn't ask about is refused");
        Require(BuildToolRules.Choices(candidates, names, [new("0", true, true), new("mt_top_a", true, true), new("2", true, true)], out _) == null,
            "build tool: a material answered twice is refused");
        Require(choices is [{ From: null, Masks: true }, { From: null, Masks: true }],
            "build tool: an answer without from and masks takes the first diffuse and what the window would tick");
    }

    private static void DyeableAnswersPickDiffusesAndMasks()
    {
        var red = @"C:\made\up\Red\top_diffuse.png";
        var plain = @"C:\made\up\top_diffuse.png";
        var blue = @"C:\made\up\top_blue.png";
        var candidates = new List<DyeableCandidate>
        {
            new(0, plain, OnlyDiffuse: true, HasNormal: false, HasVariants: true) { Diffuses = [plain, blue, red], Masks = [@"C:\made\up\Mask_Belt.png"] },
            new(1, @"C:\made\up\belt.png", OnlyDiffuse: true, HasNormal: false, HasVariants: false),
        };
        var names = new List<string> { "mt_top_a", "mt_top_b" };

        var byName = BuildToolRules.Choices(candidates, names, [new("0", true, false, From: "TOP_BLUE.png", Masks: false), new("1", true, false, From: "0")], out var error);
        Require(error == null && byName is [{ From: var from, Masks: false }, { Masks: true } belt] && from == blue && belt.From == @"C:\made\up\belt.png",
            $"build tool: from names a diffuse by file name or index, masks is taken as given ({error})");
        var byIndex = BuildToolRules.Choices(candidates, names, [new("0", true, false, From: "2"), new("1", false, false)], out error);
        Require(error == null && byIndex is [{ From: var indexed }, { From: null }] && indexed == red, $"build tool: from by index picks that diffuse ({error})");
        Require(BuildToolRules.Choices(candidates, names, [new("0", true, false, From: "top_green.png"), new("1", false, false)], out error) == null
                && error!.Contains("top_green.png", StringComparison.Ordinal), "build tool: an unknown from is refused, naming it");
        Require(BuildToolRules.Choices(candidates, names, [new("0", true, false, From: "3"), new("1", false, false)], out _) == null,
            "build tool: a from index past the diffuses is refused");
        Require(BuildToolRules.Choices(candidates, names, [new("0", true, false, From: "top_diffuse.png"), new("1", false, false)], out error) == null
                && error!.Contains("index", StringComparison.Ordinal), "build tool: a file name two diffuses share asks for the index");

        var json = BuildToolRules.CandidateJson(candidates[0], names, DyeableFit.Defaults(candidates)[0]);
        Require(json["diffuses"]!.AsArray().Select(n => (string?)n).SequenceEqual(["top_diffuse.png", "top_blue.png", "top_diffuse.png"])
                && json["masks"]!.AsArray().Select(n => (string?)n).SequenceEqual(["Mask_Belt.png"])
                && (bool?)json["window_would_tick"]!["masks"] == true && (bool?)json["window_would_tick"]!["dyeable"] == false,
            $"build tool: a pending candidate lists its diffuses and masks by file name, and the masks tick ({json.ToJsonString()})");
        var single = BuildToolRules.CandidateJson(candidates[1], names, DyeableFit.Defaults(candidates)[1]);
        Require(single["diffuses"]!.AsArray().Count == 1 && single["masks"]!.AsArray().Count == 0 && single["window_would_tick"]!["masks"] is null,
            $"build tool: one without masks lists its one diffuse and no mask tick ({single.ToJsonString()})");

        var slot = new TextureSlot { Type = TextureType.Diffuse };
        Require(BuildToolRules.MaskStatus(slot) == null, "build tool: a texture without masks shows none");
        slot.DyeableMasks.Add(new DyeableMask { Path = @"C:\made\up\Mask_Belt.png", Dye = InstantEdit.Services.Materials.DyeablePick.Dye2 });
        var masks = BuildToolRules.MaskStatus(slot);
        Require(masks is { Count: 1 } && (string?)masks[0]!["name"] == "Mask_Belt.png" && (string?)masks[0]!["pick"] == "dye2",
            $"build tool: a texture's masks show by name with their pick ({masks?.ToJsonString()})");
    }

    private static void NameLookup()
    {
        var items = new[] { "Ring of Rings", "Ring", "Ringed Gloves" };
        Require(BuildToolRules.FindByName(items, s => s, "ring") is ["Ring"]
                && BuildToolRules.FindByName(items, s => s, "ring gloves") is ["Ringed Gloves"]
                && BuildToolRules.FindByName(items, s => s, "rin").Count == 3,
            "build tool: a name finds the item named exactly that, else every item with each of its words");
    }

    private static void PmpPath(string testRoot)
    {
        var root = Path.Combine(testRoot, "build-tool", "mods");
        var outside = Path.Combine(testRoot, "build-tool", "out");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "taken.pmp"), "x");
        Require(BuildToolRules.PmpProblem(Path.Combine(outside, "Ring Mod.pmp"), root) == null
                && BuildToolRules.PmpProblem(Path.Combine(outside, "taken.pmp"), root) != null
                && BuildToolRules.PmpProblem(Path.Combine(root, "Ring Mod.pmp"), root) != null
                && BuildToolRules.PmpProblem(Path.Combine(outside, "Ring Mod.zip"), root) != null
                && BuildToolRules.PmpProblem("Ring Mod.pmp", root) != null
                && BuildToolRules.PmpProblem(Path.Combine(outside, "missing", "Ring Mod.pmp"), root) != null,
            "build tool: a .pmp goes only to a new, fully named .pmp file in a folder that exists, outside Penumbra's mod directory");
    }

    private static void PmpWrite(string testRoot)
    {
        var mod = Path.Combine(testRoot, "build-tool", "Ring Mod");
        Directory.CreateDirectory(Path.Combine(mod, "chara", "equipment"));
        File.WriteAllText(Path.Combine(mod, "meta.json"), "{}");
        File.WriteAllText(Path.Combine(mod, "default_mod.json"), "{}");
        File.WriteAllText(Path.Combine(mod, "chara", "equipment", "top.mdl"), "model");
        File.WriteAllText(Path.Combine(mod, "chara", "equipment", "top.mdl.bak"), "old");
        var pmp = Path.Combine(testRoot, "build-tool", "Ring Mod.pmp");

        var (files, bytes) = BuildToolRules.WritePmp(mod, pmp);
        using (var zip = ZipFile.OpenRead(pmp))
        {
            var names = zip.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToList();
            Require(files == 3 && bytes > 0 && names.SequenceEqual(["chara/equipment/top.mdl", "default_mod.json", "meta.json"]),
                "build tool: the .pmp holds the mod's files with '/' paths and meta.json at its root, and leaves .bak files out");
        }

        var before = File.ReadAllBytes(pmp);
        Reject(() => BuildToolRules.WritePmp(mod, pmp), "build tool: a .pmp that is there already is never replaced");
        Require(File.ReadAllBytes(pmp).SequenceEqual(before), "build tool: a refused .pmp write leaves the file that was there");

        var notMod = Path.Combine(testRoot, "build-tool", "not-a-mod");
        Directory.CreateDirectory(notMod);
        var refused = false;
        try { BuildToolRules.WritePmp(notMod, Path.Combine(testRoot, "build-tool", "none.pmp")); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused, "build tool: a folder without meta.json isn't packed");
        Require(!File.Exists(Path.Combine(testRoot, "build-tool", "none.pmp")), "build tool: a refused pack leaves no file behind");
    }
}
