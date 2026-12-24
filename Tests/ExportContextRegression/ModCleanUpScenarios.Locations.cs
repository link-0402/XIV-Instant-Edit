using InstantEdit.Studio;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Moving a mod's files to Penumbra-style locations. Ported from Mod Optimizer's normalization tests.</summary>
internal static partial class ModCleanUpScenarios
{
    public static void RunLocations(string testRoot)
    {
        ALockedOldFileBecomesPendingCleanup(testRoot);
        AFailedReloadPutsTheMappingsBack(testRoot);
        GroupFoldersGetStableUniqueSafeNames(testRoot);
        ImagesAndThisPluginsFilesStayWhereTheyAre(testRoot);
        ATargetWithOtherContentStopsTheMove(testRoot);
        PendingCleanupKeepsAFileMetaJsonUsesAgain(testRoot);
        PendingCleanupKeepsAFileThatChanged(testRoot);
        ATopLevelFileIsRemovedAfterItsMove(testRoot);
        AFileUsedAgainSinceThePlanIsKept(testRoot);
        AFailedReloadAfterMovingStillLeavesABackup(testRoot);
        AFailedCopyLeavesNoTempFile(testRoot);
        AFileMappedInAnotherSpellingIsNotUnused(testRoot);
        AFileAnEntryGoesBackToIsNotUnused();
        APlanTellsMovedFilesFromUnusedOnes();
        WaitingFilesAreListedPerMod(testRoot);
    }

    private static void AFileMappedInAnotherSpellingIsNotUnused(string testRoot)
    {
        // Penumbra drops leading slashes and trailing spaces from a stored value; Windows folds "." and "..".
        using var mod = new TestModFolder();
        foreach (var name in new[] { "a", "b", "c", "d", "spare" })
            mod.File($"chara/{name}.bin", System.Text.Encoding.UTF8.GetBytes(name));
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Spellings",
            ["DefaultData"] = new JObject
            {
                ["Files"] = new JObject
                {
                    ["chara/a.bin"] = @"\chara\a.bin",
                    ["chara/b.bin"] = "chara/b.bin ",
                    ["chara/c.bin"] = "./chara/c.bin",
                    ["chara/d.bin"] = "chara/../chara/d.bin",
                },
            },
        }.ToString());
        var plan = FileLocations.Plan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>());
        Require(plan.Moves.Count == 0 && plan.Obsolete.SequenceEqual(new[] { "chara/spare.bin" }),
            $"only the file no value reaches is unused, however the values are spelled ({string.Join(", ", plan.Obsolete)})");
        Require(PendingCleanup.ReferencedBy(mod.Path) is { } used && new[] { "a", "b", "c", "d" }.All(name => used.Contains($"chara/{name}.bin")),
            "the check before a delete counts those files as used too");

        using var slashed = new TestModFolder().File("old/a.bin", "payload"u8.ToArray()).File("old/c.bin", "other"u8.ToArray())
            .File("old/spare.bin", "spare"u8.ToArray());
        slashed.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Slashed",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { ["chara/a.bin"] = @"\old\a.bin", ["chara/c.bin"] = "./old/c.bin" } },
        }.ToString());
        var result = Tidy(slashed, testRoot);
        var files = (JObject)JObject.Parse(slashed.ReadMeta())["DefaultData"]!["Files"]!;
        Require(result.Changed == 2 && slashed.Exists("chara/a.bin") && PathNormalizer.SameRel(files["chara/a.bin"]!.Value<string>()!, "chara/a.bin")
                && slashed.Exists("chara/c.bin") && files["chara/c.bin"]!.Value<string>()!.Replace('\\', '/') == "chara/c.bin"
                && !slashed.Exists("old/spare.bin"),
            $"a file mapped with a leading slash or ./ moves with its mapping instead of being deleted ({result.Changed})");
    }

    private static void AFileAnEntryGoesBackToIsNotUnused()
    {
        using var mod = SimpleMod("chara/a.bin", "payload");
        mod.File("own/original.bin", "original"u8.ToArray()).File("own/spare.bin", "spare"u8.ToArray());
        var project = ModProject.Load(mod.Path);
        project.Sidecar.Ledger.Files.Add(new LedgerFile { GamePath = "chara/a.bin", RelPath = "chara/a.bin", OriginalRelPath = @"own\original.bin" });
        var plan = FileLocations.Plan(project.Meta, mod.Path, FileLocations.LedgerKeys(project));
        Require(plan.Obsolete.SequenceEqual(new[] { "own/spare.bin" }),
            $"the file an entry goes back to once its replacement is removed stays ({string.Join(", ", plan.Obsolete)})");
    }

    /// <summary>A moved file's old copy goes too, but only a file nothing uses is lost: the list names that one.</summary>
    private static void APlanTellsMovedFilesFromUnusedOnes()
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        mod.File("old/spare.bin", "spare"u8.ToArray());
        var plan = FileLocations.Plan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>());
        Require(plan.Obsolete.Count == 2 && plan.Unused.SequenceEqual(["old/spare.bin"]) && plan.Paths.SequenceEqual([("old/a.bin", "chara/a.bin")]),
            $"a plan names the files that move and the unused ones apart ({string.Join(", ", plan.Unused)})");

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var ended = false;
        try { FileLocations.Plan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), token: stopped.Token); }
        catch (OperationCanceledException) { ended = true; }
        Require(ended, "a stopped plan ends");
    }

    private static void WaitingFilesAreListedPerMod(string testRoot)
    {
        using var mod = SimpleMod("chara/a.bin", "payload");
        using var other = SimpleMod("chara/a.bin", "payload");
        mod.File("old/one.bin", "one"u8.ToArray()).File("old/two.bin", "two"u8.ToArray());
        other.File("old/one.bin", "one"u8.ToArray());
        var settings = new StudioSettings();
        PendingCleanup.Add(settings, mod.Path, "old/one.bin", "test");
        PendingCleanup.Add(settings, mod.Path, "old/two.bin", "test");
        PendingCleanup.Add(settings, other.Path, "old/one.bin", "test");
        Require(PendingCleanup.For(settings, mod.Path.ToUpperInvariant()).Select(p => p.RelPath).SequenceEqual(["old/one.bin", "old/two.bin"]), "a mod's waiting files are listed");
        int removed;
        using (new FileStream(Path.Combine(mod.Path, "old", "two.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            removed = PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None, mod.Path).GetAwaiter().GetResult();
        Require(removed == 1 && !mod.Exists("old/one.bin") && PendingCleanup.For(settings, mod.Path).Single().RelPath == "old/two.bin" && other.Exists("old/one.bin"),
            $"trying again removes what is free, and a held file and another mod's keep waiting ({removed})");

        settings.TakeSaveRequest();
        mod.File("old/three.bin", "three"u8.ToArray()).File("old/four.bin", "four"u8.ToArray());
        PendingCleanup.Add(settings, mod.Path, "old/three.bin", "test");
        PendingCleanup.Add(settings, mod.Path, "old/four.bin", "test");
        settings.TakeSaveRequest();
        using var stopped = new CancellationTokenSource();
        var asked = 0;
        var ended = false;
        try
        {
            PendingCleanup.RetryAsync(settings, _ =>
            {
                if (++asked == 2)
                    stopped.Cancel();
                return asked == 2;
            }, stopped.Token, mod.Path).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { ended = true; }
        Require(ended && PendingCleanup.For(settings, mod.Path).Count == 2 && settings.TakeSaveRequest(),
            "one that is stopped part-way still saves which files are gone");
    }

    private static TestModFolder SimpleMod(string relPath, string contents)
    {
        var mod = new TestModFolder().File(relPath, System.Text.Encoding.UTF8.GetBytes(contents));
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Simple",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { ["chara/a.bin"] = relPath } },
        }.ToString());
        return mod;
    }

    private static CleanUpResult Tidy(TestModFolder mod, string testRoot, FakeReloader? reloader = null, StudioSettings? settings = null,
        IReadOnlySet<string>? ledger = null)
    {
        var (store, cache) = TextureBackups(testRoot);
        var plan = FileLocations.Plan(PenumbraModMeta.Load(mod.Path), mod.Path, ledger ?? new HashSet<string>());
        return FileLocations.ApplyAsync(ModProject.Load(mod.Path), plan, store, cache, reloader ?? new FakeReloader(), settings ?? new StudioSettings(),
            CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void ALockedOldFileBecomesPendingCleanup(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        var settings = new StudioSettings();
        var old = Path.Combine(mod.Path, "old", "a.bin");
        using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = Tidy(mod, testRoot, settings: settings);
            var files = (JObject)JObject.Parse(mod.ReadMeta())["DefaultData"]!["Files"]!;
            Require(result.Pending == 1 && settings.PendingCleanup.Count == 1 && File.Exists(old) && mod.Exists("chara/a.bin") &&
                    files["chara/a.bin"]!.Value<string>() == "chara/a.bin",
                "the mapping moves to the game path while the held old file waits for clean-up");
        }

        var cleaned = PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None).GetAwaiter().GetResult();
        Require(cleaned == 1 && settings.PendingCleanup.Count == 0 && !File.Exists(old), "the old file goes once nothing holds it");
    }

    private static void AFailedReloadPutsTheMappingsBack(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        var reloader = new FakeReloader { ReloadSucceeds = false };
        var result = Tidy(mod, testRoot, reloader);
        var files = (JObject)JObject.Parse(mod.ReadMeta())["DefaultData"]!["Files"]!;
        Require(result.Problems.Count == 1 && files["chara/a.bin"]!.Value<string>() == "old/a.bin" && !mod.Exists("chara/a.bin") &&
                mod.Exists("old/a.bin") && reloader.ReloadCalls >= 2,
            "when Penumbra won't take the moved mappings, meta.json and the files go back as they were");
    }

    private static void GroupFoldersGetStableUniqueSafeNames(string testRoot)
    {
        using var mod = new TestModFolder().File("files/a.bin", [1]).File("files/b.bin", [2]);
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Groups",
            ["Groups"] = new JArray(
                new JObject { ["Type"] = "Single", ["Name"] = "Same/Name", ["Options"] = new JArray(new JObject { ["Name"] = "Option", ["Files"] = new JObject { ["chara/a.bin"] = "files/a.bin" } }) },
                new JObject { ["Type"] = "Single", ["Name"] = "Same\\Name", ["Options"] = new JArray(new JObject { ["Name"] = "Option", ["Files"] = new JObject { ["chara/b.bin"] = "files/b.bin" } }) }),
        }.ToString());

        Tidy(mod, testRoot);
        var paths = PenumbraModMeta.Load(mod.Path).AllFiles().Select(f => f.RelPath.Replace('\\', '/')).ToArray();
        Require(paths.Contains("Same_Name/Option/chara/a.bin") && paths.Contains("Same_Name_2/Option/chara/b.bin") &&
                mod.Exists("Same_Name/Option/chara/a.bin") && !mod.Exists("files/a.bin"),
            "option files move under safe, unique group and option folders, and the old ones go");
    }

    private static void ImagesAndThisPluginsFilesStayWhereTheyAre(string testRoot)
    {
        using var mod = new TestModFolder()
            .File("images/cover.png", [1]).File("images/option.png", [2]).File("old/a.tex", [3])
            .File("instant_edit/made.tex", [4]).File("instant_edit/unused.tex", [5]).File("tracked/ledger.tex", [6]);
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Images",
            ["Image"] = "images/cover.png",
            ["DefaultData"] = new JObject
            {
                ["Files"] = new JObject
                {
                    ["chara/a.tex"] = "old/a.tex",
                    ["chara/made.tex"] = @"instant_edit\made.tex",
                    ["chara/ledger.tex"] = "tracked/ledger.tex",
                },
            },
            ["Groups"] = new JArray(new JObject
            {
                ["Type"] = "Multi",
                ["Name"] = "Extras",
                ["Options"] = new JArray(new JObject { ["Name"] = "Glow", ["Image"] = "images/option.png" }),
            }),
        }.ToString());

        Tidy(mod, testRoot, ledger: new HashSet<string> { "tracked/ledger.tex" });
        var files = (JObject)JObject.Parse(mod.ReadMeta())["DefaultData"]!["Files"]!;
        Require(mod.Exists("images/cover.png") && mod.Exists("images/option.png") && mod.Exists("chara/a.tex") && !mod.Exists("old/a.tex"),
            "images stay, while an ordinary file moves to its game path");
        Require(files["chara/made.tex"]!.Value<string>() == @"instant_edit\made.tex" && mod.Exists("instant_edit/unused.tex") &&
                files["chara/ledger.tex"]!.Value<string>() == "tracked/ledger.tex" && mod.Exists("tracked/ledger.tex"),
            "files this plugin wrote and everything under instant_edit stay where they are");
    }

    private static void ATargetWithOtherContentStopsTheMove(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        mod.File("chara/a.bin", System.Text.Encoding.UTF8.GetBytes("something else"));
        var before = mod.ReadMeta();
        var result = Tidy(mod, testRoot);
        Require(result.Changed == 0 && result.Problems.Count == 1 && mod.ReadMeta() == before && mod.Exists("old/a.bin"),
            "a canonical path already holding other content stops the move before anything changes");
    }

    private static void PendingCleanupKeepsAFileMetaJsonUsesAgain(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        var settings = new StudioSettings();
        PendingCleanup.Add(settings, mod.Path, "old/a.bin", "test");
        var cleaned = PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None).GetAwaiter().GetResult();
        Require(cleaned == 0 && mod.Exists("old/a.bin") && settings.PendingCleanup.Count == 0,
            "a pending file meta.json points at again is kept, and dropped from the list");
    }

    private static void PendingCleanupKeepsAFileThatChanged(string testRoot)
    {
        using var mod = SimpleMod("chara/a.bin", "payload");
        mod.File("old/stale.bin", "before"u8.ToArray());
        var settings = new StudioSettings();
        PendingCleanup.Add(settings, mod.Path, "old/stale.bin", "test");
        mod.File("old/stale.bin", "a new file from a reinstall"u8.ToArray());
        PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None).GetAwaiter().GetResult();
        Require(mod.Exists("old/stale.bin") && settings.PendingCleanup.Count == 0, "a pending file that changed since is kept, and dropped from the list");
    }

    private static void ATopLevelFileIsRemovedAfterItsMove(string testRoot)
    {
        using var mod = SimpleMod("a.bin", "payload");
        var result = Tidy(mod, testRoot);
        Require(result.Changed == 1 && mod.Exists("chara/a.bin") && !mod.Exists("a.bin"), "a moved file at the mod's top level is removed too");
    }

    private static void AFileUsedAgainSinceThePlanIsKept(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        mod.File("old/unused.bin", "spare"u8.ToArray());
        var (store, cache) = TextureBackups(testRoot);
        var plan = FileLocations.Plan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>());
        Require(plan.Obsolete.Contains("old/unused.bin"), "the spare file is listed as unused");

        var meta = JObject.Parse(mod.ReadMeta());
        meta["DefaultData"]!["Files"]!["chara/spare.bin"] = "old/unused.bin";
        mod.Meta(meta.ToString());
        var result = FileLocations.ApplyAsync(ModProject.Load(mod.Path), plan, store, cache, new FakeReloader(), new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(result.Changed == 1 && mod.Exists("old/unused.bin") && mod.Exists("chara/a.bin"),
            "a file an option uses again since the list was made is kept");
    }

    private static void AFailedReloadAfterMovingStillLeavesABackup(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        var (store, cache) = TextureBackups(testRoot);
        var plan = FileLocations.Plan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>());
        try
        {
            FileLocations.ApplyAsync(ModProject.Load(mod.Path), plan, store, cache, new FakeReloader { Throws = new InvalidOperationException("gone") },
                new StudioSettings(), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException) { }
        Require(store.For(mod.Path).Count == 1, "moved files whose reload failed are still in the backups");
    }

    private static void AFailedCopyLeavesNoTempFile(string testRoot)
    {
        using var mod = SimpleMod("old/a.bin", "payload");
        Directory.CreateDirectory(Path.Combine(mod.Path, "chara", "a.bin"));
        var result = Tidy(mod, testRoot);
        Require(result.Changed == 0 && result.Problems.Count == 1 && !mod.Exists("chara/a.bin.instant-edit-tmp") && mod.Exists("old/a.bin"),
            "a copy that can't be finished leaves no half-written file");
    }
}
