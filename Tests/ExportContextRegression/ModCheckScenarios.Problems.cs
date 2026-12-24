using InstantEdit.Studio;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Library;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>What the Problems list says and offers: files the check can't read, fixes that exclude or need each other, and broken copies per option.</summary>
internal static partial class ModCheckScenarios
{
    private static void RunProblems(string testRoot)
    {
        ADamagedOptionFileIsAnErrorAndDeletesNothing(testRoot);
        ALockedOptionFileSaysSo();
        LegacyFindingsNameTheirSplitFile();
        LegacyReportsGoStaleWithTheirSplitFiles();
        AnUnreadableOptionFileSurvivesASave();
        ARepairedOptionFileNobodyMergedStillCounts();
        TickingAnAlternativeUnticksTheOther();
        AFixWaitsForTheOneItNeeds();
        RecommendedBringsTheChecksTicksBack();
        TheSummaryCountsWhatApplyChanges();
        ReleasedFilesCountOnlyWhenAskedFor(testRoot);
        TheListGroupsAndHides();
        AGroupsTickLeavesOutWaitingFixes();
        TheReportCopiesAsText();
        AMissingCollectionIsNamed();
        DisabledEverywhereNeedsEveryCollectionRead();
        IdenticalCopiesAreNamed();
        InvalidMaterialNamesAreErrors();
        EveryOptionsBrokenCopyIsListed();
    }

    // ── Option files that can't be read ──────────────────────────────────────

    private const string ColourFile = "group_001_colour.json";

    /// <summary>A mod in the old split layout whose only group file holds <paramref name="group"/>, with the texture it uses on disk.</summary>
    private static TestModFolder SplitMod(string group)
        => new TestModFolder()
            .Meta("{\"FileVersion\": 3, \"Name\": \"Split Mod\"}")
            .File("default_mod.json", "{\"Files\": {}}"u8.ToArray())
            .File(ColourFile, System.Text.Encoding.UTF8.GetBytes(group))
            .File("files/red.tex", ModCheckFixtures.Tex());

    private const string ColourGroup =
        "{\"Name\": \"Colour\", \"Type\": \"Single\", \"Options\": [{\"Name\": \"Red\", \"Files\": {\"chara/equipment/e0005/texture/red.tex\": \"files/red.tex\"}}]}";

    private static void ADamagedOptionFileIsAnErrorAndDeletesNothing(string testRoot)
    {
        using var mod = SplitMod(ColourGroup[..^3]);
        var report = Check(mod);

        Require(report.Findings.Count(f => f.Code == "S001" && f.Severity == Severity.Error && f.Detail.Contains(ColourFile, StringComparison.Ordinal)
                    && f.Detail.Contains("valid JSON", StringComparison.Ordinal)) == 1,
            "an option group file that is damaged is an error naming the file");
        Require(!report.Repairs.Any(r => r.Deletions.Count > 0), "while one is, no file is offered for deletion: the group may use it");

        var stray = new InstantEdit.Studio.Models.Resources.UnusedFile("files/red.tex", new FileInfo(Path.Combine(mod.Path, "files", "red.tex")).Length,
            File.GetLastWriteTimeUtc(Path.Combine(mod.Path, "files", "red.tex")));
        var single = ModCheck.UnusedFileReport(mod.Path, stray);
        var selection = new RepairSelection(single);
        selection.Set(single.Repairs[0].Id, true);
        var project = ModProject.Load(mod.Path);
        var (store, cache) = NewBackups(testRoot);
        var result = RepairApplier.ApplyAsync(project, single, selection, store, cache, new FakeReloader(), new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(!result.Ok && result.Message.Contains(ColourFile, StringComparison.Ordinal) && mod.Exists("files/red.tex") && mod.Exists(ColourFile),
            $"and no fix is applied, with the file named ({result.Message})");
    }

    private static void ALockedOptionFileSaysSo()
    {
        using var mod = SplitMod(ColourGroup);
        ModCheckReport report;
        using (new FileStream(Path.Combine(mod.Path, ColourFile), FileMode.Open, FileAccess.Read, FileShare.None))
            report = Check(mod);
        Require(report.Findings.Count(f => f.Code == "S001" && f.Detail.Contains(ColourFile, StringComparison.Ordinal)
                    && f.Detail.Contains("could not be opened", StringComparison.Ordinal) && !f.Detail.Contains(mod.Path, StringComparison.OrdinalIgnoreCase)) == 1,
            "a group file another program holds is told apart from a damaged one, without its full path");
        Require(!report.Repairs.Any(r => r.Deletions.Count > 0), "and nothing is offered for deletion either");
        Require(!Check(mod).Findings.Any(f => f.Code is "S001" or "L005"), "once it can be read again its texture is in use");
    }

    private static void LegacyFindingsNameTheirSplitFile()
    {
        using var mod = SplitMod("{\"Name\": \"Colour\", \"Type\": \"Single\", \"Options\": [{\"Name\": \"Red\", \"Files\": {\"chara/a.tex\": 5}}]}");
        mod.File("default_mod.json", "{\"Files\": {\"chara/b.tex\": 6}}"u8.ToArray());
        var details = Check(mod).Findings.Where(f => f.Code == "S002").Select(f => f.Detail).ToArray();
        Require(details.Length == 2 && details.Count(d => d.Contains($"({ColourFile}, Options[0].Files", StringComparison.Ordinal)) == 1
                && details.Count(d => d.Contains("(default_mod.json, Files", StringComparison.Ordinal)) == 1,
            $"a bad entry of a mod in the old layout names the file it is in ({string.Join(" | ", details)})");
    }

    private static void LegacyReportsGoStaleWithTheirSplitFiles()
    {
        using var mod = SplitMod(ColourGroup);
        var project = ModProject.Load(mod.Path);
        var session = new CheckSession();
        session.Start(CheckInput.From(project, GearGame(), null, 201, null));
        WaitFor(session);
        Require(!session.Stale(project), "a fresh report of a mod in the old layout is not stale");

        mod.File(ColourFile, System.Text.Encoding.UTF8.GetBytes(ColourGroup.Replace("\"Red\"", "\"Crimson\"")));
        Require(session.Stale(project), "it goes stale once a group file changes");
        session.Start(CheckInput.From(project, GearGame(), null, 201, null));
        WaitFor(session);
        Require(!session.Stale(project) && project.Meta.Groups.Single().Options.Single().Name == "Crimson", "and the next check reads the changed file");
    }

    private static void AnUnreadableOptionFileSurvivesASave()
    {
        using var mod = SplitMod(ColourGroup[..^3]);
        var meta = PenumbraModMeta.Load(mod.Path);
        meta.Save(mod.Path, backupFirst: false);
        Require(mod.Exists(ColourFile) && !mod.Exists("default_mod.json"), "saving the merged layout leaves a file it couldn't read under its name");
        var saved = PenumbraModMeta.Load(mod.Path);
        Require(!saved.WasLegacy && saved.UnreadableFiles.Single() is { Name: ColourFile, Damaged: true }, "so the mod still counts as having one");

        var graph = InstantEdit.Studio.Services.Resources.ResourceGraphBuilder.Build(
            InstantEdit.Studio.Services.Resources.GraphInput.ForMod(mod.Path, saved, [], [], null, 1),
            new InstantEdit.Studio.Services.Resources.ModFileFactsCache(), GearGame(), CancellationToken.None);
        Require(graph.Unused.Count == 0, "the node view offers no file for removal either");
    }

    /// <summary>A damaged group file put right after the merged meta.json was saved without it: its options are still missing, so its files still look unused.</summary>
    private static void ARepairedOptionFileNobodyMergedStillCounts()
    {
        using var mod = SplitMod(ColourGroup[..^3]);
        PenumbraModMeta.Load(mod.Path).Save(mod.Path, backupFirst: false);
        mod.File(ColourFile, System.Text.Encoding.UTF8.GetBytes(ColourGroup));

        var meta = PenumbraModMeta.Load(mod.Path);
        Require(meta.UnreadableFiles.Single() is { Name: ColourFile, NotMerged: true, Damaged: false }, "a group file put right after the merge still counts as left out");
        var report = Check(mod);
        Require(report.Findings.Count(f => f.Code == "S001" && f.Severity == Severity.Error && f.Detail.Contains(ColourFile, StringComparison.Ordinal)) == 1
                && !report.Repairs.Any(r => r.Deletions.Count > 0), "it is one error, and its texture isn't offered for deletion");
        Require(RepairApplier.Unreadable(meta)?.Contains(ColourFile, StringComparison.Ordinal) == true, "neither fixes nor clean-ups run while it is there");
        Require(PendingCleanup.ReferencedBy(mod.Path) is null && PendingCleanup.ReferencedBy(mod.Path, known: true) is { }, "and no waiting file counts as unused");

        meta.SetFile(OptionRef.Default, "chara/equipment/e0005/texture/red.tex", "files/red.tex");
        meta.Save(mod.Path, backupFirst: false);
        Require(PenumbraModMeta.Load(mod.Path).UnreadableFiles.Count == 0 && PendingCleanup.ReferencedBy(mod.Path) is { } used && used.Contains("files/red.tex"),
            "once meta.json uses all its files it is only a leftover");
    }

    // ── Ticks ────────────────────────────────────────────────────────────────

    private static Repair Fix(string id, string? group = null, string[]? needs = null, bool preselected = false, RepairEdit[]? edits = null,
        FileDeletion[]? deletions = null, RepairCandidate[]? candidates = null, string? cluster = null)
        => new(id, $"finding {id}", CheckCategory.Leftovers, $"Fix {id}", string.Empty, RepairConfidence.High, preselected, edits ?? [], deletions ?? [], needs ?? [],
            group, candidates, Cluster: cluster);

    /// <summary>A report holding these repairs, each with a note of its own.</summary>
    private static ModCheckReport ReportOf(params Repair[] repairs)
    {
        var findings = repairs.Select(repair =>
        {
            var finding = new CheckFinding(repair.FindingKey, "L002", CheckCategory.Leftovers, Severity.Info, repair.Title, "Detail.", Cluster: repair.Cluster);
            finding.RepairIds.Add(repair.Id);
            return finding;
        }).ToArray();
        return new ModCheckReport("mod", null, DateTime.UtcNow, findings, repairs, [], [], null, null, []);
    }

    private static void TickingAnAlternativeUnticksTheOther()
    {
        var selection = new RepairSelection(ReportOf(Fix("rekey", "pair"), Fix("remove", "pair"), Fix("other")));
        selection.Set("other", true);
        selection.Set("rekey", true);
        selection.Set("remove", true);
        Require(!selection.IsTicked("rekey") && selection.Effective().Select(r => r.Id).SequenceEqual(["remove", "other"]),
            "of two alternatives the one ticked last is applied, and other ticks stay");
        selection.Set("remove", false);
        Require(!selection.IsTicked("rekey") && !selection.IsTicked("remove"), "unticking it leaves neither");
    }

    private static void AFixWaitsForTheOneItNeeds()
    {
        var last = Fix("last", needs: ["middle"], preselected: true);
        var middle = Fix("middle", needs: ["first"], preselected: true);
        var selection = new RepairSelection(ReportOf(Fix("first", preselected: true), middle, last));
        Require(selection.MissingPrerequisite(last) is null && selection.Count == 3, "with every fix ticked none waits");
        selection.Set("first", false);
        Require(selection.MissingPrerequisite(middle) == "Fix first" && selection.MissingPrerequisite(last) == "Fix first" && selection.Count == 0,
            "unticking the first names it at every fix that waits for it, also indirectly");
        selection.Set("first", true);
        Require(selection.Count == 3, "their own ticks were kept");
    }

    private static void RecommendedBringsTheChecksTicksBack()
    {
        var choice = Fix("choice", preselected: true, candidates: [new("A", RepairConfidence.High, "", []), new("B", RepairConfidence.Low, "", [])]);
        var selection = new RepairSelection(ReportOf(choice, Fix("opt-in")));
        selection.Set("opt-in", true);
        selection.Set("choice", false);
        selection.Choose("choice", "B");
        var before = selection.Revision;
        selection.Reset();
        Require(selection.Effective().Single().Id == "choice" && selection.Choice("choice") is null && selection.Revision > before,
            "Recommended ticks what the check ticked and picks its first candidate again");
    }

    private static void TheSummaryCountsWhatApplyChanges()
    {
        var option = OptionRef.Default;
        var seen = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var add = new AddFileEdit(option, "chara/a.tex", "files/a.tex");
        var report = ReportOf(
            Fix("add", edits: [add]),
            Fix("same", edits: [add]),
            Fix("pick", candidates: [new("One", RepairConfidence.High, "", [new AddFileEdit(option, "chara/b.tex", "files/b.tex")]),
                new("Two", RepairConfidence.Low, "", [new RetargetFileEdit(option, "chara/c.tex", "files/old.tex", "files/c.tex"), new RekeyFileEdit(option, "x/d.tex", "chara/d.tex")])]),
            Fix("delete", deletions: [new("files/a.tex", 100, seen), new("files/stray.tex", 2048, seen)]),
            Fix("meta", edits: [new RemoveManipulationEdit(option, "id", "{}", "EQDP")]));
        var selection = new RepairSelection(report);
        Require(selection.Summary.Text.Length == 0, "with nothing ticked there is nothing to say");
        selection.SetMany(report.Repairs.Select(repair => repair.Id), true);
        Require(selection.Summary is { Added: 2, Removed: 0, Changed: 0, Metadata: 1, Files: 1, Bytes: 2048 },
            "an edit two fixes share counts once, and a file another fix points at isn't deleted");
        selection.Choose("pick", "Two");
        Require(selection.Summary is { Added: 1, Changed: 2, Files: 1 }, "choosing the other candidate counts that one's edits");
    }

    private static void ReleasedFilesCountOnlyWhenAskedFor(string testRoot)
    {
        // A texture only an unused redirection points at, and one a used path shares.
        using var mod = GearMod();
        var meta = JObject.Parse(mod.ReadMeta());
        var files = (JObject)meta["DefaultData"]!["Files"]!;
        files["chara/equipment/e0005/texture/dead_a.tex"] = "files/dead.tex";
        files["chara/equipment/e0005/texture/dead_b.tex"] = "files/dead.tex";
        mod.Meta(meta.ToString()).File("files/dead.tex", ModCheckFixtures.Tex());
        var size = new FileInfo(Path.Combine(mod.Path, "files", "dead.tex")).Length;

        var report = Check(mod);
        var removals = report.Repairs.Where(repair => repair.Id.EndsWith("dead_a.tex", StringComparison.Ordinal) || repair.Id.EndsWith("dead_b.tex", StringComparison.Ordinal)).ToArray();
        var selection = new RepairSelection(report);
        selection.SetMany(report.Repairs.Select(repair => repair.Id), false);
        selection.SetMany(removals.Select(repair => repair.Id), true);
        Require(selection.Summary is { Removed: 2, Files: 0, Bytes: 0 }, "a file the fixes leave unused stays, so it isn't counted");
        selection.DeleteReleasedFiles = true;
        Require(selection.Summary is { Removed: 2, Files: 1 } summary && summary.Bytes == size, "with that option on it counts once, with its size");
        selection.Set(removals[0].Id, false);
        Require(selection.Summary is { Removed: 1, Files: 0 }, "it isn't while another redirection still uses it");

        selection.Set(removals[0].Id, true);
        var expected = selection.Summary;
        var (store, cache) = NewBackups(testRoot);
        var result = RepairApplier.ApplyAsync(ModProject.Load(mod.Path), report, selection, store, cache, new FakeReloader(), new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(result.Ok && !mod.Exists("files/dead.tex") && expected.Files == 1, $"applying deletes what the summary said ({result.Message})");
    }

    private static void TheListGroupsAndHides()
    {
        var seen = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var report = ReportOf(Fix("alone"),
            Fix("one", cluster: "Unused files", deletions: [new("files/one.tex", 1000, seen)]),
            Fix("two", cluster: "Unused files", deletions: [new("files/two.tex", 500, seen)]),
            Fix("rekey", "pair", cluster: "Unused files"));
        var selection = new RepairSelection(report);
        selection.Set("one", true);

        var section = ProblemList.Build(report, selection, hideNotes: false).Sections.Single();
        Require(section.Groups.Select(group => group.Name).SequenceEqual([null, "Unused files"]) && section.RepairIds.Count == 4, "findings that stand alone come before the groups");
        Require(section.Groups[1] is { AllTicked: false, Ticked: 1, Bytes: 1000, Rows.Count: 3 } group && group.RepairIds.SequenceEqual(["one", "two"]),
            "a group's tick covers its fixes without those that exclude each other, and says what is ticked");
        selection.SetMany(section.Groups[1].RepairIds, true);
        Require(ProblemList.Build(report, selection, false).Sections.Single().Groups[1] is { AllTicked: true, Ticked: 2, Bytes: 1500 }, "ticking the group ticks them all");

        selection.Set("two", false);
        var hidden = ProblemList.Build(report, selection, hideNotes: true);
        Require(hidden.Sections.Single().Groups.Single().Rows.Single().Fixes.Single().Repair.Id == "one", "hiding notes keeps one whose fix is ticked");
        selection.Set("one", false);
        Require(ProblemList.Build(report, selection, hideNotes: true) is { Sections.Count: 0, Problems: 0 }, "and hides the rest");
    }

    private static void AGroupsTickLeavesOutWaitingFixes()
    {
        var report = ReportOf(Fix("first"), Fix("free", cluster: "Pair"), Fix("waits", needs: ["first"], cluster: "Pair"), Fix("alone", needs: ["first"], cluster: "Waiting"));
        var selection = new RepairSelection(report);
        ProblemGroup Group(string name) => ProblemList.Build(report, selection, hideNotes: false).Sections.Single().Groups.Single(group => group.Name == name);
        selection.Set("free", true);
        Require(Group("Pair") is { AllTicked: true, AllWait: false, Ticked: 1 }, "a group is ticked when every fix that can be applied is");
        selection.Set("alone", true);
        Require(Group("Waiting") is { AllTicked: false, AllWait: true, Ticked: 0 }, "one whose fixes all wait isn't ticked, even with their ticks set");
        Require(ProblemList.Build(report, selection, hideNotes: true).Sections.Single().Groups.Select(group => group.Name).SequenceEqual(["Pair"]),
            "nor is it kept for them when notes are hidden");
        selection.Set("first", true);
        Require(Group("Pair") is { AllTicked: false } && Group("Waiting") is { AllTicked: true, AllWait: false, Ticked: 1 }, "once what they wait for is ticked they count");
    }

    // ── The copied report ────────────────────────────────────────────────────

    private static void TheReportCopiesAsText()
    {
        using (var held = GearMod())
        {
            ModCheckReport locked;
            using (new FileStream(Path.Combine(held.Path, "files", "material.mtrl"), FileMode.Open, FileAccess.Read, FileShare.None))
                locked = Check(held);
            Require(locked.Findings.Any(finding => finding.Detail.Contains(held.Path, StringComparison.OrdinalIgnoreCase))
                    && !locked.ToClipboardText("Ring Mod", false).Contains(held.Path, StringComparison.OrdinalIgnoreCase),
                "a file another program holds is copied without where the mod is on the disk");
        }
        Require(ReportOf(Fix("one")).ToClipboardText("Ring Mod", false).Contains("0 errors, 0 warnings, 1 note" + Environment.NewLine, StringComparison.Ordinal), "one note is one note");

        using var mod = GearMod(material: ModCheckFixtures.Mtrl([GearTexture])[..17]);
        var report = Check(mod, collection: new FakeCollectionView([], enabled: false, enabledAnywhere: false));
        var text = report.ToClipboardText("Ring Mod", stale: true);
        Require(text.Contains("Ring Mod", StringComparison.Ordinal) && text.Contains("Test Collection (mod disabled)", StringComparison.Ordinal)
                && text.Contains("changed since", StringComparison.Ordinal) && report.Findings.All(finding => text.Contains($"{finding.Code}: {finding.Title}", StringComparison.Ordinal)),
            "the copied report names the mod, the collection and every finding, and says it is out of date");
        Require(!text.Contains(mod.Path, StringComparison.OrdinalIgnoreCase), "it leaves out where the mod is on the disk");
    }

    // ── The player's collection ──────────────────────────────────────────────

    private static void AMissingCollectionIsNamed()
    {
        using var mod = GearMod(material: ModCheckFixtures.Mtrl(["chara/equipment/e0005/texture/absent.tex"]));
        var input = CheckInput.ForFolder(mod.Path, GearGame(), null, null);
        string Missing(ModCheckReport report) => report.Findings.First(finding => finding.Code is "C001" or "C002").Detail;

        var unasked = ModCheck.Run(input, null, default);
        Require(unasked.CollectionMissing is null && Missing(unasked).Contains("Use my collection", StringComparison.Ordinal), "without a collection a missing file points to \"Use my collection\"");

        var session = new CheckSession();
        session.Start(input, () => Task.FromResult<ICollectionView?>(null));
        WaitFor(session);
        Require(session.Report is { CollectionMissing: { } why } asked && why.Contains("No character", StringComparison.Ordinal)
                && !Missing(asked).Contains("Use my collection", StringComparison.Ordinal) && asked.ToClipboardText("Ring Mod", false).Contains(why, StringComparison.Ordinal),
            "one that was asked for but isn't there is said to be missing");

        var closed = ModCheck.Run(input with { CollectionWanted = true, PenumbraAvailable = false }, null, default);
        Require(closed.CollectionMissing is { } reason && reason.Contains("Penumbra is not available", StringComparison.Ordinal)
                && !Missing(closed).Contains("Use my collection", StringComparison.Ordinal), "and without Penumbra that is the reason");

        var used = Check(mod, collection: new FakeCollectionView([]));
        Require(used.CollectionMissing is null && !Missing(used).Contains("Use my collection", StringComparison.Ordinal), "with one there is no such hint");
    }

    private static void DisabledEverywhereNeedsEveryCollectionRead()
    {
        Require(CollectionContext.Anywhere([false, true, null]) == true && CollectionContext.Anywhere([false, null]) is null && CollectionContext.Anywhere([false, false]) == false,
            "a mod is off everywhere only when every collection could be read");

        using var mod = GearMod();
        string? Disabled(bool? enabled, bool? anywhere)
            => Check(mod, collection: new FakeCollectionView([], enabled, anywhere)).Findings.SingleOrDefault(finding => finding.Code == "X003")?.Detail;
        Require(Disabled(false, false)!.Contains("any collection", StringComparison.Ordinal) && !Disabled(false, null)!.Contains("any collection", StringComparison.Ordinal)
                && !Disabled(false, true)!.Contains("any collection", StringComparison.Ordinal),
            "a disabled mod says so when no collection has it on, and only then");
        Require(Disabled(null, null) is null, "settings that couldn't be read don't count as disabled");
    }

    private static void IdenticalCopiesAreNamed()
    {
        var root = "copies-" + Guid.NewGuid().ToString("N");
        using var mod = GearModAt($"{root}/Ring Mod");
        using var copy = GearModAt($"{root}/Ring Mod (2)");
        using var other = GearModAt($"{root}/Ring Mod (3)");
        other.File("files/extra.tex", ModCheckFixtures.Tex());
        var library = Path.GetDirectoryName(mod.Path)!;
        try
        {
            var id = Guid.NewGuid();
            InstalledMod In(string folder, string name, Guid own = default) => new(folder, Path.Combine(library, folder), name, "", [], "", default, Id: own);
            InstalledMod[] listed = [In("Ring Mod", "Ring Mod", id), In("Ring Mod (2)", "Gold Ring", id), In("Ring Mod (3)", "ring mod "), In("Hat", "Hat Mod", Guid.NewGuid()), In("Shoes", "Shoes")];
            var alike = CheckInput.SimilarTo(listed, mod.Path);
            Require(alike.Select(m => m.FolderName).SequenceEqual(["Ring Mod", "Ring Mod (2)", "Ring Mod (3)"]) && CheckInput.SimilarTo(listed[1..], mod.Path).Count == 0,
                "only mods with this one's name or id are compared");
            Require(CheckInput.SimilarTo(listed, Path.Combine(library, "Shoes")).Count == 1, "mods without an id don't share one");

            var session = new CheckSession();
            session.Start(CheckInput.ForFolder(mod.Path, GearGame(), null, 201), installed: Task.FromResult<IReadOnlyList<InstalledMod>>(listed));
            WaitFor(session);
            Require(session.Report?.Findings.Any(f => f.Code == "X006") == true, "a check looks among the mods listed");

            var input = CheckInput.ForFolder(mod.Path, GearGame(), null, 201) with { Similar = alike };
            var finding = ModCheck.Run(input, null, default).Findings.Single(f => f.Code == "X006");
            Require(finding.Severity == Severity.Info && finding.Detail.Contains("Ring Mod (2)", StringComparison.Ordinal) && !finding.Detail.Contains("(3)", StringComparison.Ordinal),
                "an identical copy is named, though it was renamed; one with other files isn't");

            var hashes = new FileHashes();
            bool Copied() => ModCheck.Run(input with { Hashes = hashes }, null, default).Findings.Any(f => f.Code == "X006");
            Require(Copied() && hashes.Read > 0, "the first check reads the copies");
            var read = hashes.Read;
            Require(Copied() && hashes.Read == read, "the next one reads none of them again");
            var path = Path.Combine(copy.Path, "files", "base.tex");
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            Require(!Copied() && hashes.Read == read + 1, "but the file that changed, at the same size");
        }
        finally
        {
            try { Directory.Delete(library, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>The healthy gear mod, in a folder of this name.</summary>
    private static TestModFolder GearModAt(string name)
    {
        using var source = GearMod();
        var mod = new TestModFolder(name);
        foreach (var file in Directory.EnumerateFiles(source.Path, "*", SearchOption.AllDirectories))
            mod.File(Path.GetRelativePath(source.Path, file).Replace('\\', '/'), File.ReadAllBytes(file));
        return mod;
    }

    // ── Models and materials ─────────────────────────────────────────────────

    private static void InvalidMaterialNamesAreErrors()
    {
        using var mod = GearMod(model: ModCheckFixtures.Mdl(["/mt_c0201e0005_top_a.mtrl", "/textures/mt_top_b.mtrl"]));
        var report = Check(mod);
        Require(report.Findings.Count(f => f.Code == "C010" && f.Severity == Severity.Error && f.Detail.Contains("textures/mt_top_b", StringComparison.Ordinal)) == 1,
            "a material name that can't become a game path is one error, however many variants use it");
        Require(report.Variants.Single().Rows.All(row => row is { Status: Severity.Error, Summary: "1 material name invalid" }), "its variants are not OK");
    }

    private static void EveryOptionsBrokenCopyIsListed()
    {
        // Options A and B each ship the material and the model; with one file for both there is one finding, with two there are two.
        foreach (var same in new[] { true, false })
        {
            var expected = same ? 1 : 2;
            using (var mod = OptionCopies(ModCheckFixtures.Mtrl(["not/a/game/path.tex"], samplers: [new ModCheckFixtures.Sampler(ModCheckFixtures.SamplerDiffuse, 3)], colorTableSize: 512), same))
            {
                var codes = Check(mod).Findings.Select(f => f.Code).ToArray();
                Require(codes.Count(c => c == "C003") == expected && codes.Count(c => c == "C004") == expected && codes.Count(c => c == "C009") is var old && (old == 0 || old == expected),
                    $"{expected} broken material{(same ? " two options share" : "s of two options")}: each file is listed once ({string.Join(", ", codes)})");
            }
            using (var mod = OptionCopies(ModCheckFixtures.Mtrl([GearTexture])[..17], same))
                Require(Check(mod).Findings.Count(f => f.Code == "F002") == expected, $"{expected} unreadable material file{(same ? string.Empty : "s")} in two options: each is listed once");
            using (var mod = OptionCopies(ModCheckFixtures.Mtrl([GearTexture]), same, ModCheckFixtures.Mdl(["/mt_c0201e0005_top_a.mtrl"])[..17]))
                Require(Check(mod).Findings.Count(f => f.Code == "F002") == expected, $"{expected} unreadable model file{(same ? string.Empty : "s")} in two options: each is listed once");
            using (var mod = OptionCopies(ModCheckFixtures.Mtrl([GearTexture]), same,
                       ModCheckFixtures.Mdl(["/mt_c0201e0005_top_a.mtrl"], [new ModCheckFixtures.Mesh(0, new ModCheckFixtures.Submesh("atr_tv_b")), new ModCheckFixtures.Mesh(4, new ModCheckFixtures.Submesh("atr_tv_b"))])))
            {
                var findings = Check(mod, GearGame(mask: 0x3FD)).Findings;
                Require(findings.Count(f => f.Code == "V003") == expected && findings.Count(f => f.Code == "C008") == expected,
                    $"{expected} broken model file{(same ? string.Empty : "s")} in two options: each is listed once ({string.Join(", ", findings.Select(f => f.Code))})");
            }
        }
    }

    private static TestModFolder OptionCopies(byte[] material, bool same, byte[]? model = null)
    {
        var mod = GearMod(modelIn: "a,b", materialIn: "a,b", material: material, model: model);
        if (same)
            return mod;
        mod.File("files/model b.mdl", model ?? ModCheckFixtures.Mdl(["/mt_c0201e0005_top_a.mtrl"])).File("files/material b.mtrl", material);
        var meta = JObject.Parse(mod.ReadMeta());
        var files = meta["Groups"]![0]!["Options"]![1]!["Files"]!;
        files[GearModel] = "files/model b.mdl";
        files[GearMaterial] = "files/material b.mtrl";
        return mod.Meta(meta.ToString());
    }
}
