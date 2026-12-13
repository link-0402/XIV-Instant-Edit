using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Move up and Move down through a mod window's session (<see cref="ModSession.MoveOption"/>,
/// <see cref="ModSession.MoveGroup"/>) on a mod without ids: meta.json gets the new order, and the set-ups
/// saved beside it, what is open and where the item browser adds follow the options to their new addresses.
/// </summary>
internal static class ModReorderScenarios
{
    private const string Texture = "chara/equipment/e0001/texture/v01_c0101e0001_top_n.tex";

    public static void Run()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-reorder-" + Guid.NewGuid().ToString("N"));
        var mod = Path.Combine(root, "Mods", "Ring Mod");
        Directory.CreateDirectory(mod);
        try
        {
            SetUpsFollowAReorderByPosition(mod);
            var other = Path.Combine(root, "Mods", "Ring Mod Two");
            Directory.CreateDirectory(other);
            LetWinOrdersAndRaises(other);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    private static JsonObject Group(string name, params string[] options) => new()
    {
        ["Type"]    = "Single",
        ["Name"]    = name,
        ["Options"] = new JsonArray(options.Select(o => (JsonNode)new JsonObject { ["Name"] = o }).ToArray()),
    };

    private static void SetUpsFollowAReorderByPosition(string mod)
    {
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Name"]        = "Ring Mod",
            ["Groups"]      = new JsonArray(Group("Colour", "Red", "Blue"), Group("Size", "Small", "Large")),
        }.ToJsonString());
        OptionRef red = new("#0", "#0"), blue = new("#0", "#1");
        var sidecar = new StudioProject();
        // What a write left here: a file picked from outside the mod would be let go of as the mod opens.
        sidecar.Ledger.Files.Add(new LedgerFile { Option = red.Serialize(), GamePath = Texture, RelPath = @"instant_edit\top_n.tex" });
        sidecar.AddedItems.Add(new AddedItem { Key = 4242, Name = "Ring Mod", Option = blue.Serialize() });
        StudioProjectStore.Save(mod, sidecar);

        var (_, session) = AdoptionScenarios.Open(mod);
        session.AddInto = blue;
        session.Selection = Target.ForRoot(ResourceGraph.OptionRootId(red));
        Require(!session.MoveOption(blue, 1) && !session.MoveOption(red, -1) && session.MoveOption(red, 1),
            "mod reorder: an option moves one place, and not past either end");
        Require(PenumbraModMeta.Load(mod).FindGroupView("#0")!.Options.Select(o => o.Name).SequenceEqual(["Blue", "Red"]),
            "mod reorder: meta.json has the new order");
        var saved = StudioProjectStore.Load(mod)!;
        Require(saved.Ledger.Files.Single().Option == blue.Serialize() && saved.AddedItems.Single().Option == red.Serialize(),
            $"mod reorder: the saved set-ups follow their options to the addresses they trade ({saved.Ledger.Files.Single().Option}, {saved.AddedItems.Single().Option})");
        Require(session.AddInto == red && session.Selection == Target.ForRoot(ResourceGraph.OptionRootId(blue)),
            $"mod reorder: where the item browser adds and the open option follow too ({session.AddInto}, {session.Selection})");

        Require(session.MoveGroup("#0", 1) && !session.MoveGroup("#1", 1), "mod reorder: a group moves one place, and not past the end");
        saved = StudioProjectStore.Load(mod)!;
        Require(PenumbraModMeta.Load(mod).Groups.Select(g => g.Name).SequenceEqual(["Size", "Colour"])
                && saved.Ledger.Files.Single().Option == "#1/#1" && saved.AddedItems.Single().Option == "#1/#0",
            $"mod reorder: after a group moved, the saved set-ups name its options at their new place ({saved.Ledger.Files.Single().Option}, {saved.AddedItems.Single().Option})");
        Require(session.AddInto == new OptionRef("#1", "#0") && session.Selection == Target.ForRoot(ResourceGraph.OptionRootId(new OptionRef("#1", "#1"))),
            $"mod reorder: so do the add target and the open option ({session.AddInto}, {session.Selection})");

        session.Selection = Target.ForRoot(ResourceGraph.GroupRootId("#1"));
        Require(session.MoveGroup("#1", -1) && session.Selection == Target.ForRoot(ResourceGraph.GroupRootId("#0")),
            $"mod reorder: an open group stays open where it went ({session.Selection})");
    }

    /// <summary>
    /// "Let win" in a mod window's option view (<see cref="ModSession.LetWin"/>) on a mod without ids: the group moves to just after the
    /// winner's and takes its priority when that is higher; inside a Multi group the option moves to just before the winner and takes its
    /// option priority when that is higher. meta.json keeps it, and the mod's order then lets the option win.
    /// </summary>
    private static void LetWinOrdersAndRaises(string mod)
    {
        JsonObject Option(string name, int priority = 0) => new() { ["Name"] = name, ["Priority"] = priority };
        JsonObject Of(string name, string type, int priority, params JsonObject[] options) => new()
        {
            ["Type"] = type, ["Name"] = name, ["Priority"] = priority, ["Options"] = new JsonArray(options.Select(o => (JsonNode)o).ToArray()),
        };
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Name"]        = "Ring Mod Two",
            ["Groups"]      = new JsonArray(Of("Colour", "Single", 5, Option("Red"), Option("Blue")), Of("Size", "Single", 0, Option("Small"), Option("Large")),
                                            Of("Extras", "Multi", 0, Option("Shine"), Option("Gloss", 3))),
        }.ToJsonString());
        var (_, session) = AdoptionScenarios.Open(mod);
        PenumbraModMeta Saved() => PenumbraModMeta.Load(mod);
        OptionRef Where(PenumbraModMeta meta, string group, string option)
            => meta.Groups.Single(g => g.Name == group).Options.Single(o => o.Name == option).Ref;
        bool Wins(string group, string option, string overGroup, string overOption)
        {
            var meta = Saved();
            var ids = new PackIds(meta.Groups);
            return InstantEdit.Studio.Services.Nodes.PlacePrecedence.ForMod(meta, mod)
                .Outranks(ids.Place(Where(meta, group, option)), ids.Place(Where(meta, overGroup, overOption)));
        }
        string Order() => string.Join(", ", Saved().Groups.Select(g => $"{g.Name} {Saved().GroupPriority(g.Id)}"));

        Require(!Wins("Size", "Small", "Colour", "Red") && session.LetWin(Where(Saved(), "Size", "Small"), Where(Saved(), "Colour", "Red"))
                && Saved().Groups.Select(g => g.Name).SequenceEqual(["Colour", "Size", "Extras"]) && Saved().GroupPriority("#1") == 5
                && Wins("Size", "Small", "Colour", "Red"),
            $"mod let win: a later group with a lower priority takes the winner's priority and stays where it is ({Order()})");

        Require(session.LetWin(Where(Saved(), "Colour", "Red"), Where(Saved(), "Extras", "Shine"))
                && Saved().Groups.Select(g => g.Name).SequenceEqual(["Size", "Extras", "Colour"]) && Saved().GroupPriority("#2") == 5
                && Wins("Colour", "Red", "Extras", "Shine"),
            $"mod let win: an earlier group moves to just after the winner's, keeping its higher priority ({Order()})");

        string Options() => string.Join(", ", Saved().Groups.Single(g => g.Name == "Extras").Options.Select(o => $"{o.Name} {Saved().OptionPriority(o.Ref)}"));
        Require(!Wins("Extras", "Shine", "Extras", "Gloss") && session.LetWin(Where(Saved(), "Extras", "Shine"), Where(Saved(), "Extras", "Gloss"))
                && Options() == "Shine 3, Gloss 3" && Wins("Extras", "Shine", "Extras", "Gloss"),
            $"mod let win: an earlier option of a pick-any group takes the winner's higher option priority ({Options()})");
        Require(session.LetWin(Where(Saved(), "Extras", "Gloss"), Where(Saved(), "Extras", "Shine"))
                && Options() == "Gloss 3, Shine 3" && Wins("Extras", "Gloss", "Extras", "Shine"),
            $"mod let win: a later option moves to just before the winner ({Options()})");
        Require(!session.LetWin(Where(Saved(), "Extras", "Gloss"), Where(Saved(), "Extras", "Shine")),
            "mod let win: one that wins already changes nothing");
    }
}
