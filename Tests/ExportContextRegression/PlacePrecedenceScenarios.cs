using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Which places of a mod can be on together and which one's part applies: the default files lose to any option, the
/// later group (or the higher priority) wins, inside a pick-any group the earlier option (or the higher priority), and
/// a pick-one group's options are never on together. The mod's order agrees with the check's.
/// </summary>
internal static class PlacePrecedenceScenarios
{
    public static void Run()
    {
        DefaultLoses();
        LaterGroupWins();
        PickAnyOrder();
        PickOneSiblingsApart();
        ModOrderMatchesTheCheck();
        ModMetaMatchesTheCheck();
        ModPicksFallBackToTheDefaults();
        ModPicksOfATurnedOffMod();
    }

    /// <summary>
    /// A mod turned off in the collection still has its picks there: they are what an option's view is seen with, not nothing.
    /// A pick-any group's 32nd option is picked by default when its bit is set.
    /// </summary>
    private static void ModPicksOfATurnedOffMod()
    {
        using var mod = RingMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var ids = new PackIds(meta.Groups);
        var red = meta.FindGroupView(ColourId)!.Options[0].Ref;
        var settings = ActiveSettings.ForRegression(false, [red]);
        var picks = PlacePrecedence.ModPicks(meta, settings.Picked);
        Require(picks.Contains(ids.Place(red)) && !picks.Contains(ids.Place(meta.FindGroupView(ColourId)!.Options[1].Ref)),
            $"mod picks: a mod turned off is seen with the picks the collection keeps for it ({picks.Count})");

        string Options(int count) => string.Join(", ", Enumerable.Range(0, count).Select(i => $$"""{ "Name": "O{{i}}", "Files": {} }"""));
        using var many = new TestModFolder().Meta($$"""
            { "FileVersion": 4, "Name": "Ring Mod Many", "Groups": [ { "Type": "Multi", "Name": "Many", "DefaultSettings": 2147483649, "Options": [ {{Options(32)}} ] } ] }
            """);
        var manyMeta = PenumbraModMeta.Load(many.Path);
        var manyIds = new PackIds(manyMeta.Groups);
        var group = manyMeta.Groups.Single();
        var on = PlacePrecedence.ModPicks(manyMeta, null);
        Require(on.Contains(manyIds.Place(group.Options[31].Ref)) && on.Contains(manyIds.Place(group.Options[0].Ref)) && on.Count == 3,
            $"mod picks: the 32nd option of a pick-any group is picked by its default bit ({on.Count})");
    }

    private const string ColourId = "c3a81f5e-7b20-4d96-8e4a-1f5c9b2d6e70";
    private const string ExtrasId = "c3a81f5e-7b20-4d96-8e4a-1f5c9b2d6e80";
    private const string SizeId   = "c3a81f5e-7b20-4d96-8e4a-1f5c9b2d6e90";

    /// <summary>
    /// A ring mod's meta.json: Colour (pick one, priority 2, Blue picked by default), Extras (pick any, priority 0, Gloss at option
    /// priority 4, Shine and Glow picked by default) and Size (pick one, priority -1, no default given); each option has a file.
    /// </summary>
    private static TestModFolder RingMod()
    {
        string Option(string group, int index, string name, int priority = 0)
            => $$"""{ "Id": "{{group[..^1]}}{{index + 1}}", "Name": "{{name}}", "Priority": {{priority}}, "Files": { "chara/accessory/a0001/texture/v01_c0101a0001_rir_{{name.ToLowerInvariant()}}.tex": "{{name}}.tex" } }""";
        var mod = new TestModFolder();
        foreach (var name in new[] { "Red", "Blue", "Shine", "Gloss", "Glow", "Small", "Large" })
            mod.File(name + ".tex", [1]);
        return mod.Meta($$"""
            {
              "FileVersion": 4,
              "Name": "Ring Mod",
              "Groups": [
                { "Type": "Single", "Id": "{{ColourId}}", "Name": "Colour", "Priority": 2, "DefaultSettings": 1,
                  "Options": [ {{Option(ColourId, 0, "Red")}}, {{Option(ColourId, 1, "Blue")}} ] },
                { "Type": "Multi", "Id": "{{ExtrasId}}", "Name": "Extras", "Priority": 0, "DefaultSettings": 5,
                  "Options": [ {{Option(ExtrasId, 0, "Shine")}}, {{Option(ExtrasId, 1, "Gloss", 4)}}, {{Option(ExtrasId, 2, "Glow")}} ] },
                { "Type": "Single", "Id": "{{SizeId}}", "Name": "Size", "Priority": -1,
                  "Options": [ {{Option(SizeId, 0, "Small")}}, {{Option(SizeId, 1, "Large")}} ] }
              ]
            }
            """);
    }

    /// <summary>A mod's places as <see cref="PlacePrecedence.ForMod"/> reads its meta.json rank as the check ranks them.</summary>
    private static void ModMetaMatchesTheCheck()
    {
        using var mod = RingMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var precedence = PlacePrecedence.ForMod(meta, mod.Path);
        var ids = new PackIds(meta.Groups);
        var containers = CheckModel.Build(meta, mod.Path).Containers
            .Where(c => c.Kind is ContainerKind.Default or ContainerKind.SingleOption or ContainerKind.MultiOption).ToList();
        Require(containers.Count == 8 && precedence.Groups.Select(g => (g.Name, g.Priority, g.Multi)).SequenceEqual([("Colour", 2, false), ("Extras", 0, true), ("Size", -1, false)]),
            $"precedence: the mod's groups come with their names, priorities and kinds ({string.Join(", ", precedence.Groups.Select(g => $"{g.Name} {g.Priority}"))})");

        var wrong = new List<string>();
        foreach (var a in containers)
            foreach (var b in containers.Where(b => b != a))
                if (precedence.Outranks(ids.Place(a.Option), ids.Place(b.Option)) != ModCheck.Outranks(a, b))
                    wrong.Add($"{a} over {b}");
        Require(wrong.Count == 0, $"precedence: the mod's places rank as the check ranks them ({string.Join("; ", wrong)})");

        string At(string group, int option) => ids.Place(meta.FindGroupView(group)!.Options[option].Ref);
        Require(precedence.Outranks(At(ColourId, 0), At(ExtrasId, 0)) && precedence.Outranks(At(ExtrasId, 1), At(ExtrasId, 0))
                && precedence.Outranks(At(ExtrasId, 0), At(ExtrasId, 2)) && precedence.Outranks(At(ExtrasId, 0), At(SizeId, 0)),
            "precedence: the higher group wins over the later one, and inside a pick-any group the higher option, then the earlier");
    }

    /// <summary>The collection's picks where it knows them; where it doesn't, the defaults meta.json gives.</summary>
    private static void ModPicksFallBackToTheDefaults()
    {
        using var mod = RingMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var ids = new PackIds(meta.Groups);
        string At(string group, int option) => ids.Place(meta.FindGroupView(group)!.Options[option].Ref);

        var defaults = PlacePrecedence.ModPicks(meta, null);
        Require(defaults.SetEquals([PackPlace.Default, At(ColourId, 1), At(ExtrasId, 0), At(ExtrasId, 2), At(SizeId, 0)]),
            $"mod picks: without the collection, a pick-one group's default index, a pick-any group's default bits, the first option without a default ({defaults.Count})");

        var red = meta.FindGroupView(ColourId)!.Options[0].Ref;
        var blue = meta.FindGroupView(ColourId)!.Options[1].Ref;
        var picks = PlacePrecedence.ModPicks(meta, option => option == red ? true : option == blue ? false : null);
        Require(picks.SetEquals([PackPlace.Default, At(ColourId, 0), At(ExtrasId, 0), At(ExtrasId, 2), At(SizeId, 0)]),
            $"mod picks: what the collection says wins; what it doesn't know falls back to the defaults ({picks.Count})");
    }

    private static PlacePrecedence Draft(out PortSession session)
    {
        session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var colour = session.AddGroup("Colour", multi: false);
        session.AddOption(colour, "Red");
        session.AddOption(colour, "Blue");
        var extras = session.AddGroup("Extras", multi: true);
        session.AddOption(extras, "Shine");
        session.AddOption(extras, "Gloss");
        return PlacePrecedence.ForDraft(session.Groups);
    }

    private static string At(PortSession session, int group, int option) => PackPlace.Of(session.Groups[group].Id, session.Groups[group].Options[option].Id);

    private static void DefaultLoses()
    {
        var precedence = Draft(out var session);
        var red = At(session, 0, 0);
        Require(precedence.Outranks(red, PackPlace.Default) && !precedence.Outranks(PackPlace.Default, red), "precedence: any option beats the default files");
        Require(!precedence.Outranks(PackPlace.Default, PackPlace.Default), "precedence: the default files don't beat themselves");
        Require(precedence.Ranked([PackPlace.Default, red])[0] == red, "precedence: ranked, the option comes first");
    }

    private static void LaterGroupWins()
    {
        var precedence = Draft(out var session);
        string red = At(session, 0, 0), shine = At(session, 1, 0);
        Require(precedence.Outranks(shine, red) && !precedence.Outranks(red, shine), "precedence: of two groups at one priority, the later wins");

        var ranked = new PlacePrecedence([
            new PrecedenceGroup("Colour", 5, false, [new(red, "Red", 0)]),
            new PrecedenceGroup("Extras", 0, true, [new(shine, "Shine", 0)])]);
        Require(ranked.Outranks(red, shine), "precedence: the higher group priority wins over the later group");
    }

    private static void PickAnyOrder()
    {
        var precedence = Draft(out var session);
        string shine = At(session, 1, 0), gloss = At(session, 1, 1);
        Require(precedence.Outranks(shine, gloss) && !precedence.Outranks(gloss, shine), "precedence: inside a pick-any group the earlier option wins");

        var ranked = new PlacePrecedence([new PrecedenceGroup("Extras", 0, true, [new(shine, "Shine", 0), new(gloss, "Gloss", 2)])]);
        Require(ranked.Outranks(gloss, shine), "precedence: inside a pick-any group the higher option priority wins");
    }

    private static void PickOneSiblingsApart()
    {
        var precedence = Draft(out var session);
        string red = At(session, 0, 0), blue = At(session, 0, 1), shine = At(session, 1, 0), gloss = At(session, 1, 1);
        Require(!precedence.Together(red, blue), "precedence: a pick-one group's options are never on together");
        Require(precedence.Together(shine, gloss), "precedence: a pick-any group's options can be");
        Require(precedence.Together(red, shine) && precedence.Together(PackPlace.Default, blue) && precedence.Together(red, red),
            "precedence: other groups, the default files and the place itself can be");

        var picks = precedence.DraftPicks();
        Require(picks.SetEquals([PackPlace.Default, red]), $"precedence: the build window has the default files and each pick-one group's first option on ({string.Join(", ", picks)})");
        var seen = precedence.SeenFrom(blue, picks);
        Require(seen.SetEquals([PackPlace.Default, blue]), $"precedence: seen from Blue, Blue is on and Red off ({string.Join(", ", seen)})");
        Require(precedence.SeenFrom(gloss, picks).SetEquals([PackPlace.Default, red, gloss]), "precedence: seen from a pick-any option, the picks stay");
    }

    /// <summary>Every pair of a mod's places ranks as the check ranks them (<see cref="ModCheck.Outranks"/>).</summary>
    private static void ModOrderMatchesTheCheck()
    {
        CheckContainer Option(int group, int option, ContainerKind kind, int groupPriority, int optionPriority)
            => new()
            {
                Option = new OptionRef($"g{group}", $"o{option}"), Kind = kind, DisplayName = $"g{group}/o{option}",
                GroupIndex = group, OptionIndex = option, GroupPriority = groupPriority, OptionPriority = optionPriority,
            };
        var containers = new List<CheckContainer>
        {
            new() { Option = OptionRef.Default, Kind = ContainerKind.Default, DisplayName = "Default" },
            Option(0, 0, ContainerKind.SingleOption, 0, 0), Option(0, 1, ContainerKind.SingleOption, 0, 0),
            Option(1, 0, ContainerKind.MultiOption, 0, 0), Option(1, 1, ContainerKind.MultiOption, 0, 3), Option(1, 2, ContainerKind.MultiOption, 0, 0),
            Option(2, 0, ContainerKind.MultiOption, -2, 0), Option(2, 1, ContainerKind.MultiOption, -2, 0),
            Option(3, 0, ContainerKind.SingleOption, 4, 0),
        };
        string PlaceOf(OptionRef option) => option.IsDefault ? PackPlace.Default : option.Group + "/" + option.Option;
        var precedence = PlacePrecedence.ForContainers(containers, PlaceOf, option => (option.Group, option.Option));

        var wrong = new List<string>();
        foreach (var a in containers)
            foreach (var b in containers.Where(b => b != a))
                if (precedence.Outranks(PlaceOf(a.Option), PlaceOf(b.Option)) != ModCheck.Outranks(a, b))
                    wrong.Add($"{a} over {b}");
        Require(wrong.Count == 0, $"precedence: a mod's places rank as the check ranks them ({string.Join("; ", wrong)})");
        Require(!precedence.Together(PlaceOf(containers[1].Option), PlaceOf(containers[2].Option))
                && precedence.Together(PlaceOf(containers[3].Option), PlaceOf(containers[4].Option)),
            "precedence: a mod's pick-one options are apart, its pick-any options together");
    }
}
