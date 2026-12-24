using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Build;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Combining groups of the build window: the combinations follow the group's options, whatever is done to those, and to nothing else.</summary>
internal static class CombiningDraftScenarios
{
    private const string TopTex  = "chara/equipment/e6000/texture/v01_c0201e6000_top_d.tex";
    private const string LegsTex = "chara/equipment/e6000/texture/v01_c0201e6000_dwn_d.tex";
    private const string GameTex = "chara/equipment/e0100/texture/v01_c0201e0100_top_d.tex";

    public static void Run()
    {
        ChoicesMakeCombinations();
        WholeItemsAreNamedAndFoldersShort();
        CombinationsAreFixed();
        CopiedAndUndone();
        PastedFromAMod();
        Checked();
        ImcGroups();
    }

    private static PortSession Session()
    {
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        session.LoadedForRegression();
        session.KeepUndo();
        session.SettleUndo();
        return session;
    }

    private static string Of(PackGroup group, int combination) => PackPlace.Of(group.Id, group.Options[combination].Id);
    private static string Names(PackGroup group) => string.Join(",", group.Options.Select(o => o.Name));

    /// <summary>Marks a combination with a swap, so the tests can follow it.</summary>
    private static void Mark(PortSession session, PackGroup group, int combination, string path = TopTex)
        => Require(session.Entries(Of(group, combination)).SetSwap(null, path, GameTex) == null, "combining group: a combination takes a swap");

    private static string Marked(PortSession session, PackGroup group) => string.Join(",", group.Options.Where(o => session.HasContents(PackPlace.Of(group.Id, o.Id))).Select(o => o.Name));

    private static void ChoicesMakeCombinations()
    {
        var session = Session();
        var group = session.AddCombiningGroup("Layers");
        Require(group is { Combining: true, Multi: false } && Names(group) == "(none)", $"combining group: a new one has the empty combination ({Names(group)})");
        var belt = session.AddChoice(group, "Belt")!;
        Mark(session, group, 1);
        session.AddChoice(group, "Coat");
        Require(Names(group) == "(none),Belt,Coat,Belt + Coat", $"combining group: every combination, in the order of its bits ({Names(group)})");
        Require(Marked(session, group) == "Belt,Belt + Coat", $"combining group: a new option starts with what each combination without it has ({Marked(session, group)})");
        Require(!ReferenceEquals(group.Options[1].Extras.Swaps[0], group.Options[3].Extras.Swaps[0]), "combining group: as its own copy");

        session.SetChoiceOn(belt, true);
        Require(group.DefaultSettings() == 1 && group.StartsOn(group.Options[1]) && !group.StartsOn(group.Options[0]) && !group.StartsOn(group.Options[3]),
            "combining group: the combination of the options on by default is the one in use");

        var ids = group.Options.Select(o => o.Id).ToList();
        session.MoveChoice(group, 0, 1);
        Require(Names(group) == "(none),Coat,Belt,Coat + Belt" && group.Options.Select(o => o.Id).SequenceEqual([ids[0], ids[2], ids[1], ids[3]]) && group.DefaultSettings() == 2,
            $"combining group: moving an option keeps each combination's contents ({Names(group)})");
        Require(Marked(session, group) == "Belt,Coat + Belt", $"combining group: and their files ({Marked(session, group)})");

        session.RenameChoice(group, belt, "Sash");
        Require(Names(group) == "(none),Coat,Sash,Coat + Sash", $"combining group: a rename shows in every combination ({Names(group)})");

        session.Focus(Target.ForPackOption(Of(group, 3)));
        session.RemoveChoice(group, group.Choices[0]);
        Require(Names(group) == "(none),Sash" && group.Options[1].Id == ids[1] && session.Selection == Target.ForPackGroup(group.Id),
            $"combining group: a removed option takes its combinations and the selection leaves them ({Names(group)})");

        for (int i = group.Choices.Count; i < PortSession.MaxChoices; i++)
            Require(session.AddChoice(group, $"Extra {i}") != null, "combining group: up to the limit");
        Require(session.AddChoice(group, "Too many") == null && PortSession.WhyNoNewOption(group) != null && group.Options.Count == 1 << PortSession.MaxChoices,
            $"combining group: then full ({group.Options.Count})");
        // Three moved to the front, checked against what each combination was made of.
        var before = group.Options.ToDictionary(o => o.Id, o => o.Name.Split(" + ").Order().ToList());
        session.MoveChoice(group, 3, -3);
        Require(group.Options.All(o => before[o.Id].SequenceEqual(o.Name.Split(" + ").Order())), "combining group: a move over several options keeps every combination");
    }

    private static void WholeItemsAreNamedAndFoldersShort()
    {
        var session = Session();
        var group = session.AddCombiningGroup("Layers");
        session.AddChoice(group, "Belt");
        var target = new AnimationTarget(AnimationSubject.EmoteTag | 904, "Wave", 0, "/wave", [new AnimationTimelineRef(2, "emote/wave_loop", "Loop", true, null)]);
        var item = new PortItem(new AnimationSubject(target)) { Animation = AnimationSetup.For(target) };
        session.Items.Add(item);
        session.AddChoice(group, "Coat");
        Require(session.Status is not { Severity: Severity.Warning }, "combining group: an item in the default files stays in every combination");
        Require(session.SetPlace(item, Of(group, 1)), "combining group: an item goes into a combination");
        session.AddChoice(group, "Hat");
        Require(session.PlaceOf(item) == Of(group, 1) && session.Status is { Severity: Severity.Warning },
            "combining group: an item in one combination alone stays there when a choice is added, with a warning");

        foreach (var choice in group.Choices.ToList())
            session.RenameChoice(group, choice, choice.Name + new string('n', 70));
        var paths = new BuildPaths([group]);
        var folders = group.Options.Select(o => paths.RelFor(PackPlace.Of(group.Id, o.Id), "a.tex").Split('/')[1]).ToList();
        Require(folders.All(f => f.Length <= BuildPaths.MaxSegment + 5) && folders.Distinct(StringComparer.OrdinalIgnoreCase).Count() == folders.Count,
            $"combining group: long combinations still get a folder each ({folders.Max(f => f.Length)})");
    }

    private static void CombinationsAreFixed()
    {
        var session = Session();
        var group = session.AddCombiningGroup("Layers");
        session.AddChoice(group, "Belt");
        session.AddChoice(group, "Coat");
        var names = Names(group);
        session.Rename(group.Options[1], "Other");
        session.RemoveOption(group, group.Options[1]);
        session.MoveOption(group, 1, 1);
        session.SetMulti(group, true);
        session.SetOnByDefault(group, group.Options[1], true);
        Require(session.AddOption(group, "Other") == null && Names(group) == names && !group.Multi && group.DefaultSettings() == 0, "combining group: its combinations can't be edited by themselves");

        var colours = session.AddGroup("Colours", multi: false);
        var red = session.AddOption(colours, "Red")!;
        var blue = session.AddOption(colours, "Blue")!;
        var entry = new PackEntry(group.Id, group.Options[1].Id, "Belt");
        Require(session.WhyNotMove(entry, new PackDrop(Of(colours, 0), null, DropAt.Into)) != null && session.WhyNotMove(entry, new PackDrop(null, colours.Id, DropAt.Into)) != null,
            "combining group: a combination can't be dragged out");
        Require(session.WhyNotMove(new PackEntry(colours.Id, red.Id, "Red"), new PackDrop(null, group.Id, DropAt.Into)) != null
                && session.WhyNotMove(new PackEntry(colours.Id, red.Id, "Red"), new PackDrop(Of(group, 1), null, DropAt.After)) != null, "combining group: an option can't become a combination");
        Require(session.WhyNotMove(new PackEntry(colours.Id, null, "Colours"), new PackDrop(null, group.Id, DropAt.Into)) != null
                && session.WhyNotMove(new PackEntry(group.Id, null, "Layers"), new PackDrop(null, colours.Id, DropAt.Into)) != null, "combining group: no group merges with one");
        Require(session.WhyNotMove(new PackEntry(group.Id, null, "Layers"), new PackDrop(null, colours.Id, DropAt.After)) == null, "combining group: it can be reordered");

        Mark(session, colours, 1);
        session.Move([new PackEntry(colours.Id, blue.Id, "Blue")], new PackDrop(Of(group, 3), null, DropAt.Into));
        Require(Marked(session, group) == "Belt + Coat" && !colours.Options.Contains(blue), $"combining group: an option can be merged into a combination ({Marked(session, group)})");
    }

    private static void CopiedAndUndone()
    {
        var session = Session();
        var group = session.AddCombiningGroup("Layers");
        session.SetChoiceOn(session.AddChoice(group, "Belt")!, true);
        Mark(session, group, 1);
        session.TickUndo(0);
        session.Duplicate(group);
        var copy = session.Groups[1];
        Require(copy is { Combining: true, Choices: [{ Name: "Belt", OnByDefault: true }] } && Names(copy) == Names(group) && Marked(session, copy) == "Belt"
                && copy.Choices[0].Id != group.Choices[0].Id && copy.Options[0].Id != group.Options[0].Id, "combining group: a duplicate has its own options and combinations");
        session.TickUndo(0);
        session.AddChoice(copy, "Coat");
        session.TickUndo(0);
        Require(session.Undo() && session.Groups[1] is { Choices.Count: 1, Options.Count: 2 } && session.Redo() && session.Groups[1] is { Choices.Count: 2, Options.Count: 4 },
            "combining group: Undo and Redo take the option with its combinations");

        session.CopyOption(session.Groups[0], session.Groups[0].Options[1]);
        Require(session.WhyNotPaste(PackPaste.Into(session.Groups[0].Id)) != null && session.WhyNotPaste(PackPaste.IntoPlace(Of(session.Groups[0], 0))) == null,
            "combining group: a copied option goes into a combination, not beside them");
        Require(session.PasteAfter(session.Groups[0], session.Groups[0].Options[0]) && Marked(session, session.Groups[0]) == "(none),Belt" && session.Groups[0].Options.Count == 2
                && session.WhyNotPaste(PackPaste.IntoPlace(Of(session.Groups[0], 0))) != null, "combining group: pasted into an empty one it fills it, and only an empty one");
    }

    private static void PastedFromAMod()
    {
        var folder = Path.Combine(Path.GetTempPath(), "instant-edit-combining-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "a.tex"), [1]);
            var meta = PenumbraModMeta.Parse($$"""
                { "FileVersion": 4, "Name": "Source Mod", "Groups": [
                  { "Type": "Combining", "Id": "b3c1d7a4-0f52-4e86-9c3a-5d8e1f7b2a01", "Name": "Layers", "DefaultSettings": 2, "Options": [
                    { "Id": "b3c1d7a4-0f52-4e86-9c3a-5d8e1f7b2a02", "Name": "Belt", "Description": "A belt" }, { "Id": "b3c1d7a4-0f52-4e86-9c3a-5d8e1f7b2a03", "Name": "Coat" } ],
                    "Containers": [ {}, { "Files": { "{{TopTex}}": "a.tex" } }, {}, { "FileSwaps": { "{{LegsTex}}": "{{GameTex}}" } } ] } ] }
                """);
            var session = Session();
            session.ModCopy = ModPaste.CopyGroup(meta, folder, "Source Mod", meta.Groups[0].Id);
            Require(session.WhyNotPaste(PackPaste.NewGroup) == null, "combining group: one copied in a mod can be pasted");
            session.Paste(PackPaste.NewGroup);
            var group = session.Groups.Single();
            Require(group is { Combining: true, Multi: false, Choices: [{ Name: "Belt", Description: "A belt", OnByDefault: false }, { Name: "Coat", OnByDefault: true }] }
                    && Names(group) == "(none),Belt,Coat,Belt + Coat" && Marked(session, group) == "Belt,Belt + Coat" && group.Options[1].Extras.Files.Single().Source == Path.Combine(folder, "a.tex"),
                $"combining group: with its options and each combination's files ({Names(group)}; {Marked(session, group)})");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>IMC groups share the choices of combining ones, but carry no files: nothing can be put into them, and a part belongs to one option.</summary>
    private static void ImcGroups()
    {
        var session = Session();
        var imc = MetaEntryForm.New(MetaType.Imc);
        MetaEntryForm.SetItem(imc, 6000, 2);
        var group = session.AddImcGroup(" Switches ", imc);
        Require(group is { Name: "Switches", HasChoices: true, Combining: false, Options.Count: 0, Imc: { AllVariants: true, OnlyAttributes: true } }
                && PortSession.ImcOf(group) is { } read && Newtonsoft.Json.Linq.JToken.DeepEquals(read, imc), "IMC group: a new one is about its item and has no options");
        var belt = session.AddChoice(group, "Belt")!;
        var cape = session.AddChoice(group, "Cape")!;
        Require(session.SetParts(group, belt, 0b11) && !session.SetParts(group, cape, 0b10) && session.SetParts(group, cape, 0b100) && PortSession.OtherParts(group, belt) == 0b100,
            "IMC group: a part belongs to one option");
        session.SetChoiceOn(cape, true);
        session.MoveChoice(group, 1, -1);
        Require(group.Options.Count == 0 && group.DefaultSettings() == 1 && PortSession.PickNames(group).SequenceEqual(["Cape", "Belt"]), "IMC group: options move with their default");

        session.SetMulti(group, true);
        var colours = session.AddGroup("Colours", multi: false);
        var red = session.AddOption(colours, "Red")!;
        Require(!group.Multi && session.AddOption(group, "Red") == null
                && session.WhyNotMove(new PackEntry(colours.Id, red.Id, "Red"), new PackDrop(null, group.Id, DropAt.Into)) == PortSession.NoFiles
                && session.WhyNotMove(new PackEntry(colours.Id, null, "Colours"), new PackDrop(null, group.Id, DropAt.Into)) != null
                && session.WhyNotMove(new PackEntry(group.Id, null, "Switches"), new PackDrop(null, colours.Id, DropAt.Into)) != null
                && session.WhyNotMove(new PackEntry(group.Id, null, "Switches"), new PackDrop(null, colours.Id, DropAt.After)) == null, "IMC group: it takes no files or options, and can be reordered");
        session.CopyOption(colours, red);
        Require(session.WhyNotPaste(PackPaste.Into(group.Id)) == PortSession.NoFiles, "IMC group: no option is pasted into it");

        session.TickUndo(0);
        session.Duplicate(group);
        var copy = session.Groups[1];
        Require(copy.Imc is { } own && !ReferenceEquals(own, group.Imc) && own.Item == group.Imc!.Item && copy.Choices.Select(c => c.Parts).SequenceEqual([0b100, 0b11]), "IMC group: a duplicate has the item and parts");
        session.TickUndo(0);
        session.SetImc(copy, imc, allVariants: false, onlyAttributes: true);
        session.TickUndo(0);
        Require(session.Undo() && session.Groups[1].Imc!.AllVariants && session.Redo() && !session.Groups[1].Imc!.AllVariants, "IMC group: Undo and Redo take its settings");

        var rows = ContentsRows.Draft([], session.Groups, _ => PackPlace.Default, byOption: true, "", new ContentsFolding());
        Require(rows.Any(r => r is { Kind: ContentsRowKind.Group, Group: { Type: ModGroupType.Imc, OptionCount: 2 } }) && rows.Count(r => r.Kind == ContentsRowKind.Place) == 2, "IMC group: the list shows it without places");
        Require(ContentsRows.Draft([], session.Groups, _ => PackPlace.Default, byOption: true, "cape", new ContentsFolding()).Any(r => r.Group?.Pack?.Id == group.Id), "IMC group: found by an option's name");

        List<PortIssue> Issues(params PackGroup[] groups)
        {
            var issues = new List<PortIssue>();
            PortValidator.ValidateImcGroups(groups, [], [], _ => false, issues, _ => { });
            return issues;
        }
        Require(Issues(group).Count == 0 && Issues(group, copy).Single() is { Severity: Severity.Warning } twice && twice.Target == Target.ForPackGroup(copy.Id), "IMC group: two about one item are pointed out");
        cape.Parts = 0;
        Require(Issues(group).Single().Severity == Severity.Warning, "IMC group: an option that switches nothing is pointed out");
        group.Imc!.Item = "{";
        Require(PortSession.ImcOf(group) == null && Issues(group).Single().Severity == Severity.Error, "IMC group: one that names no item is an error");
        var parts = new PartsGroupView(Guid.NewGuid(), EquipSlot.Body, 6000, [], "Top", "Top Parts", "Top Parts", [], false, PartsProblem.None, [], []);
        var against = new List<PortIssue>();
        PortValidator.ValidateImcGroups([copy], [parts], [], _ => false, against, _ => { });
        PortValidator.ValidateImcGroups([copy], [parts with { LeftOut = true }], [], _ => false, against, _ => { });
        Require(against.Count == 1, "IMC group: an item's own Parts group is pointed out, unless it is left out");
        ImcGroupClashes();
        ImcGroupKeepsTheLook();
    }

    /// <summary>Two IMC groups clash only when they change the same variant of the same thing, gear or not, and both are built.</summary>
    private static void ImcGroupClashes()
    {
        static PackGroup Group(string name, int variant, bool all, string type = "Equipment")
        {
            var imc = MetaEntryForm.New(MetaType.Imc);
            MetaEntryForm.SetItem(imc, 6000, (ushort)variant);
            imc["Manipulation"]!["ObjectType"] = type;
            if (type == "Monster")
                (imc["Manipulation"]!["SecondaryId"], imc["Manipulation"]!["EquipSlot"], imc["Manipulation"]!["BodySlot"]) = (1L, "Unknown", "Body");
            return new() { Name = name, Imc = new PackImc { Item = imc.ToString(Newtonsoft.Json.Formatting.None), AllVariants = all }, Choices = [new() { Name = "Belt", Parts = 1 }] };
        }
        static int Clashes(params PackGroup[] groups)
        {
            var issues = new List<PortIssue>();
            PortValidator.ValidateImcGroups(groups, [], [], _ => false, issues, _ => { });
            return issues.Count;
        }
        Require(Clashes(Group("One", 1, false), Group("Two", 2, false)) == 0, "IMC clash: two variants apart don't clash");
        Require(Clashes(Group("One", 1, false), Group("Two", 1, false)) == 1 && Clashes(Group("One", 1, false), Group("All", 2, true)) == 1, "IMC clash: one variant twice does, also through every variant");
        Require(Clashes(Group("One", 1, true, "Monster"), Group("Two", 1, true, "Monster")) == 1, "IMC clash: a monster's groups clash too");
        var empty = Group("Empty", 1, true);
        empty.Choices.Clear();
        Require(Clashes(empty, Group("One", 1, true)) == 0, "IMC clash: a group left out of the build clashes with none");
    }

    /// <summary>An IMC group for an item with materials or an effect is written with their folder and number, or says why it can't be.</summary>
    private static void ImcGroupKeepsTheLook()
    {
        static ModImcOverride Row(byte variant, byte vfx = 0) => new()
        {
            Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = vfx, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        };
        static ItemBuildRequest Item(bool materials, string option, params ModImcOverride[] rows) => new()
        {
            Option = option, Subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }), Models = [],
            Materials = materials ? [new MaterialSetup()] : [], ModelMaterialSlots = [], NativeRaces = [], ImcOverrides = [.. rows],
        };
        var json = MetaEntryForm.New(MetaType.Imc);
        MetaEntryForm.SetItem(json, 6000, 1);
        json["Manipulation"]!["Entry"]!["MaterialId"] = 2L;
        var imc = new PackImc { Item = json.ToString(Newtonsoft.Json.Formatting.None) };
        static bool InOption(ItemBuildRequest item) => item.Option.Length > 0;

        Require(ReferenceEquals(ImcGroupLook.For(imc, [Item(false, "", Row(1))], InOption).Imc, imc), "IMC look: an item that writes no rows changes nothing");
        var carried = ImcGroupLook.For(imc, [Item(true, "", Row(1, 7), Row(2, 7))], InOption);
        var entry = Newtonsoft.Json.Linq.JObject.Parse(carried.Imc.Item)["Manipulation"]!["Entry"]!;
        Require(carried is { Problem: ImcLookProblem.None, Item: "Top", Imc: { OnlyAttributes: false, AllVariants: true } } && (int)entry["MaterialId"]! == 1 && (int)entry["VfxId"]! == 7
                && (int)entry["AttributeMask"]! == 1023 && imc.OnlyAttributes, "IMC look: the group takes the item's folder and effect, and the set-up stays as it is");
        Require(ImcGroupLook.For(imc, [Item(true, "", Row(1), Row(2, 7))], InOption) is { Problem: ImcLookProblem.VariantsDiffer } differ && ReferenceEquals(differ.Imc, imc), "IMC look: variants that differ can't be carried");
        Require(ImcGroupLook.For(new PackImc { Item = imc.Item, AllVariants = false }, [Item(true, "", Row(1), Row(2, 7))], InOption).Problem == ImcLookProblem.None, "IMC look: unless the group changes one of them");
        Require(ImcGroupLook.For(imc, [Item(true, "x/y", Row(1))], InOption).Problem == ImcLookProblem.InOption, "IMC look: nor can an item in an option");

        var typed = new PackGroup { Name = "Switches", Imc = new PackImc { Item = imc.Item, OnlyAttributes = false }, Choices = [new() { Name = "Belt", Parts = 1 }] };
        var issues = new List<PortIssue>();
        PortValidator.ValidateImcGroups([typed], [], [Item(true, "", Row(1))], InOption, issues, group => group.Imc!.OnlyAttributes = true);
        Require(issues.Single() is { Severity: Severity.Warning, Fix: { } }, "IMC look: a material of the group's own is pointed out");
        issues[0].Fix!.Apply();
        issues.Clear();
        PortValidator.ValidateImcGroups([typed], [], [Item(true, "", Row(1))], InOption, issues, _ => { });
        Require(issues.Count == 0, "IMC look: and Parts only fixes it");
    }

    private static void Checked()
    {
        var session = Session();
        var group = session.AddCombiningGroup("Layers");
        List<PortIssue> Issues()
        {
            var issues = new List<PortIssue>();
            PortValidator.ValidateNames(session.Groups, issues);
            return issues;
        }
        Require(Issues().Single().Severity == Severity.Warning, "combining group: one without options is warned about");
        session.AddChoice(group, "Belt");
        Require(Issues().Count == 0, "combining group: one option is enough");
        session.AddChoice(group, "belt");
        Require(Issues().Single() is { Severity: Severity.Error } same && same.Target == Target.ForPackGroup(group.Id), "combining group: two options of one name are an error once");
    }
}
