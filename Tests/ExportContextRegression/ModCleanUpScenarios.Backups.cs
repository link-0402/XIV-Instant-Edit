using InstantEdit.Services.History;
using InstantEdit.Studio;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Backups of the files an operation changes: kept by content, restored only where nothing changed since, forgotten after a week.</summary>
internal static partial class ModCleanUpScenarios
{
    public static void RunBackups(string testRoot)
    {
        ModPathsStayInsideTheMod(testRoot);
        RestorePutsBackOnlyUnchangedFiles(testRoot);
        BackupsExpireAfterAWeek(testRoot);
        AnUnreadableJournalIsSetAside(testRoot);
        SplitLayoutModsRestoreWhole(testRoot);
        SplitLayoutRollbackPutsTheFilesBack(testRoot);
        BackupsFollowAModRenamedInPenumbra(testRoot);
        SameContentsCanBeStoredAtOnce(testRoot);
        RecordedOperationsGoInTheHistory(testRoot);
        RestoreCanOverwriteChangedFiles(testRoot);
        RestoreKeepsNewFilesWhileMetaCantBeRead(testRoot);
        RestoresWaitForAnotherSave(testRoot);
        AChangeWhoseRecordCantBeSavedIsStillTold(testRoot);
        AnUnreadableJournalThatCantBeMovedIsLeftAlone(testRoot);
        ADamagedCopyNeverReplacesAModFile(testRoot);
        RunningOperationsAreNotedInTheCache(testRoot);
        AnOperationCutOffIsListedAtTheNextStart(testRoot);
        ACutOffOperationThatChangedNothingIsDropped(testRoot);
        ARunningOperationIsNeverTakenForACutOffOne(testRoot);
        CutOffOperationsWaitForTheirModFolder(testRoot);
        CutOffOperationsMoveWithTheCache(testRoot);
        TwoCutOffOperationsUndoOneAfterTheOther(testRoot);
        ACutOffOperationLeavesALaterChangeAlone(testRoot);
    }

    private static string[] OpenFiles(string cache) => OpenOperation.Files(cache).ToArray();

    /// <summary>Ends the only operation running in the cache as a crash would: nothing committed, its file left with what it held.</summary>
    private static string CutOff(BackupOperation operation, string cache)
    {
        var path = OpenFiles(cache).Single();
        byte[] noted;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            noted = new byte[stream.Length];
            stream.ReadExactly(noted);
        }
        operation.Dispose();
        File.WriteAllBytes(path, noted);
        return path;
    }

    /// <summary>The store as the next start opens it.</summary>
    private static ModBackupStore Reopened(string config)
    {
        var store = new ModBackupStore(config);
        store.Load();
        return store;
    }

    /// <summary>An operation has a file in the cache from its first kept file until it is committed, disposed or dropped; what an undo keeps for a redo has none.</summary>
    private static void RunningOperationsAreNotedInTheCache(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]).File("x/two.tex", [2]);
        var (store, _, cache) = Store(testRoot);
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache))
        {
            Require(OpenFiles(cache).Length == 0, "an operation that kept nothing yet has no file in the cache");
            operation.Keep("x/one.tex");
            operation.Keep("x/two.tex");
            operation.Forget("x/two.tex");
            operation.Pending("x/one.tex");
            BackupEntry? noted;
            using (var stream = new FileStream(OpenFiles(cache).Single(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                noted = OpenOperation.Read(stream);
            Require(noted is { Label: "Textures", Files: [{ RelPath: "x/one.tex", Pending: true }] } && noted.Id == operation.Entry.Id &&
                    noted.Files[0].ShaBefore == operation.Entry.Files[0].ShaBefore,
                "a running operation's file names what it has kept, without what it forgot");
            operation.Commit();
            Require(OpenFiles(cache).Length == 0, "committing it takes the file away");
        }
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache))
            operation.Keep("x/one.tex");
        Require(OpenFiles(cache).Length == 0, "so does disposing it uncommitted");

        var kept = store.KeepForRedo(store.For(mod.Path).Single(), mod.Path, cache);
        Require(kept is { Entry.Files.Count: 1 } && OpenFiles(cache).Length == 0, "what an undo keeps for a redo isn't noted");

        Drop();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Require(OpenFiles(cache).Length == 0, "an operation dropped without being disposed takes its file with it");

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void Drop() => store.Begin(mod.Path, Guid.NewGuid(), "Dropped", cache).Keep("x/two.tex");
    }

    /// <summary>What a crash left half done is one ordinary operation at the next start, with the files it did change, and restores as one.</summary>
    private static void AnOperationCutOffIsListedAtTheNextStart(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]).File("x/gone.tex", [2]).File("x/later.tex", [3]).File("x/held.tex", [4])
            .Meta("""{ "FileVersion": 4, "Name": "Ring Mod", "DefaultData": { "Files": {} } }""");
        var (store, config, cache) = Store(testRoot);
        var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache);
        foreach (var file in new[] { "x/one.tex", "x/gone.tex", "x/new.tex", "x/held.tex", "x/later.tex" })
            operation.Keep(file);
        mod.File("x/one.tex", [9]).File("x/new.tex", [8]).File("x/later.tex.instant-edit-tmp", [7]);
        File.Delete(Path.Combine(mod.Path, "x", "gone.tex"));
        operation.Pending("x/held.tex");
        var path = CutOff(operation, cache);
        File.AppendAllText(path, "{\"File\":{\"RelPath\":\"x/cut");   // a line the crash cut off
        var copies = Directory.GetFiles(Path.Combine(cache, ModBackupStore.FolderName));
        foreach (var copy in copies)
            File.SetLastWriteTimeUtc(copy, DateTime.UtcNow - TimeSpan.FromDays(30));

        var next = Reopened(config);
        var recorded = new List<BackupEntry>();
        next.Recorded += recorded.Add;
        next.Expire(DateTime.UtcNow, cache);
        Require(copies.All(File.Exists), "a clean-up before the operation is listed keeps the copies it needs");

        var found = next.RecoverInterrupted(DateTime.UtcNow, cache);
        Require(found.Count == 1 && recorded.Count == 1 && next.For(mod.Path) is [{ Label: "Textures (stopped part-way)" } listed] &&
                listed.Files.Select(file => file.RelPath).SequenceEqual(["x/one.tex", "x/gone.tex", "x/new.tex", "x/held.tex"]),
            $"an operation cut off is listed with the files it changed ({string.Join(", ", found.SelectMany(entry => entry.Files).Select(file => file.RelPath))})");
        Require(OpenFiles(cache).Length == 0 && !mod.Exists("x/later.tex.instant-edit-tmp"), "its file in the cache and its half-written temporary file are gone");
        Require(Reopened(config).For(mod.Path).Count == 1 && next.RecoverInterrupted(DateTime.UtcNow, cache).Count == 0, "it is saved in the list, once");

        var restored = next.Restore(found[0].Id, mod.Path, cache, new FakeReloader());
        Require(restored is { Restored: 4, Skipped.Count: 0 } && !mod.Exists("x/new.tex") &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 1 }) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "gone.tex")).SequenceEqual(new byte[] { 2 }),
            $"restoring it puts the mod back as it was before ({restored.Restored}, {string.Join(", ", restored.Skipped)} skipped)");
    }

    /// <summary>No entry for an operation cut off before it changed anything, for one already listed, or for files a later operation still found as they were.</summary>
    private static void ACutOffOperationThatChangedNothingIsDropped(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        var recorded = 0;

        var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache);
        operation.Keep("x/one.tex");
        operation.Keep("y/new.tex");
        CutOff(operation, cache);
        var next = Reopened(config);
        next.Recorded += _ => recorded++;
        Require(next.RecoverInterrupted(DateTime.UtcNow, cache).Count == 0 && recorded == 0 && next.All.Count == 0 && OpenFiles(cache).Length == 0,
            "an operation cut off before it changed anything leaves no entry and no file");

        var dropped = store.Begin(mod.Path, Guid.NewGuid(), "Dropped", cache);
        dropped.Keep("x/one.tex");
        CutOff(dropped, cache);
        BackupEntry finished;
        using (var later = next.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache))
        {
            later.Keep("x/one.tex");
            mod.File("x/one.tex", [9]);
            later.Commit();
            finished = later.Entry;
        }
        Require(next.RecoverInterrupted(DateTime.UtcNow, cache).Count == 0 && next.All.Count == 1,
            "a file a later operation still found as it was isn't put down to the one cut off");

        // Cut off after the list was saved, before its file went.
        using (var again = OpenOperation.Create(cache, finished))
        {
            var path = OpenFiles(cache).Single();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var noted = new byte[stream.Length];
            stream.ReadExactly(noted);
            stream.Dispose();
            again.Dispose();
            File.WriteAllBytes(path, noted);
        }
        Require(next.RecoverInterrupted(DateTime.UtcNow, cache).Count == 0 && next.All.Count == 1 && OpenFiles(cache).Length == 0,
            "an operation that is listed already isn't listed twice");

        File.WriteAllText(Path.Combine(cache, ModBackupStore.FolderName, OpenOperation.FolderName, "broken.jsonl"), "{ not json");
        Require(next.RecoverInterrupted(DateTime.UtcNow, cache).Count == 0 && OpenFiles(cache).Length == 0, "one cut off in its first line names nothing to undo and goes");
    }

    /// <summary>A second game client leaves an operation that still runs alone, and keeps the copies it needs.</summary>
    private static void ARunningOperationIsNeverTakenForACutOffOne(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        var other = Reopened(config);
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache))
        {
            operation.Keep("x/one.tex");
            mod.File("x/one.tex", [9]);
            var copy = operation.KeptPath("x/one.tex");
            File.SetLastWriteTimeUtc(copy, DateTime.UtcNow - TimeSpan.FromDays(30));
            Require(other.RecoverInterrupted(DateTime.UtcNow, cache).Count == 0 && other.All.Count == 0 && OpenFiles(cache).Length == 1,
                "another client leaves a running operation alone");
            other.Expire(DateTime.UtcNow, cache);
            Require(File.Exists(copy), "and its clean-up keeps the copies the operation needs");
            operation.Commit();
        }
        Require(store.For(mod.Path).Count == 1 && OpenFiles(cache).Length == 0, "which then ends as any other");
    }

    /// <summary>An operation cut off in a mod folder that isn't there waits for it, but no longer than its backups are kept.</summary>
    private static void CutOffOperationsWaitForTheirModFolder(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache);
        operation.Keep("x/one.tex");
        mod.File("x/one.tex", [9]);
        var path = CutOff(operation, cache);
        var noted = File.ReadAllBytes(path);
        var away = mod.Path + " away";
        Directory.Move(mod.Path, away);
        var later = DateTime.UtcNow + ModBackupStore.Retention + TimeSpan.FromDays(1);
        try
        {
            Require(Reopened(config).RecoverInterrupted(DateTime.UtcNow, cache).Count == 0 && OpenFiles(cache).Length == 1,
                "an operation cut off in a folder that is gone waits for it");
            Require(Reopened(config).RecoverInterrupted(later, cache).Count == 0 && OpenFiles(cache).Length == 0, "but not for good");
        }
        finally
        {
            Directory.Move(away, mod.Path);
        }

        File.WriteAllBytes(path, noted);
        var next = Reopened(config);
        next.RecoverInterrupted(later, cache);
        next.Expire(later, cache);
        Require(next.For(mod.Path) is [var entry] && next.Restore(entry.Id, mod.Path, cache, new FakeReloader()).Restored == 1,
            "one found long after the crash can still be undone, for as long as any other");
    }

    /// <summary>A cache move takes what a crash left along, and leaves a running operation's file where that operation deletes it.</summary>
    private static void CutOffOperationsMoveWithTheCache(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]).File("x/two.tex", [2]);
        var (store, config, cache) = Store(testRoot);
        var (_, _, target) = Store(testRoot);
        var operation = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache);
        operation.Keep("x/one.tex");
        mod.File("x/one.tex", [9]);
        CutOff(operation, cache);
        using (var running = store.Begin(mod.Path, Guid.NewGuid(), "Running", cache))
        {
            running.Keep("x/two.tex");
            var moved = InstantEdit.Services.CacheMove.Run(cache, target, config, []);
            Require(OpenFiles(cache).Length == 1 && OpenFiles(target).Length == 1 && moved.KeptFromOldCache == 1,
                $"a cache move takes the file of an operation cut off, not a running one's ({string.Join("; ", moved.Kept)})");
        }
        Require(OpenFiles(cache).Length == 0, "the running one still takes its own away");
        var next = Reopened(config);
        Require(next.RecoverInterrupted(DateTime.UtcNow, target) is [var entry] && next.Restore(entry.Id, mod.Path, target, new FakeReloader()).Restored == 1,
            "and the one cut off is listed and restores from the new cache");
    }

    /// <summary>Two operations cut off on one file: each is listed with what it left, the newer on top, and undoing both in turn brings back the first state.</summary>
    private static void TwoCutOffOperationsUndoOneAfterTheOther(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        var first = store.Begin(mod.Path, Guid.NewGuid(), "First", cache);
        first.Keep("x/one.tex");
        mod.File("x/one.tex", [5]);
        var firstPath = CutOff(first, cache);
        var noted = File.ReadAllBytes(firstPath);
        File.Delete(firstPath);
        var second = store.Begin(mod.Path, Guid.NewGuid(), "Second", cache);
        second.Keep("x/one.tex");
        mod.File("x/one.tex", [9]);
        var secondPath = CutOff(second, cache);
        File.WriteAllBytes(firstPath, noted);
        File.SetLastWriteTimeUtc(firstPath, File.GetLastWriteTimeUtc(secondPath).AddSeconds(-5));

        var next = Reopened(config);
        next.RecoverInterrupted(DateTime.UtcNow, cache);
        Require(next.For(mod.Path).OrderByDescending(entry => entry.At).Select(entry => entry.Label).SequenceEqual(["Second (stopped part-way)", "First (stopped part-way)"]),
            $"both are listed, the newer on top ({string.Join(", ", next.For(mod.Path).Select(entry => entry.Label))})");
        byte Now() => File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).Single();
        int Undo(string label) => next.Restore(next.For(mod.Path).Single(entry => entry.Label.StartsWith(label, StringComparison.Ordinal)).Id, mod.Path, cache, new FakeReloader()).Restored;
        Require(Undo("Second") == 1 && Now() == 5 && Undo("First") == 1 && Now() == 1, $"undoing one after the other goes back a step each ({Now()})");
    }

    /// <summary>A file a finished operation changed after the crash isn't put down to the one cut off, so undoing that one leaves it.</summary>
    private static void ACutOffOperationLeavesALaterChangeAlone(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        var cut = store.Begin(mod.Path, Guid.NewGuid(), "Textures", cache);
        cut.Keep("x/one.tex");
        mod.File("x/one.tex", [5]);
        CutOff(cut, cache);
        var next = Reopened(config);
        using (var later = next.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache))
        {
            later.Keep("x/one.tex");
            mod.File("x/one.tex", [9]);
            later.Commit();
        }
        var found = next.RecoverInterrupted(DateTime.UtcNow, cache).Single();
        var skipped = next.Restore(found.Id, mod.Path, cache, new FakeReloader());
        Require(skipped.Restored == 0 && File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 9 }),
            $"undoing an operation cut off leaves a file changed since ({skipped.Restored} restored)");
    }

    /// <summary>Makes every save of the store's journal fail: its temporary file's name is taken by a folder.</summary>
    private static void BlockJournal(string config) => Directory.CreateDirectory(Path.Combine(config, ModBackupStore.JournalName + ".tmp"));

    /// <summary>A change that is in the mod is told about, listed and undoable this session, and its caller hears that the journal couldn't be saved; a restore still reloads the mod.</summary>
    private static void AChangeWhoseRecordCantBeSavedIsStillTold(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        BlockJournal(config);
        var recorded = new List<BackupEntry>();
        var restoredEvents = 0;
        store.Recorded += recorded.Add;
        store.Restored += _ => restoredEvents++;
        Exception? unrecorded;
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache))
        {
            operation.Keep("x/one.tex");
            mod.File("x/one.tex", [9]);
            unrecorded = operation.CommitDone();
        }
        Require(unrecorded is not null && recorded.Count == 1 && store.For(mod.Path).Count == 1,
            $"a change whose record can't be saved is still told about and listed, and its caller learns of it ({unrecorded?.GetType().Name}, {recorded.Count})");

        var reloader = new FakeReloader();
        var restored = store.Restore(recorded[0].Id, mod.Path, cache, reloader);
        Require(restored is { Restored: 1, RecordError.Length: > 0 } && reloader.ReloadCalls == 1 && restoredEvents == 1 &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 1 }),
            $"a restore whose record can't be saved still reloads the mod, and says so ({restored.Restored}, {reloader.ReloadCalls}, {restored.RecordError})");

        // Without a change in the mod yet, the caller takes everything back instead: it throws, and tells nobody.
        using var early = store.Begin(mod.Path, Guid.NewGuid(), "Replaced one.tex", cache);
        early.Keep("x/one.tex");
        var threw = false;
        try { early.Commit(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { threw = true; }
        Require(threw && recorded.Count == 1, "a record made before its change still fails as it did");
    }

    /// <summary>A journal that can't be read and is held open stays as it is: this session's backups are only in memory.</summary>
    private static void AnUnreadableJournalThatCantBeMovedIsLeftAlone(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (_, config, cache) = Store(testRoot);
        var journal = Path.Combine(config, ModBackupStore.JournalName);
        File.WriteAllText(journal, "{ not json");
        var store = new ModBackupStore(config);
        using (new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            store.Load();
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache))
        {
            operation.Keep("x/one.tex");
            mod.File("x/one.tex", [9]);
            operation.Commit();
        }
        Require(store.LoadError.Length > 0 && File.ReadAllText(journal) == "{ not json" && Directory.GetFiles(config).Length == 1,
            "an unreadable journal that can't be moved aside is never saved over");
        Require(store.For(mod.Path) is [var entry] && store.Restore(entry.Id, mod.Path, cache, new FakeReloader()).Restored == 1 && File.ReadAllText(journal) == "{ not json",
            "and this session's backups still restore from memory");
        using var more = store.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache);
        more.Keep("x/one.tex");
        mod.File("x/one.tex", [8]);
        Require(more.CommitDone() is IOException, "and a finished change says its backup isn't saved in the list");
    }

    /// <summary>A kept copy that no longer holds what it was kept for is never written into the mod, and keeping the same contents again repairs it.</summary>
    private static void ADamagedCopyNeverReplacesAModFile(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1, 2, 3]).File("x/two.tex", [4, 5, 6]);
        var (store, _, cache) = Store(testRoot);
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 2 fixes", cache))
        {
            operation.Keep("x/one.tex");
            operation.Keep("x/two.tex");
            mod.File("x/one.tex", [9]).File("x/two.tex", [9]);
            operation.Commit();
        }
        var entry = store.For(mod.Path).Single();
        var copy = Path.Combine(cache, ModBackupStore.FolderName, entry.Files.Single(file => file.RelPath == "x/one.tex").ShaBefore!);
        Require(ModBackupStore.DamagedCopy(entry, mod.Path, cache) is null, "whole copies aren't reported");
        File.WriteAllBytes(copy, [0, 0, 0]);   // the same length
        Require(ModBackupStore.DamagedCopy(entry, mod.Path, cache)?.RelPath == "x/one.tex", "a copy with other contents of the same length is found damaged");
        var restored = store.Restore(entry.Id, mod.Path, cache, new FakeReloader());
        Require(restored.Restored == 1 && restored.Skipped.SequenceEqual(["x/one.tex"]) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 9 }) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "two.tex")).SequenceEqual(new byte[] { 4, 5, 6 }),
            $"a restore leaves the file of a damaged copy as it is and names it ({string.Join(", ", restored.Skipped)})");

        ModBackupStore.StoreCopy(cache, [1, 2, 3]);
        Require(File.ReadAllBytes(copy).SequenceEqual(new byte[] { 1, 2, 3 }) && store.Restore(entry.Id, mod.Path, cache, new FakeReloader()).Restored == 1 &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 1, 2, 3 }),
            "keeping the same contents again repairs the copy, and the restore works");
    }

    /// <summary>A save of meta.json that has the mod files' gate when a restore or a rollback starts: they wait for it, and the restore keeps what it saved.</summary>
    private static void RestoresWaitForAnotherSave(string testRoot)
    {
        static string Meta(string name) => $$"""{ "FileVersion": 4, "Name": "{{name}}", "DefaultData": { "Files": {} } }""";
        using var mod = new TestModFolder().Meta(Meta("Before")).File("x/one.tex", [1]);
        var (store, _, cache) = Store(testRoot);
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 2 fixes", cache))
        {
            operation.KeepMeta();
            operation.Keep("x/one.tex");
            mod.Meta(Meta("After")).File("x/one.tex", [9]);
            operation.Commit();
        }
        var entry = store.For(mod.Path).Single();

        // Runs it while this thread has the gate and saves meta.json; false when it finished without waiting.
        bool Waited(Action restore)
        {
            var worker = new Thread(() => restore()) { IsBackground = true };
            bool waited;
            lock (ModFiles.Gate)
            {
                worker.Start();
                waited = !worker.Join(300);
                mod.Meta(Meta("Saved meanwhile"));
            }
            return worker.Join(10_000) && waited;
        }

        var restored = new RestoreResult(-1, []);
        Require(Waited(() => restored = store.Restore(entry.Id, mod.Path, cache, new FakeReloader())) && restored.Restored == 1 &&
                restored.Skipped.SequenceEqual(["meta.json"]) && mod.ReadMeta() == Meta("Saved meanwhile"),
            $"a restore waits for a save of the mod and skips the meta.json it wrote ({restored.Restored} restored, {string.Join(", ", restored.Skipped)} skipped)");

        mod.Meta(Meta("Before"));
        var taken = MetaFiles.Take(mod.Path);
        Require(Waited(() => taken.PutBack(mod.Path)) && mod.ReadMeta() == Meta("Before"), "putting the option files back waits for a save of the mod, then puts them back");
    }

    /// <summary>A file the operation created is only deleted when meta.json is known not to point at it: one that can't be read may.</summary>
    private static void RestoreKeepsNewFilesWhileMetaCantBeRead(string testRoot)
    {
        static string Meta(string files) => $$"""{ "FileVersion": 4, "Name": "Made", "DefaultData": { "Files": { {{files}} } } }""";
        const string Made = "\"chara/a.tex\": \"x/a.tex\", \"chara/b.tex\": \"x/b.tex\"";
        using var mod = new TestModFolder().Meta(Meta(""));
        var (store, _, cache) = Store(testRoot);
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache))
        {
            operation.KeepMeta();
            operation.Keep("x/a.tex");
            operation.Keep("x/b.tex");
            mod.File("x/a.tex", [1]).File("x/b.tex", [2]).Meta(Meta(Made));
            operation.Commit();
        }
        var entry = store.For(mod.Path).Single();

        mod.Meta(Meta(Made)[..^3]);   // changed since, and caught half written
        var skipped = store.Restore(entry.Id, mod.Path, cache, new FakeReloader());
        Require(skipped.Restored == 0 && skipped.Skipped.SequenceEqual(["meta.json", "x/a.tex", "x/b.tex"]) && mod.Exists("x/a.tex") && mod.Exists("x/b.tex"),
            $"restore keeps the files the operation created while meta.json can't be read ({skipped.Restored} restored, {string.Join(", ", skipped.Skipped)} skipped)");

        mod.Meta(Meta(Made));
        var restored = store.Restore(entry.Id, mod.Path, cache, new FakeReloader());
        Require(restored.Restored == 3 && restored.Skipped.Count == 0 && !mod.Exists("x/a.tex") && !mod.Exists("x/b.tex"),
            "once it can be read again, the same restore takes them out");
    }

    /// <summary>The save history's undo: with overwriteChanged a file changed since is put back too, and only the Mod Browser's own restore raises Restored.</summary>
    private static void RestoreCanOverwriteChangedFiles(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1, 1]).File("x/two.tex", [2, 2]).File("x/back.tex", [3, 3]);
        var (store, _, cache) = Store(testRoot);
        var restoredEvents = new List<BackupEntry>();
        store.Restored += restoredEvents.Add;
        BackupEntry Operation(params string[] files)
        {
            using var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 3 fixes", cache);
            foreach (var file in files)
            {
                operation.Keep(file);
                mod.File(file, [9]);
            }
            operation.Commit();
            return operation.Entry;
        }

        var entry = Operation("x/one.tex", "x/two.tex", "x/back.tex");
        mod.File("x/two.tex", [7]);        // changed since
        mod.File("x/back.tex", [3, 3]);    // already back as it was
        var skipped = store.Restore(entry.Id, mod.Path, cache, new FakeReloader(), fromHistory: true);
        Require(skipped.Restored == 1 && skipped.Skipped.SequenceEqual(["x/two.tex", "x/back.tex"]) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "two.tex")).SequenceEqual(new byte[] { 7 }),
            "restore without overwriteChanged still skips a file changed since");
        var overwritten = store.Restore(entry.Id, mod.Path, cache, new FakeReloader(), overwriteChanged: true, fromHistory: true);
        Require(overwritten.Restored == 3 && overwritten.Skipped.Count == 0 &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 1, 1 }) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "two.tex")).SequenceEqual(new byte[] { 2, 2 }) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "back.tex")).SequenceEqual(new byte[] { 3, 3 }),
            "restore with overwriteChanged puts back a file changed since, and counts one already back as put back");
        Require(restoredEvents.Count == 0, "a restore from the save history raises no Restored");

        var own = Operation("x/one.tex");
        store.Restore(own.Id, mod.Path, cache, new FakeReloader());
        Require(restoredEvents is [var raised] && raised.Id == own.Id, "the Mod Browser's own restore raises Restored once, with its entry");
        store.Restore(Guid.NewGuid(), mod.Path, cache, new FakeReloader());
        Require(restoredEvents.Count == 1, "a restore that puts nothing back raises no Restored");
    }

    /// <summary>A committed operation is told about once, and becomes one save history entry with its moves and deletions; a restore adds none.</summary>
    private static void RecordedOperationsGoInTheHistory(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]).File("x/old.tex", [2]).File("x/gone.tex", [3]);
        var (store, _, cache) = Store(testRoot);
        var recorded = new List<BackupEntry>();
        store.Recorded += recorded.Add;
        var modId = Guid.Parse("8d2f4b6a-1c3e-4f5a-b7d9-0e2a4c6f8b13");

        using (store.Begin(mod.Path, modId, "Nothing", cache))
        {
        }
        BackupEntry entry;
        using (var operation = store.Begin(mod.Path, modId, "Moved 1 files", cache))
        {
            operation.Keep("x/one.tex");
            mod.File("x/one.tex", [9]);
            operation.Moved("x/old.tex", "y/new.tex");
            Directory.CreateDirectory(Path.Combine(mod.Path, "y"));
            File.Move(Path.Combine(mod.Path, "x", "old.tex"), Path.Combine(mod.Path, "y", "new.tex"));
            operation.Keep("x/gone.tex");
            File.Delete(Path.Combine(mod.Path, "x", "gone.tex"));
            operation.Commit();
            operation.Commit();
            entry = operation.Entry;
        }
        Require(recorded.Count == 1 && ReferenceEquals(recorded[0], entry), "a committed Mod Browser operation raises Recorded once, with its entry");

        var history = HistoryEntries.ModBrowser(entry);
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.Path));
        var name = Path.GetFileName(folder);
        Require(history is { Source: HistorySource.ModBrowser, Label: "Moved 1 files", State: HistoryState.Done } &&
                history.Record == entry.Id.ToString("N") && history.ModDirectory == name && history.ModName == name && history.Files.Count == 3 &&
                history.Files.All(file => file.ModDirectory == name && file.ModName == name && file.ModRoot == Path.GetDirectoryName(folder)),
            "history entry: a Mod Browser operation is one entry keyed by its id, named after its mod's folder");
        var one = history.Files.Single(file => file.RelativePath == "x/one.tex");
        var moved = history.Files.Single(file => file.PreviousRelativePath == "x/old.tex");
        var gone = history.Files.Single(file => file.RelativePath == "x/gone.tex");
        Require(one.BeforeHash == entry.Files[0].ShaBefore && one.AfterHash == entry.Files[0].ShaAfter && one.PreviousRelativePath == null &&
                string.Equals(one.FullPath, Path.Combine(folder, "x", "one.tex"), StringComparison.OrdinalIgnoreCase),
            "history entry: a rewritten Mod Browser file keeps its hashes before and after, at its own path");
        Require(moved.RelativePath == "y/new.tex" && moved.BeforeHash.Length == 64 && moved.AfterHash == moved.BeforeHash &&
                string.Equals(moved.FullPath, Path.Combine(folder, "y", "new.tex"), StringComparison.OrdinalIgnoreCase),
            "history entry: a moved Mod Browser file is listed where it went, with where it was");
        Require(gone.BeforeHash.Length == 64 && gone.AfterHash == "", "history entry: a deleted Mod Browser file has no hash after");

        store.Restore(entry.Id, mod.Path, cache, new FakeReloader());
        Require(recorded.Count == 1, "restoring a Mod Browser operation raises no Recorded");
    }

    /// <summary>Two clean-ups of two mods holding the same file store one copy at the same moment.</summary>
    private static void SameContentsCanBeStoredAtOnce(string testRoot)
    {
        var (_, _, cache) = Store(testRoot);
        var content = new byte[4 * 1024 * 1024];
        Random.Shared.NextBytes(content);
        var failed = 0;
        Parallel.For(0, 16, _ =>
        {
            try { ModBackupStore.StoreCopy(cache, content); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Interlocked.Increment(ref failed); }
        });
        var folder = Path.Combine(cache, ModBackupStore.FolderName);
        Require(failed == 0 && Directory.EnumerateFiles(folder).Count() == 1 &&
                File.ReadAllBytes(Directory.EnumerateFiles(folder).Single()).SequenceEqual(content),
            "storing the same contents from several operations at once keeps one whole copy and fails none");
    }

    private static void ModPathsStayInsideTheMod(string testRoot)
    {
        using var mod = new TestModFolder().File("a/b.tex", ModCheckFixtures.Tex());
        Require(ModPaths.Resolve(mod.Path, "a/b.tex") == Path.Combine(mod.Path, "a", "b.tex"), "a path inside the mod resolves");
        Reject(() => ModPaths.Resolve(mod.Path, "../escape.bin"), "a path out of the mod folder is refused");
        Reject(() => ModPaths.Resolve(mod.Path, @"C:\Windows\win.ini"), "a rooted path is refused");
    }

    private static (ModBackupStore Store, string Config, string Cache) Store(string testRoot)
    {
        var config = Path.Combine(testRoot, "BackupConfig", Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(testRoot, "BackupCache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        var store = new ModBackupStore(config);
        store.Load();
        return (store, config, cache);
    }

    private static void RestorePutsBackOnlyUnchangedFiles(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1, 1, 1]).File("x/two.tex", [2, 2, 2]).File("x/gone.tex", [3, 3, 3]);
        var (store, _, cache) = Store(testRoot);

        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Compressed 3 textures", cache))
        {
            operation.Keep("x/one.tex");
            operation.Keep("x/two.tex");
            operation.Keep("x/gone.tex");
            mod.File("x/one.tex", [9]).File("x/two.tex", [8]);
            File.Delete(Path.Combine(mod.Path, "x", "gone.tex"));
            operation.Commit();
        }
        var entry = store.For(mod.Path).Single();
        Require(entry.Files.Count == 3 &&
                Directory.EnumerateFiles(Path.Combine(cache, ModBackupStore.FolderName)).Count() == 3,
            "an operation's journal entry lists its files, and their old contents are kept in the cache");

        mod.File("x/two.tex", [7]);   // changed again after the operation
        var restored = store.Restore(entry.Id, mod.Path, cache, new FakeReloader());
        Require(restored.Restored == 2 && restored.Skipped.SequenceEqual(["x/two.tex"]) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "one.tex")).SequenceEqual(new byte[] { 1, 1, 1 }) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "gone.tex")).SequenceEqual(new byte[] { 3, 3, 3 }) &&
                File.ReadAllBytes(Path.Combine(mod.Path, "x", "two.tex")).SequenceEqual(new byte[] { 7 }),
            "restore puts back what the operation changed or deleted, and skips a file changed since, naming it");
    }

    private static void BackupsExpireAfterAWeek(string testRoot)
    {
        using var mod = new TestModFolder().File("x/one.tex", [1]);
        var (store, config, cache) = Store(testRoot);
        using (var operation = store.Begin(mod.Path, Guid.NewGuid(), "Applied 1 fix", cache))
        {
            operation.Keep("x/one.tex");
            operation.Commit();
        }

        store.Expire(DateTime.UtcNow + ModBackupStore.Retention + TimeSpan.FromHours(1), cache);
        var reloaded = new ModBackupStore(config);
        reloaded.Load();
        Require(store.For(mod.Path).Count == 0 && reloaded.For(mod.Path).Count == 0,
            "backups older than a week are forgotten, also after the journal is read again");
    }

    private static void AnUnreadableJournalIsSetAside(string testRoot)
    {
        var (_, config, cache) = Store(testRoot);
        File.WriteAllText(Path.Combine(config, ModBackupStore.JournalName), "{ not json");
        Directory.CreateDirectory(Path.Combine(cache, ModBackupStore.FolderName));
        var copy = Path.Combine(cache, ModBackupStore.FolderName, new string('A', 64));
        File.WriteAllText(copy, "original");
        File.SetLastWriteTimeUtc(copy, DateTime.UtcNow - TimeSpan.FromDays(30));

        var store = new ModBackupStore(config);
        store.Load();
        store.Expire(DateTime.UtcNow, cache);
        Require(store.LoadError.Length > 0 && File.Exists(copy) &&
                Directory.EnumerateFiles(config, ModBackupStore.JournalName + ".unreadable-*").Any(),
            "an unreadable journal is kept aside, and no backup is swept while it can't be read");
    }

    /// <summary>A mod in Penumbra's old layout: meta.json for its name, default_mod.json for its files.</summary>
    private static TestModFolder SplitLayoutMod()
    {
        var mod = new TestModFolder();
        mod.File("files/a.bin", "same"u8.ToArray());
        mod.File("files/b.bin", "same"u8.ToArray());
        mod.Meta(new JObject { ["FileVersion"] = 3, ["Name"] = "Old layout", ["Author"] = "Someone" }.ToString());
        mod.File(LegacyMetaReader.DefaultModFile, System.Text.Encoding.UTF8.GetBytes(new JObject
        {
            ["Name"] = "", ["Priority"] = 0,
            ["Files"] = new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" },
            ["FileSwaps"] = new JObject(), ["Manipulations"] = new JArray(),
        }.ToString()));
        return mod;
    }

    private static string Text(TestModFolder mod, string relPath) => File.ReadAllText(Path.Combine(mod.Path, relPath));

    private static void SplitLayoutModsRestoreWhole(string testRoot)
    {
        using var mod = SplitLayoutMod();
        var meta = mod.ReadMeta();
        var defaults = Text(mod, LegacyMetaReader.DefaultModFile);
        var (store, cache) = TextureBackups(testRoot);
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        var result = DuplicateFiles.ApplyAsync(ModProject.Load(mod.Path), sets, store, cache, new FakeReloader(), new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(result.Changed == 1 && !mod.Exists(LegacyMetaReader.DefaultModFile), "the old layout is merged into meta.json when it is written");

        var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && mod.ReadMeta() == meta && mod.Exists(LegacyMetaReader.DefaultModFile)
                && Text(mod, LegacyMetaReader.DefaultModFile) == defaults && !mod.Exists(LegacyMetaReader.DefaultModFile + PenumbraModMeta.BackupSuffix)
                && mod.Exists("files/b.bin"),
            "restoring puts the old layout back as it was, without the set-aside copy");
    }

    private static void SplitLayoutRollbackPutsTheFilesBack(string testRoot)
    {
        using var mod = SplitLayoutMod();
        var meta = mod.ReadMeta();
        var defaults = Text(mod, LegacyMetaReader.DefaultModFile);
        var (store, cache) = TextureBackups(testRoot);
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        DuplicateFiles.ApplyAsync(ModProject.Load(mod.Path), sets, store, cache, new FakeReloader { ReloadSucceeds = false }, new StudioSettings(), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(mod.ReadMeta() == meta && mod.Exists(LegacyMetaReader.DefaultModFile) && Text(mod, LegacyMetaReader.DefaultModFile) == defaults
                && !mod.Exists(LegacyMetaReader.DefaultModFile + PenumbraModMeta.BackupSuffix),
            "a rejected reload puts the old layout back too");
    }

    private static void BackupsFollowAModRenamedInPenumbra(string testRoot)
    {
        var id = Guid.NewGuid();
        var mod = new TestModFolder();
        mod.File("files/a.bin", "same"u8.ToArray()).File("files/b.bin", "same"u8.ToArray());
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4, ["Identifier"] = id.ToString(), ["Name"] = "Renamed",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { ["chara/a.bin"] = "files/a.bin", ["chara/b.bin"] = "files/b.bin" } },
        }.ToString());
        var before = mod.ReadMeta();
        var (store, cache) = TextureBackups(testRoot);
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string>(), CancellationToken.None);
        DuplicateFiles.ApplyAsync(ModProject.Load(mod.Path), sets, store, cache, new FakeReloader(), new StudioSettings(), CancellationToken.None).GetAwaiter().GetResult();

        var renamed = mod.Path + " renamed";
        Directory.Move(mod.Path, renamed);
        try
        {
            var entries = store.For(renamed, id);
            Require(entries.Count == 1, "a mod renamed in Penumbra keeps its backups, found by its id");
            var restored = store.Restore(entries[0].Id, renamed, cache, new FakeReloader());
            Require(restored.Skipped.Count == 0 && File.ReadAllText(Path.Combine(renamed, "meta.json")) == before && File.Exists(Path.Combine(renamed, "files", "b.bin")),
                "and they restore into its new folder");
        }
        finally
        {
            Directory.Delete(renamed, recursive: true);
        }
    }
}
