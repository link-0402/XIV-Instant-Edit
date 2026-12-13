using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Move up and Move down in an open mod (<see cref="PenumbraModMeta.MoveOption"/>, <see cref="PenumbraModMeta.MoveGroup"/>),
/// a group switched between single and multi-select (<see cref="PenumbraModMeta.SetGroupType"/>), and a group dragged onto another group (<see cref="GroupMerge"/>): same-named options join, the others
/// come along as new options, the emptied group goes, and what is set up for them follows.
/// </summary>
internal static partial class OptionMoveScenarios
{
    public static void RunReorderAndMerge()
    {
        AnOptionMovesUpAndDown();
        AGroupMovesUpAndDown();
        AGroupSwitchesBetweenSingleAndMulti();
        ReorderedPositionsTradeTheirSetUps();
        AnOptionGoesIntoAnotherGroupWhole();
        WhatAGroupCantBeDroppedOn();
        SameNamedOptionsJoinAndTheGroupGoes();
        OptionsWithoutAMatchComeAlong();
        AMergeTakesItsSetUpsAlong();
        AMergeByPositionFollowsTheGroupsThatMoveUp();
        AMergeWhoseGroupsChangedMeanwhileIsRefused();
        AMergeClashNeedsTheGoAhead();
        AMergeWriteThatFailsLeavesNothing();
    }

    /// <summary>Changes the mod's groups as meta.json has them (top 0, dwn 1, sho 2, glv 3, Extras 4, Body 5, Gloves 6).</summary>
    private static void EditGroups(TestModFolder mod, Action<JArray> edit)
    {
        var root = JObject.Parse(mod.ReadMeta());
        edit((JArray)root["Groups"]!);
        mod.Meta(root.ToString());
    }

    private static IEnumerable<string> Names(PenumbraModMeta meta, string groupId) => meta.FindGroupView(groupId)!.Options.Select(o => o.Name);

    private static long? DefaultOf(PenumbraModMeta meta, string groupId) => (long?)meta.CopyGroup(groupId)?["DefaultSettings"];

    private static MergePlan PlanMerge(PenumbraModMeta meta, TestModFolder mod, string from, string into, Func<OptionRef, string, bool>? replaced = null)
        => GroupMerge.Plan(meta, mod.Path, from, into, new HashSet<string>(), new HashSet<string>(), replaced ?? ((_, _) => false));

    /// <summary>Works out a merge against the mod on disk, writes its files, and saves it.</summary>
    private static (MergePlan Plan, GroupMergeResult Result, PenumbraModMeta Meta) Merge(TestModFolder mod, string from, string into)
    {
        var plan = PlanMerge(PenumbraModMeta.Load(mod.Path), mod, from, into);
        GroupMerge.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        var result = GroupMerge.Apply(fresh, plan, replaceClashes: false);
        fresh.Save(mod.Path, backupFirst: false);
        return (plan, result, fresh);
    }

    private static void AnOptionMovesUpAndDown()
    {
        using var mod = DressMod();
        EditGroups(mod, groups =>
        {
            groups[4]["DefaultSettings"] = 1;   // Extras: Shine picked
            groups[6]["DefaultSettings"] = 1;   // Gloves: Short picked
        });
        var meta = PenumbraModMeta.Load(mod.Path);
        var revision = meta.Revision;
        Require(meta.MoveOption(Shine, 1, out var moved) && moved.Count == 0 && meta.Revision > revision
                && Names(meta, ExtrasId).SequenceEqual(["Shine too", "Shine"]) && DefaultOf(meta, ExtrasId) == 2,
            $"an option moved down trades places with the next, and a multi-select group's default picks stay on their options ({DefaultOf(meta, ExtrasId)})");
        Require(!meta.MoveOption(Shine, 1, out _) && !meta.MoveOption(ShineToo, -1, out _) && !meta.MoveOption(OptionRef.Default, 1, out _)
                && !meta.MoveOption(Shine, 2, out _),
            "the last option can't move down, the first not up, and the default files don't move");
        Require(meta.MoveOption(GlovesLong, 1, out _) && Names(meta, GlovesId).SequenceEqual(["Short", "Long"]) && DefaultOf(meta, GlovesId) == 0
                && meta.MoveOption(GlovesLong, -1, out _) && DefaultOf(meta, GlovesId) == 1,
            $"a single-select group's default pick follows its option both ways ({DefaultOf(meta, GlovesId)})");
        Require(meta.TryGetFile(Shine, ShineNorm, out _) && meta.SwapsOf(Shine).Any() && meta.Manipulations(Shine).Any(), "a moved option keeps what it holds");

        meta.Save(mod.Path, backupFirst: false);
        var saved = PenumbraModMeta.Load(mod.Path);
        Require(Names(saved, ExtrasId).SequenceEqual(["Shine too", "Shine"]) && Names(saved, GlovesId).SequenceEqual(["Long", "Short"]), "the new order is what is saved");
    }

    private static void AGroupMovesUpAndDown()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        Require(meta.MoveGroup(DwnId, -1, out var moved) && moved.Count == 0 && meta.Groups.Take(2).Select(g => g.Name).SequenceEqual(["dwn variants", "top variants"]),
            "a group moves one place among the groups, and options with ids keep their addresses");
        Require(!meta.MoveGroup(DwnId, -1, out _) && !meta.MoveGroup(PartsId, 1, out _) && !meta.MoveGroup("no-such-group", 1, out _),
            "the first group can't move up, the last not down");
        Require(meta.MoveGroup(PartsId, -1, out _) && meta.Groups[^1].Name == "Layers", "groups of every kind move");
    }

    private static void AGroupSwitchesBetweenSingleAndMulti()
    {
        using var mod = DressMod();
        EditGroups(mod, groups =>
        {
            groups[4]["DefaultSettings"] = 6;   // Extras: Shine too picked, and a bit past its options
            groups[5]["DefaultSettings"] = 5;   // Body: an index past its one option
            groups[6]["DefaultSettings"] = 1;   // Gloves: Short picked
        });
        var meta = PenumbraModMeta.Load(mod.Path);
        var revision = meta.Revision;
        Require(meta.SetGroupType(GlovesId, ModGroupType.Multi) && meta.FindGroupView(GlovesId)?.Type == ModGroupType.Multi
                && (string?)meta.CopyGroup(GlovesId)?["Type"] == "Multi" && DefaultOf(meta, GlovesId) == 2 && meta.Revision > revision,
            $"a single-select group becomes multi-select, its default pick as that option's bit ({DefaultOf(meta, GlovesId)})");
        Require(meta.SetGroupType(GlovesId, ModGroupType.Single) && (string?)meta.CopyGroup(GlovesId)?["Type"] == "Single" && DefaultOf(meta, GlovesId) == 1,
            $"and back, the same option picked ({DefaultOf(meta, GlovesId)})");
        Require(meta.SetGroupType(ExtrasId, ModGroupType.Single) && DefaultOf(meta, ExtrasId) == 1,
            $"a multi-select group becomes single-select, picking its first default pick ({DefaultOf(meta, ExtrasId)})");
        Require(meta.SetGroupType(BodyId, ModGroupType.Multi) && DefaultOf(meta, BodyId) == 1,
            $"a default pick past the options is its last option, as Penumbra reads it ({DefaultOf(meta, BodyId)})");
        Require(meta.SetGroupType(TopId, ModGroupType.Multi) && DefaultOf(meta, TopId) == 1,
            $"a single-select group without a default pick picks its first option, as Penumbra shows it ({DefaultOf(meta, TopId)})");
        Require(meta.SetGroupType(PartsId, ModGroupType.Single) && DefaultOf(meta, PartsId) == null
                && meta.SetGroupType(PartsId, ModGroupType.Multi) && DefaultOf(meta, PartsId) == 1,
            $"a multi-select group without default picks stays so single-select, and back picks its first ({DefaultOf(meta, PartsId)})");
        var empty = PenumbraModMeta.Parse("""{ "FileVersion": 4, "Name": "Top", "Groups": [ { "Id": "g", "Name": "Empty", "Type": "Single", "Options": [] } ] }""");
        Require(empty.SetGroupType("g", ModGroupType.Multi) && empty.CopyGroup("g")?["DefaultSettings"] == null,
            "a group without options gets no default pick");

        revision = meta.Revision;
        Require(!meta.SetGroupType(GlovesId, ModGroupType.Single) && !meta.SetGroupType(ImcId, ModGroupType.Multi)
                && !meta.SetGroupType(CombineId, ModGroupType.Single) && !meta.SetGroupType(GlovesId, ModGroupType.Imc)
                && !meta.SetGroupType("no-such-group", ModGroupType.Multi)
                && meta.Revision == revision && (string?)meta.CopyGroup(ImcId)?["Type"] == "Imc",
            "the type it has already, an IMC or combining group, another type or a missing group change nothing");

        meta.Save(mod.Path, backupFirst: false);
        var saved = PenumbraModMeta.Load(mod.Path);
        Require(saved.FindGroupView(GlovesId)?.Type == ModGroupType.Single && saved.FindGroupView(ExtrasId)?.Type == ModGroupType.Single
                && saved.FindGroupView(BodyId)?.Type == ModGroupType.Multi, "the types are what is saved");

        using var past = DressMod();
        EditGroups(past, groups =>
        {
            groups[4]["DefaultSettings"] = 4;   // Extras: only a bit past its two options
            groups[6]["DefaultSettings"] = 5;   // Gloves: an index past its two options
            groups[0]["Description"] = global::InstantEdit.Services.PenumbraMods.ModOptionGroups.VariantGroupDescriptionPrefix + "top variants -> " + TopMaterial;
        });
        var pastMeta = PenumbraModMeta.Load(past.Path);
        Require(pastMeta.SetGroupType(ExtrasId, ModGroupType.Single) && DefaultOf(pastMeta, ExtrasId) == 0,
            $"a multi-select group whose only pick is past its options picks its first once single-select ({DefaultOf(pastMeta, ExtrasId)})");
        Require(pastMeta.SetGroupType(GlovesId, ModGroupType.Multi) && DefaultOf(pastMeta, GlovesId) == 2,
            $"a single-select index past the options becomes its last option's bit ({DefaultOf(pastMeta, GlovesId)})");
        Require(!pastMeta.SetGroupType(TopId, ModGroupType.Multi) && pastMeta.FindGroupView(TopId)?.Type == ModGroupType.Single
                && pastMeta.WhyNotMulti(pastMeta.FindGroupView(TopId)!) == "Its options are variants of one file.",
            "a group the plugin keeps as variants of one file can't become multi-select, and says why");

        using var big = DressMod();
        EditGroups(big, groups =>
        {
            var body = (JArray)groups[5]["Options"]!;
            for (int i = body.Count; i < 33; i++)
                body.Add(new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = $"Fit {i}" });
        });
        var full = PenumbraModMeta.Load(big.Path);
        Require(!full.SetGroupType(BodyId, ModGroupType.Multi) && full.FindGroupView(BodyId)?.Type == ModGroupType.Single
                && full.WhyNotMulti(full.FindGroupView(BodyId)!) is { } why && why.Contains("33", StringComparison.Ordinal)
                && full.WhyNotMulti(full.FindGroupView(GlovesId)!) == null,
            "a single-select group of 33 options can't become multi-select, and says why");
    }

    private static void ReorderedPositionsTradeTheirSetUps()
    {
        using var mod = DressMod();
        StripIds(mod);
        var meta = PenumbraModMeta.Load(mod.Path);
        OptionRef shine = new("#4", "#0"), shineToo = new("#4", "#1");
        const string Eqp = "Eqp|SetId=101|Slot=Hands";
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = shine.Serialize(), GamePath = ShineNorm });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = shineToo.Serialize(), GamePath = ShineNorm, RelPath = @"Extras\mine.tex" });
        sidecar.AdoptedCopies.Add(new AdoptedCopy { Option = shine.Serialize(), GamePath = ShineNorm, RelPath = @"Extras\copy.tex" });
        sidecar.Manipulations.Add(new ManipulationEdit { Option = shineToo.Serialize(), Identity = Eqp, Json = "{}" });
        sidecar.Ledger.Manipulations.Add(new LedgerManipulation { Option = shine.Serialize(), Identity = Eqp, Written = "{}" });
        sidecar.AddedItems.Add(new AddedItem { Key = 4242, Name = "Ring Mod", Option = shineToo.Serialize(), Models = [ShineSwap] });

        Require(meta.MoveOption(shine, 1, out var moved) && moved.Count == 2 && moved[shine] == shineToo && moved[shineToo] == shine,
            "two options addressed by position trade addresses");
        Require(OptionMove.Readdress(sidecar, moved)
                && sidecar.Replacements[0].Option == shineToo.Serialize() && sidecar.Ledger.Files[0].Option == shine.Serialize()
                && sidecar.AdoptedCopies[0].Option == shineToo.Serialize() && sidecar.Manipulations[0].Option == shine.Serialize()
                && sidecar.Ledger.Manipulations[0].Option == shineToo.Serialize() && sidecar.AddedItems[0].Option == shine.Serialize(),
            "what is set up for each follows it once, in every list");
        Require(!OptionMove.Readdress(sidecar, new Dictionary<OptionRef, OptionRef>()) && sidecar.Replacements[0].Option == shineToo.Serialize(),
            "a move that changes no address changes no set-up");

        Require(meta.MoveGroup("#4", -1, out var groups) && groups[new OptionRef("#4", "#0")] == new OptionRef("#3", "#0")
                && groups[new OptionRef("#3", "#1")] == new OptionRef("#4", "#1") && meta.FindGroupView("#3")?.Name == "Extras",
            "two groups addressed by position trade the addresses of all their options");
    }

    private static void AnOptionGoesIntoAnotherGroupWhole()
    {
        using var mod = DressMod();
        EditGroups(mod, groups => groups[4]["DefaultSettings"] = 3);   // Extras: both picked
        var meta = PenumbraModMeta.Load(mod.Path);
        var now = meta.MoveOptionInto(Shine, GlovesId, out var moved);
        Require(now == new OptionRef(GlovesId, ShineId) && moved[Shine] == now && Names(meta, GlovesId).SequenceEqual(["Long", "Short", "Shine"])
                && Names(meta, ExtrasId).SequenceEqual(["Shine too"]) && DefaultOf(meta, ExtrasId) == 1,
            $"an option moved into another group keeps its id, goes last there, and its old group's default picks close up ({now}, {DefaultOf(meta, ExtrasId)})");
        Require(meta.TryGetFile(now!.Value, ShineNorm, out _) && meta.SwapsOf(now.Value).Any() && meta.Manipulations(now.Value).Any(),
            "it takes its files, swaps and metadata along");
        Require(meta.MoveOptionInto(ShineToo, ExtrasId, out _) == null && meta.MoveOptionInto(ShineToo, ImcId, out _) == null
                && meta.MoveOptionInto(ShineToo, CombineId, out _) == null && meta.MoveOptionInto(OptionRef.Default, GlovesId, out _) == null
                && Names(meta, ExtrasId).SequenceEqual(["Shine too"]),
            "its own group, a group of another kind and the default files take nothing");

        using var bare = DressMod();
        StripIds(bare);
        var byPosition = PenumbraModMeta.Load(bare.Path);
        var went = byPosition.MoveOptionInto(new OptionRef("#4", "#0"), "#6", out var shifted);
        Require(went == new OptionRef("#6", "#2") && shifted[new OptionRef("#4", "#0")] == new OptionRef("#6", "#2")
                && shifted[new OptionRef("#4", "#1")] == new OptionRef("#4", "#0") && byPosition.CopyGroup("#6")?["Options"]?[2]?["Id"] == null,
            $"by position, the option is addressed last in its new group, without an id, and the ones after it move up ({went})");
    }

    private static void WhatAGroupCantBeDroppedOn()
    {
        using var mod = DressMod();
        EditGroups(mod, groups =>
        {
            groups[6]["Options"]![1]!["Name"] = "long";   // Gloves: Long, long
            var extras = (JArray)groups[4]["Options"]!;
            for (int i = extras.Count; i < 32; i++)
                extras.Add(new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = $"Extra {i}" });
        });
        var meta = PenumbraModMeta.Load(mod.Path);
        Require(GroupMerge.WhyNot(meta, DwnId, new MoveDrop(TopLess, null)) != null && GroupMerge.WhyNot(meta, DwnId, new MoveDrop(null, DwnId)) != null
                && GroupMerge.WhyNot(meta, DwnId, new MoveDrop(null, "no-such-group")) != null,
            "a group goes onto another group still in the mod, not onto an option or itself");
        Require(GroupMerge.WhyNot(meta, DwnId, new MoveDrop(null, ImcId)) == OptionMove.CantTake && GroupMerge.WhyNot(meta, CombineId, new MoveDrop(null, TopId)) == OptionMove.CantTake
                && GroupMerge.WhyNot(meta, DwnId, new MoveDrop(null, PartsId)) == OptionMove.CantTake,
            "groups of other kinds and attribute groups neither merge nor take a merge");
        Require(GroupMerge.WhyNot(meta, GlovesId, new MoveDrop(null, BodyId)) is { } twice && twice.Contains("long", StringComparison.OrdinalIgnoreCase)
                && ErrorOf(() => PlanMerge(meta, mod, GlovesId, BodyId)) == twice,
            "a group with two options of one name is refused: both would join one option");
        Require(GroupMerge.WhyNot(meta, BodyId, new MoveDrop(null, ExtrasId)) is { } full && full.Contains("32", StringComparison.Ordinal),
            "a full multi-select group takes no option that would come along");
        Require(GroupMerge.WhyNot(meta, DwnId, new MoveDrop(null, TopId)) == null && GroupMerge.WhyNot(meta, ExtrasId, new MoveDrop(null, BodyId)) == null,
            "two plain groups can merge, whatever their kinds");
    }

    private static void SameNamedOptionsJoinAndTheGroupGoes()
    {
        using var mod = DressMod();
        var before = PenumbraModMeta.Load(mod.Path);
        before.TryGetFile(DwnLess, DwnMaterial, out var old);
        var (plan, result, meta) = Merge(mod, DwnId, TopId);
        Require(plan.Steps.Count == 2 && plan.Steps.All(s => s.Join != null) && plan.Clashes.Count == 0 && !plan.Blocked,
            $"each option of the group joins the target's option of its name ({string.Join(", ", plan.Steps.Select(s => s.Name))})");
        Require(result.Into == TopId && meta.FindGroupView(DwnId) == null && Names(meta, TopId).SequenceEqual(["Original", "Less Glossy"])
                && meta.TryGetFile(TopLess, TopMaterial, out _) && meta.TryGetFile(TopLess, DwnMaterial, out var rel)
                && rel.StartsWith(@"top variants\Less Glossy\", StringComparison.Ordinal) && mod.Exists(rel),
            "the joined option sets both materials, its file sits with the target's, and the emptied group goes");
        Require(plan.LeftBehind.Count == 1 && PathNormalizer.SameRel(plan.LeftBehind[0], old) && mod.Exists(old)
                && GroupMerge.Follow(DwnLess, result) == TopLess && GroupMerge.Follow(Shine, result) == Shine,
            "the file it came from is listed as left behind, and the option is found where it joined");
        var saved = PenumbraModMeta.Load(mod.Path);
        Require(saved.FindGroupView(DwnId) == null && saved.Groups.Count == before.Groups.Count - 1 && saved.TryGetFile(TopLess, DwnMaterial, out _),
            "saved, the mod has one group fewer");
    }

    private static void OptionsWithoutAMatchComeAlong()
    {
        using var mod = DressMod();
        EditGroups(mod, groups => groups[6]["DefaultSettings"] = 1);   // Gloves: Short picked
        var (plan, result, meta) = Merge(mod, GlovesId, ExtrasId);
        OptionRef longNow = new(ExtrasId, LongId), shortNow = new(ExtrasId, ShortId);
        Require(plan.Steps.Count == 2 && plan.Steps.All(s => s.Join == null) && plan.LeftBehind.Count == 0,
            "options the target group has no name for come along, and no file is copied");
        Require(Names(meta, ExtrasId).SequenceEqual(["Shine", "Shine too", "Long", "Short"]) && meta.FindGroupView(GlovesId) == null && result.Into == ExtrasId,
            $"they become options of the target group in their order, and the emptied group goes ({string.Join(", ", Names(meta, ExtrasId))})");
        Require(meta.TryGetFile(longNow, ShineSwap, out var rel) && rel.StartsWith(@"Gloves\Long\", StringComparison.Ordinal) && mod.Exists(rel)
                && GroupMerge.Follow(GlovesLong, result) == longNow && GroupMerge.Follow(new OptionRef(GlovesId, ShortId), result) == shortNow,
            "each keeps its id and its files where they are, and is found at its new address");
    }

    private static void AMergeTakesItsSetUpsAlong()
    {
        using var mod = DressMod();
        var plainId = DwnId[..^1] + "1";
        EditGroups(mod, groups => groups[1]["Options"]![0]!["Name"] = "Plain");   // dwn variants: Plain, Less Glossy
        OptionRef plain = new(DwnId, plainId);
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = DwnLess.Serialize(), GamePath = DwnMaterial });
        sidecar.AddedItems.Add(new AddedItem { Key = 4242, Name = "Ring Mod", Option = plain.Serialize(), Models = [FitModel] });
        sidecar.Replacements.Add(new ResourceReplacement { Option = Shine.Serialize(), GamePath = ShineNorm });

        var (plan, result, meta) = Merge(mod, DwnId, TopId);
        Require(plan.Steps.Select(s => (s.Name, s.Join != null)).SequenceEqual([("Plain", false), ("Less Glossy", true)])
                && Names(meta, TopId).SequenceEqual(["Original", "Less Glossy", "Plain"]),
            $"an empty option without a match comes along, the other joins ({string.Join(", ", Names(meta, TopId))})");
        Require(GroupMerge.Retarget(sidecar, mod.Path, result)
                && sidecar.Replacements[0].Option == TopLess.Serialize() && sidecar.AddedItems[0].Option == new OptionRef(TopId, plainId).Serialize()
                && sidecar.Replacements[1].Option == Shine.Serialize(),
            $"a set-up of a joined option goes to the option it joined, an item of one that came along follows it, others stay ({sidecar.Replacements[0].Option}, {sidecar.AddedItems[0].Option})");
        Require(!GroupMerge.Retarget(new StudioProject(), mod.Path, result), "a sidecar with nothing for the merge doesn't change");
    }

    private static void AMergeByPositionFollowsTheGroupsThatMoveUp()
    {
        // The group before the target goes: the target and everything after it move up.
        using var mod = DressMod();
        StripIds(mod);
        OptionRef topLess = new("#0", "#1"), dwnLess = new("#1", "#1"), shine = new("#4", "#0"), gloves = new("#6", "#0");
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = topLess.Serialize(), GamePath = TopMaterial });
        sidecar.Replacements.Add(new ResourceReplacement { Option = dwnLess.Serialize(), GamePath = DwnMaterial });
        sidecar.Replacements.Add(new ResourceReplacement { Option = shine.Serialize(), GamePath = ShineNorm });
        sidecar.AddedItems.Add(new AddedItem { Key = 4242, Name = "Ring Mod", Option = gloves.Serialize(), Models = [ShineSwap] });

        var (_, result, meta) = Merge(mod, "#0", "#1");
        Require(result.Into == "#0" && meta.FindGroupView("#0")?.Name == "dwn variants" && meta.FindGroupView("#3")?.Name == "Extras"
                && meta.TryGetFile(new OptionRef("#0", "#1"), TopMaterial, out _) && meta.TryGetFile(new OptionRef("#0", "#1"), DwnMaterial, out _),
            $"merged into the group after it, the target is found one place up with both files ({result.Into})");
        Require(GroupMerge.Retarget(sidecar, mod.Path, result)
                && sidecar.Replacements.Select(r => r.Option).SequenceEqual(["#0/#1", "#0/#1", "#3/#0"]) && sidecar.AddedItems[0].Option == "#5/#0",
            $"set-ups follow by position: the joined, the target's own and those of the groups after ({string.Join(", ", sidecar.Replacements.Select(r => r.Option))}, {sidecar.AddedItems[0].Option})");
        Require(GroupMerge.Follow(topLess, result) == new OptionRef("#0", "#1") && GroupMerge.Follow(shine, result) == new OptionRef("#3", "#0"),
            "and an option is found where the merge left it");

        // Options that come along by position, into a group before theirs.
        using var along = DressMod();
        StripIds(along);
        var (alongPlan, alongResult, alongMeta) = Merge(along, "#6", "#5");
        Require(alongPlan.Steps.All(s => s.Join == null) && alongResult.Into == "#5" && Names(alongMeta, "#5").SequenceEqual(["Fitted", "Long", "Short"])
                && GroupMerge.Follow(new OptionRef("#6", "#1"), alongResult) == new OptionRef("#5", "#2") && alongMeta.FindGroupView("#6")?.Name == "Toggles",
            $"by position, options that come along are addressed after the target's own ({string.Join(", ", Names(alongMeta, "#5"))})");
    }

    private static void AMergeWhoseGroupsChangedMeanwhileIsRefused()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = PlanMerge(meta, mod, DwnId, TopId);
        const string Changed = "The mod changed meanwhile. Nothing was merged.";

        var gained = meta.Clone();
        gained.SetFile(TopOriginal, ShoMaterial, @"top variants\Original\mine.mtrl");
        var lost = meta.Clone();
        lost.RemoveGroup(DwnId, out _);
        Require(ErrorOf(() => GroupMerge.Apply(gained, plan, replaceClashes: false)) == Changed && gained.FindGroupView(DwnId) != null
                && !gained.TryGetFile(TopLess, DwnMaterial, out _),
            "a merge whose target changed since the plan is refused, with nothing merged");
        Require(ErrorOf(() => GroupMerge.Apply(lost, plan, replaceClashes: false)) == Changed, "so is one whose group went");

        // By position, an address names whatever sits there now.
        using var bare = DressMod();
        StripIds(bare);
        var byPosition = PenumbraModMeta.Load(bare.Path);
        var positional = PlanMerge(byPosition, bare, "#1", "#0");
        byPosition.RemoveGroup("#0", out _);
        Require(ErrorOf(() => GroupMerge.Apply(byPosition, positional, replaceClashes: false)) == Changed && byPosition.FindGroupView("#0")?.Name == "dwn variants",
            "and one whose addresses name other groups since");
    }

    private static void AMergeClashNeedsTheGoAhead()
    {
        using var mod = DressMod();
        mod.File(@"dwn variants\Less Glossy\other_top.mtrl", [42]);
        var meta = PenumbraModMeta.Load(mod.Path);
        meta.SetFile(DwnLess, TopMaterial, @"dwn variants\Less Glossy\other_top.mtrl");
        meta.Save(mod.Path, backupFirst: false);

        var plan = PlanMerge(PenumbraModMeta.Load(mod.Path), mod, DwnId, TopId);
        Require(plan.Clashes.Any(c => PathNormalizer.SameGamePath(c, TopMaterial)) && !plan.Blocked
                && ErrorOf(() => GroupMerge.Apply(PenumbraModMeta.Load(mod.Path), plan, replaceClashes: false)) == "Something is in the way in top variants.",
            "a merge onto something an option there has already needs the go-ahead");
        GroupMerge.Write(mod.Path, plan);
        var fresh = PenumbraModMeta.Load(mod.Path);
        GroupMerge.Apply(fresh, plan, replaceClashes: true);
        Require(fresh.TryGetFile(TopLess, TopMaterial, out var rel) && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod.Path, rel)).SequenceEqual(new byte[] { 42 })
                && fresh.TryGetFile(TopLess, DwnMaterial, out _) && fresh.FindGroupView(DwnId) == null,
            "with it, the merged file takes the place of the target's");

        // A file of the user's own where a join would put one stops the merge.
        using var own = DressMod();
        own.File(@"dwn variants\Less Glossy\other_top.mtrl", [42]);
        var ownMeta = PenumbraModMeta.Load(own.Path);
        ownMeta.SetFile(DwnLess, TopMaterial, @"dwn variants\Less Glossy\other_top.mtrl");
        var blocked = PlanMerge(ownMeta, own, DwnId, TopId, (option, key) => option == TopLess && PathNormalizer.SameGamePath(key, TopMaterial));
        Require(blocked.Blocked && ErrorOf(() => GroupMerge.Apply(ownMeta, blocked, replaceClashes: true)) != null && ownMeta.FindGroupView(DwnId) != null,
            "a file of your own at a path a joined option brings blocks the merge, go-ahead or not");
    }

    private static void AMergeWriteThatFailsLeavesNothing()
    {
        using var mod = DressMod();
        EditGroups(mod, groups =>
        {
            groups[0]["Options"]![0]!["Name"] = "Long";    // top variants: Long, Short
            groups[0]["Options"]![1]!["Name"] = "Short";
        });
        var before = mod.ReadMeta();
        var plan = PlanMerge(PenumbraModMeta.Load(mod.Path), mod, GlovesId, TopId);
        var copies = plan.Steps.SelectMany(s => s.Join!.Entries).Where(e => e.CopiesFile).ToList();
        Directory.CreateDirectory(PathNormalizer.ToDiskPath(mod.Path, copies[^1].ToRel));   // a folder where the last option's file goes
        Require(copies.Count == 2 && ErrorOf(() => GroupMerge.Write(mod.Path, plan)) != null
                && !File.Exists(PathNormalizer.ToDiskPath(mod.Path, copies[0].ToRel)) && mod.ReadMeta() == before,
            "when one option's file can't be written, those of the options before it are deleted again and meta.json is untouched");
    }
}
