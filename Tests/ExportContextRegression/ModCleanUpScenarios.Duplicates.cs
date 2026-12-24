using InstantEdit.Studio;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Files a mod carries twice: found by content, mapped to one copy, the others deleted. Ported from Mod Optimizer's duplicate tests.</summary>
internal static partial class ModCleanUpScenarios
{
    public static void RunDuplicates(string testRoot)
    {
        DuplicateScanSkipsUiAndRemovalRewritesMappings(testRoot);
        DuplicateRemovalStopsIfAFileBecomesUiReferencedAfterTheScan(testRoot);
        ALedgerFileIsAlwaysTheCopyKept(testRoot);
        RestoringAfterRemovalBringsTheCopiesBack(testRoot);
        RestoreAfterAPendingDeleteBringsTheFileBack(testRoot);
        AFailedReloadAfterDeduplicatingStillLeavesABackup(testRoot);
        OneFileUnderTwoSpellingsIsNoDuplicate();
        AHeldFileDoesNotFailTheScan();
        OnlyTickedSetsAreRemoved(testRoot);
        ALowerCaseCombiningGroupIsRewiredBeforeItsCopyGoes(testRoot);
        CleanUpsWhoseRecordCantBeSavedSaySo(testRoot);
    }

    /// <summary>A clean-up that went through while the backup list can't be saved still ends as done, with its history row, and says so.</summary>
    private static void CleanUpsWhoseRecordCantBeSavedSaySo(string testRoot)
    {
        using var twice = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" }, ("files/a.bin", "same"), ("files/b.bin", "same"));
        var (store, config, cache) = Store(testRoot);
        BlockJournal(config);
        var recorded = 0;
        store.Recorded += _ => recorded++;
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(twice.Path), twice.Path, new HashSet<string>(), CancellationToken.None);
        var result = Deduplicate(twice, sets, testRoot, store, cache);
        Require(result is { Changed: 1, Unrecorded: true } && recorded == 1, $"removing duplicates says that its backup couldn't be listed ({result.Changed}, {recorded})");

        using var moved = SimpleMod("old/a.bin", "payload");
        var plan = FileLocations.Plan(PenumbraModMeta.Load(moved.Path), moved.Path, new HashSet<string>());
        var tidied = FileLocations.ApplyAsync(ModProject.Load(moved.Path), plan, store, cache, new FakeReloader(), new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(tidied is { Changed: 1, Unrecorded: true } && recorded == 2, $"moving files says that its backup couldn't be listed ({tidied.Changed}, {recorded})");

        using var fine = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" }, ("files/a.bin", "same"), ("files/b.bin", "same"));
        Require(!Deduplicate(fine, DuplicateFiles.Scan(PenumbraModMeta.Load(fine.Path), fine.Path, new HashSet<string>(), CancellationToken.None), testRoot).Unrecorded,
            "a clean-up whose backup is listed says nothing of it");
    }

    /// <summary>A file another program holds can't be compared: it is left out, and the other copies are still found.</summary>
    private static void AHeldFileDoesNotFailTheScan()
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin", ["chara/c.bin"] = "files/c.bin" },
            ("files/a.bin", "same"), ("files/b.bin", "same"), ("files/c.bin", "same"));
        DuplicateList? list = null;
        using (new FileStream(Path.Combine(mod.Path, "files", "a.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { list = DuplicateFiles.Find(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None); }
            catch (IOException) { }
        }
        Require(list is { Sets.Count: 1, Skipped: 1 } && list.Sets[0].Keeper == "files/b.bin" && list.Sets[0].Others.SequenceEqual(["files/c.bin"]),
            $"a file another program holds is left out of the duplicates and counted, instead of failing the scan ({list?.Sets.Count}, {list?.Skipped})");
    }

    private static void OnlyTickedSetsAreRemoved(string testRoot)
    {
        using var mod = DuplicateMod(new JObject
        {
            ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin", ["chara/c.bin"] = "files/c.bin", ["chara/d.bin"] = "files/d.bin", ["chara/e.bin"] = "files/e.bin",
        }, ("files/a.bin", "same"), ("files/b.bin", "same"), ("files/c.bin", "others"), ("files/d.bin", "others"), ("files/e.bin", "others"));
        var list = DuplicateFiles.Find(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        var three = list.Sets.Single(s => s.Others.Count == 2);
        Require(list is { Sets.Count: 2, Ticked.Count: 2, Copies: 3, BytesFreed: 4 + 2 * 6, Skipped: 0 }, $"every set starts ticked ({list.Copies}, {list.BytesFreed})");
        list.Tick(three, false);
        Require(!list.IsTicked(three) && list is { Ticked.Count: 1, Copies: 1, BytesFreed: 4 }, "an unticked set no longer counts");
        var result = Deduplicate(mod, list.Ticked, testRoot);
        Require(result.Changed == 1 && !mod.Exists("files/b.bin") && mod.Exists("files/d.bin") && mod.Exists("files/e.bin"), "and keeps its copies");
        list.Tick(three, true);
        Require(list is { Ticked.Count: 2, Copies: 3 }, "ticked again, it counts again");
    }
    private static void OneFileUnderTwoSpellingsIsNoDuplicate()
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/./a.bin" }, ("files/a.bin", "same"));
        Require(DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None).Count == 0,
            "one file reached by two spellings is not two copies, so it is never offered for deletion");
    }

    private static void ALowerCaseCombiningGroupIsRewiredBeforeItsCopyGoes(string testRoot)
    {
        using var mod = new TestModFolder();
        mod.File("files/a.bin", System.Text.Encoding.UTF8.GetBytes("same"));
        mod.File("files/b.bin", System.Text.Encoding.UTF8.GetBytes("same"));
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Duplicates",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { ["chara/a.bin"] = "files/a.bin" } },
            ["Groups"] = new JArray(new JObject
            {
                ["Name"] = "Both", ["Type"] = "combining", ["Options"] = new JArray(new JObject { ["Name"] = "x" }),
                ["Containers"] = new JArray(new JObject { ["Files"] = new JObject() },
                    new JObject { ["Files"] = new JObject { ["chara/b.bin"] = "files/b.bin" } }),
            }),
        }.ToString());

        var result = Deduplicate(mod, DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None), testRoot);
        var mappings = CheckModel.Build(PenumbraModMeta.Load(mod.Path), mod.Path).Mappings;
        Require(result.Changed == 1 && mappings.Count == 2 && mappings.All(m => mod.Exists(m.RelPath)),
            "a container of a group typed in lower case is pointed at the kept copy, so no mapping is left pointing at a deleted file");
    }

    private static TestModFolder DuplicateMod(JObject files, params (string Rel, string Text)[] contents)
    {
        var mod = new TestModFolder();
        foreach (var (rel, text) in contents)
            mod.File(rel, System.Text.Encoding.UTF8.GetBytes(text));
        mod.Meta(new JObject { ["FileVersion"] = 4, ["Name"] = "Duplicates", ["DefaultData"] = new JObject { ["Files"] = files } }.ToString());
        return mod;
    }

    private static CleanUpResult Deduplicate(TestModFolder mod, IReadOnlyList<DuplicateSet> sets, string testRoot,
        InstantEdit.Studio.Services.Backups.ModBackupStore? store = null, string? cache = null)
    {
        if (store is null)
            (store, cache) = TextureBackups(testRoot);
        return DuplicateFiles.ApplyAsync(ModProject.Load(mod.Path), sets, store, cache!, new FakeReloader(), new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    private static void DuplicateScanSkipsUiAndRemovalRewritesMappings(string testRoot)
    {
        using var mod = DuplicateMod(new JObject
        {
            ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = @"files\bb.bin", ["ui/a.tex"] = "files/ui-a.bin", ["ui/b.tex"] = "files/ui-b.bin",
        }, ("files/a.bin", "same"), ("files/bb.bin", "same"), ("files/ui-a.bin", "ui-same"), ("files/ui-b.bin", "ui-same"));

        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        var set = sets.Single();
        Require(set.Keeper == "files/a.bin" && set.Others.SequenceEqual(["files/bb.bin"]) && set.BytesFreed == 4,
            "two equal files are one set, the shorter path kept; files a ui/ path uses are left out");

        var result = Deduplicate(mod, sets, testRoot);
        var files = (JObject)JObject.Parse(mod.ReadMeta())["DefaultData"]!["Files"]!;
        Require(result.Changed == 1 && !mod.Exists("files/bb.bin") && files["chara/b.bin"]!.Value<string>() == @"files\a.bin",
            "the duplicate's mapping points at the kept copy, in the mapping's own path style, and the duplicate is deleted");
    }

    private static void DuplicateRemovalStopsIfAFileBecomesUiReferencedAfterTheScan(string testRoot)
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" }, ("files/a.bin", "same"), ("files/b.bin", "same"));
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        var changed = JObject.Parse(mod.ReadMeta());
        ((JObject)changed["DefaultData"]!["Files"]!)["ui/new.tex"] = "files/b.bin";
        mod.Meta(changed.ToString());

        var result = Deduplicate(mod, sets, testRoot);
        Require(result.Changed == 0 && result.Problems.Count == 1 && mod.Exists("files/a.bin") && mod.Exists("files/b.bin"),
            "duplicates that changed since the scan are left alone");
    }

    private static void ALedgerFileIsAlwaysTheCopyKept(string testRoot)
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "a.bin", ["chara/b.bin"] = "instant_edit/longer/b.bin" },
            ("a.bin", "same"), ("instant_edit/longer/b.bin", "same"));
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string> { "instant_edit/longer/b.bin" }, CancellationToken.None);
        Require(sets.Count == 0, "a file Instant Edit wrote is never the copy kept for someone else's mapping, nor deleted");
    }

    private static void RestoringAfterRemovalBringsTheCopiesBack(string testRoot)
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" }, ("files/a.bin", "same"), ("files/b.bin", "same"));
        var before = mod.ReadMeta();
        var (store, cache) = TextureBackups(testRoot);
        Deduplicate(mod, DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None), testRoot, store, cache);

        var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && mod.ReadMeta() == before && mod.Exists("files/b.bin"),
            "restoring brings the removed copy and the old mapping back");
    }

    private static void RestoreAfterAPendingDeleteBringsTheFileBack(string testRoot)
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" }, ("files/a.bin", "same"), ("files/b.bin", "same"));
        var before = mod.ReadMeta();
        var settings = new StudioSettings();
        var (store, cache) = TextureBackups(testRoot);
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        CleanUpResult result;
        using (new FileStream(Path.Combine(mod.Path, "files", "b.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = DuplicateFiles.ApplyAsync(ModProject.Load(mod.Path), sets, store, cache, new FakeReloader(), settings, CancellationToken.None).GetAwaiter().GetResult();
        Require(result.Pending == 1, "the held copy waits");
        PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None).GetAwaiter().GetResult();
        Require(!mod.Exists("files/b.bin"), "and goes once it is free");

        var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && mod.Exists("files/b.bin") && mod.ReadMeta() == before,
            "restoring brings back the copy pending clean-up deleted, with its mapping");
    }

    private static void AFailedReloadAfterDeduplicatingStillLeavesABackup(string testRoot)
    {
        using var mod = DuplicateMod(new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" }, ("files/a.bin", "same"), ("files/b.bin", "same"));
        var (store, cache) = TextureBackups(testRoot);
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        try
        {
            DuplicateFiles.ApplyAsync(ModProject.Load(mod.Path), sets, store, cache, new FakeReloader { Throws = new InvalidOperationException("gone") },
                new StudioSettings(), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException) { }
        Require(store.For(mod.Path).Count == 1, "deduplicated mappings whose reload failed are still in the backups");
    }
}
