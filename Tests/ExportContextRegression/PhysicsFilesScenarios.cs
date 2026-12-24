using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Physics;
using InstantEdit.Studio.Services.Backups;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The physics window's list of the files a character loads: each slot's game path from the resource
/// tree, the bones the other files move, a document tied to its slot and game path,
/// the own-mod names per slot, which areas a file of each slot can add, and saving into the mod a file comes from.
/// </summary>
internal static class PhysicsFilesScenarios
{
    private const string HairMod = @"C:\mods\Hair Mod\chara\human\c0801\skeleton\hair\h3918\phy_c0801h3918.1a2b3c4d.phyb";
    internal const string HairGame = "chara/human/c0801/skeleton/hair/h3918/phy_c0801h3918.phyb";

    public static void Run(string testRoot)
    {
        CheckGamePaths();
        CheckSlotOf();
        CheckElsewhere();
        CheckLoadsAnother();
        CheckDocumentSlot();
        CheckPrepareLoadedPath();
        CheckModNames();
        CheckMappedGamePaths(testRoot);
        CheckAddable();
        CheckPreviewAndPreviousPaths();
        CheckManagedHair();
        CheckFreeModNames();
        RepointsEveryContainerUsingTheFile(testRoot);
        RefusesAChangedMod(testRoot);
        UndoRestoresTheOldFile(testRoot);
        UndoKeepsAFileThatWasThere(testRoot);
        WriteFailureLeavesNoNewFile(testRoot);
        RepointsCombiningAndSecondGroups(testRoot);
        IntoGoesOnlyWhereThePopupSaid();
        UndoWithOldFileGone(testRoot);
        SwapOnlyOffersNoInto(testRoot);
        IntoOfferedOnlyForOtherMods();
        IntoOfferedOnlyForTheDocumentsFile();
        TwoIntoSavesThenUndo(testRoot);
        CheckHairModel();
        CheckHairSaveTargets();
        HairModSaveAddsAndRepoints(testRoot);
        HairModSaveRefusesAnUnmappedModel(testRoot);
        HairModUndoWithOldFileGone(testRoot);
        HairModWithoutIds(testRoot);
        HistoryRowListsTheNewAndOldFiles(testRoot);
        HistoryUndoesTwoSavesNewestFirst(testRoot);
        HistoryRowReadsUndoneAfterTheWindowsUndo(testRoot);
        HistoryUndoesAHairModSave(testRoot);
        HistoryUndoerRefusals(testRoot);
        HistoryUndoesAfterTheOldFilesDelete(testRoot);
        ResaveBacksUpTheReplacedFile(testRoot);
        ResaveWithoutACopyStillSaves(testRoot);
        ResaveRowOrNoRow();
        ResaveHistoryRow(testRoot);
        ResaveUndoRestoresFromTheCopy(testRoot);
        ResaveHistoryUndoesTwoSavesNewestFirst(testRoot);
        ResaveUndoWithoutItsCopy(testRoot);
        ResaveCopyLookup(testRoot);
        ResaveNumbersPastTheFloor(testRoot);
        ResaveUndoThenCleanUpNeverReusesANumber(testRoot);
        ResaveOldFileAnotherOptionKeeps(testRoot);
        ResaveSweepKeepsAFileAnOptionMaps(testRoot);
        ResaveUndoOverAChangedOldFile(testRoot);
    }

    private static readonly DateTimeOffset At = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The undoer the plugin wires, with the mod found in <paramref name="root"/> and no Physics window; a re-save's copy is looked for in
    /// <paramref name="backups"/> first.
    /// </summary>
    private static PhysicsUndoer HistoryUndoer(string root, List<string>? undone = null, string? backups = null) => new(
        // As the plugin's check: only the mod's folder, which nothing undone before it brings back.
        edit => Task.FromResult(Directory.Exists(Path.Combine(root, edit.ModDirectory)) ? null : (string?)"This mod changed. Read your character again."),
        edit =>
        {
            PhysicsModService.UndoOwnerEdit(Path.Combine(root, edit.ModDirectory), edit, backups);
            undone?.Add(edit.NewRelative);
            return Task.FromResult<IReadOnlyList<string>>([]);
        });

    private const string BodyGame = "chara/human/c0801/skeleton/base/b0001/phy_c0801b0001.phyb";
    private const string FirstBody = "physics/phy_c0801b0001.1.phyb";
    private const string SecondBody = "physics/phy_c0801b0001.2.phyb";
    private const string ThirdBody = "physics/phy_c0801b0001.3.phyb";

    /// <summary> A builder mod in a folder of its own whose default option maps the body physics to its first file, holding 1, 2, 3. </summary>
    internal static string BuilderMod(string testRoot, string name)
    {
        var folder = Path.Combine(testRoot, "PhysicsResave", name);
        Directory.CreateDirectory(folder);
        PhysicsModService.CreatePhysicsModFiles(folder, name, "test", BodyGame, [1, 2, 3]);
        return folder;
    }

    /// <summary> The cache folder a test's copies go into, under the suite's test root. </summary>
    private static string ResaveCache(string testRoot, string name) => Path.Combine(testRoot, "PhysicsResaveCache", name);

    /// <summary> Keeps a copy as the physics builder does: into the cache's backup folder, named by its hash. </summary>
    internal static Func<string, ModFileBackup?> KeepIn(string cache) => path =>
    {
        var hash = ModBackupStore.StoreCopy(cache, File.ReadAllBytes(path));
        return new ModFileBackup(hash, Path.Combine(cache, ModBackupStore.FolderName, hash));
    };

    /// <summary> A save into the builder mod at <paramref name="folder"/>, as the builder's save writes it, and the edit its history row takes back. </summary>
    internal static (string Relative, PhysicsModReplaced? Replaced, PhysicsOwnerEdit? Edit) Resave(string folder, byte[] bytes, Func<string, ModFileBackup?>? keep,
        int floor = 0)
    {
        var relative = PhysicsModService.UpdateModFiles(ModFileKind.Physics, folder, BodyGame, bytes, keep, out var replaced, floor);
        var saved = new PhysicsModSaved(Path.GetFileName(folder), Guid.Empty, relative, false, "Test Collection", [], replaced);
        return (relative, replaced, PhysicsModService.ResaveEdit(saved, BodyGame));
    }

    /// <summary> The file the builder mod's default option maps the body physics to, with forward slashes. </summary>
    private static string? BodyMapped(string folder)
        => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))!["DefaultData"]!["Files"]![BodyGame]?.GetValue<string>().Replace('\\', '/');

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void ResaveBacksUpTheReplacedFile(string testRoot)
    {
        const string name = "Backs Up";
        var folder = BuilderMod(testRoot, name);
        var cache = ResaveCache(testRoot, name);
        var keep = KeepIn(cache);
        var calls = new List<(string Path, byte[] Bytes, bool NewThere, string? Mapped)>();
        var (relative, replaced, edit) = Resave(folder, [4, 5], path =>
        {
            calls.Add((path, File.ReadAllBytes(path), File.Exists(InMod(folder, SecondBody)), BodyMapped(folder)));
            return keep(path);
        });
        var oldHash = Hash([1, 2, 3]);
        Require(calls.Count == 1 && SamePath(calls[0].Path, InMod(folder, FirstBody)) && calls[0].Bytes.SequenceEqual(new byte[] { 1, 2, 3 }) &&
                !calls[0].NewThere && calls[0].Mapped == FirstBody,
            "physics re-save: the replaced file is handed to keep before anything is written, with its bytes");
        Require(relative == SecondBody && BodyMapped(folder) == SecondBody && !File.Exists(InMod(folder, FirstBody)) &&
                File.ReadAllBytes(InMod(folder, SecondBody)).SequenceEqual(new byte[] { 4, 5 }),
            "physics re-save: the save maps the new file and deletes the old one");
        var backup = Path.Combine(cache, ModBackupStore.FolderName, oldHash);
        Require(replaced is { RelativePath: FirstBody } && replaced.Hash == oldHash && replaced.Backup == backup &&
                File.ReadAllBytes(backup).SequenceEqual(new byte[] { 1, 2, 3 }),
            "physics re-save: the save reports the file it replaced, its hash and its copy in the cache");
        Require(edit is { ModDirectory: name, GamePath: BodyGame, OldRelative: FirstBody, NewRelative: SecondBody, CreatedFile: true, Mappings: null } &&
                edit.OldHash == oldHash && edit.OldBackup == backup,
            "physics re-save: its history edit maps the new file back to the replaced one, with the copy");
    }

    private static void ResaveWithoutACopyStillSaves(string testRoot)
    {
        var throwing = BuilderMod(testRoot, "Keep Throws");
        var (relative, replaced, edit) = Resave(throwing, [4, 5], _ => throw new IOException("The cache folder is gone."));
        Require(relative == SecondBody && BodyMapped(throwing) == SecondBody && !File.Exists(InMod(throwing, FirstBody)) && replaced is null && edit is null,
            "physics re-save: a keep that throws doesn't stop the save, which reports nothing replaced and gets no history row");
        var none = BuilderMod(testRoot, "Keep Gives None");
        (relative, replaced, edit) = Resave(none, [4, 5], _ => null);
        Require(relative == SecondBody && BodyMapped(none) == SecondBody && replaced is null && edit is null,
            "physics re-save: a keep that gives no copy doesn't stop the save, which gets no history row");
        var without = BuilderMod(testRoot, "Keep Not Asked");
        (relative, replaced, edit) = Resave(without, [4, 5], null);
        Require(relative == SecondBody && replaced is null && edit is null, "physics re-save: a save without keep (head tracking) reports nothing replaced");
    }

    private static void ResaveRowOrNoRow()
    {
        var replaced = new PhysicsModReplaced(FirstBody, Hash([1, 2, 3]), @"C:\cache\mod-backups\copy");
        PhysicsModSaved Saved(bool created, PhysicsModReplaced? what) => new("IE Physics", Guid.Empty, SecondBody, created, "Test Collection", [], what);
        Require(PhysicsModService.ResaveEdit(Saved(true, replaced), BodyGame) is null,
            "physics re-save row: a save that made a new mod gets no row");
        Require(PhysicsModService.ResaveEdit(Saved(false, null), BodyGame) is null,
            "physics re-save row: a save that replaced no file gets no row");
        Require(PhysicsModService.ResaveEdit(Saved(false, replaced with { Backup = "" }), BodyGame) is null &&
                PhysicsModService.ResaveEdit(Saved(false, replaced with { Hash = "" }), BodyGame) is null,
            "physics re-save row: a save that kept no copy gets no row");
        Require(PhysicsModService.ResaveEdit(Saved(false, replaced), BodyGame.Replace('/', '\\')) ==
                new PhysicsOwnerEdit("IE Physics", BodyGame, FirstBody, SecondBody, true, null, replaced.Hash, replaced.Backup),
            "physics re-save row: a save into the existing mod that replaced a kept file gets a row taking it back");
    }

    private static void ResaveHistoryRow(string testRoot)
    {
        const string name = "Resave Row";
        var folder = BuilderMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var (_, _, edit) = Resave(folder, [4, 5], KeepIn(ResaveCache(testRoot, name)));
        var row = HistoryEntries.Physics(edit!, root, name, HistoryImport.HashFile, At);
        var added = row.Files[0];
        var old = row.Files.ElementAtOrDefault(1);
        Require(row is { Source: HistorySource.Physics, Label: HistoryEntries.PhysicsLabel, Files.Count: 2 } && added.RelativePath == SecondBody &&
                added.BeforeHash.Length == 0 && added.AfterHash == Hash([4, 5]) && added.BackupPath.Length == 0,
            "physics re-save row: it lists the new file, made by the save");
        Require(old is not null && old.RelativePath == FirstBody && old.GamePath == BodyGame && old.BeforeHash == Hash([1, 2, 3]) && old.AfterHash.Length == 0 &&
                old.BackupPath == edit!.OldBackup,
            "physics re-save row: it lists the replaced file with its hash and copy, deleted by the save");
        Require(HistoryEntries.PhysicsEditOf(row) == edit, "physics re-save row: the row's record gives back the edit, with the copy");

        // A save into another mod writes its record as before, and a record written before reads the same.
        const string owner = "Resave Row Owner";
        var into = PhysicsModService.WriteIntoOwner(OwnerMod(testRoot, owner), owner, HairGame, OldFile, [7, 8, 9, 10]);
        var intoRow = HistoryEntries.Physics(into, root, owner, HistoryImport.HashFile, At);
        var legacy = $"{{\"ModDirectory\":\"{owner}\",\"GamePath\":\"{HairGame}\",\"OldRelative\":\"{OldFile}\",\"NewRelative\":\"{into.NewRelative}\",\"CreatedFile\":true,\"Mappings\":null}}";
        Require(intoRow.Record == legacy && intoRow.Files.All(file => file.BackupPath.Length == 0),
            $"physics save history: a save into another mod keeps the record it had, without a copy (got {intoRow.Record})");
        Require(HistoryEntries.PhysicsEditOf(new HistoryEntry { Record = legacy }) is { OldHash: null, OldBackup: null } back && back == into,
            "physics save history: a record written before re-saves had rows still reads");
    }

    private static void ResaveUndoRestoresFromTheCopy(string testRoot)
    {
        const string name = "Resave Undo";
        var folder = BuilderMod(testRoot, name);
        var cache = ResaveCache(testRoot, name);
        var (_, _, edit) = Resave(folder, [4, 5], KeepIn(cache));
        PhysicsModService.UndoOwnerEdit(folder, edit!, Path.Combine(cache, ModBackupStore.FolderName));
        Require(BodyMapped(folder) == FirstBody && File.ReadAllBytes(InMod(folder, FirstBody)).SequenceEqual(new byte[] { 1, 2, 3 }),
            "physics re-save undo: the replaced file comes back from its copy, mapped again");
        Require(File.Exists(InMod(folder, SecondBody)) && File.ReadAllBytes(InMod(folder, SecondBody)).SequenceEqual(new byte[] { 4, 5 }),
            "physics re-save undo: the save's own file stays on disk, unmapped, so its number isn't used again");
        var (third, _, next) = Resave(folder, [6], KeepIn(cache));
        Require(third == ThirdBody && BodyMapped(folder) == ThirdBody && !File.Exists(InMod(folder, SecondBody)) && !File.Exists(InMod(folder, FirstBody)) &&
                next is { OldRelative: FirstBody, NewRelative: ThirdBody },
            $"physics re-save undo: the next save takes the next number and sweeps the file the undo left (got {third})");
    }

    private static void ResaveHistoryUndoesTwoSavesNewestFirst(string testRoot)
    {
        const string name = "Resave Chain";
        var folder = BuilderMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var cache = ResaveCache(testRoot, name);
        var backups = Path.Combine(cache, ModBackupStore.FolderName);
        var log = new HistoryLog(null);
        var (_, _, first) = Resave(folder, [4, 5], KeepIn(cache));
        var firstRow = log.Add(HistoryEntries.Physics(first!, root, name, HistoryImport.HashFile, At));
        var (_, _, second) = Resave(folder, [6, 7], KeepIn(cache));
        var secondRow = log.Add(HistoryEntries.Physics(second!, root, name, HistoryImport.HashFile, At.AddMinutes(1)));
        // As the plugin's check: the copy in the cache by its hash, else where the save put it.
        bool BackupExists(HistoryEntry entry, HistoryFile file) =>
            file.BackupPath.Length > 0 && (File.Exists(Path.Combine(backups, file.BeforeHash)) || File.Exists(file.BackupPath));
        var undone = new List<string>();
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.Physics] = HistoryUndoer(root, undone, backups) },
            HistoryImport.HashFile, BackupExists);
        Require(undo.Plan(secondRow.Id).Verdict == HistoryVerdict.Ready, "physics re-save history: the newest re-save undoes on its own");
        var plan = undo.Plan(firstRow.Id);
        Require(plan.Verdict == HistoryVerdict.NeedsChain && plan.Operations.Select(op => op.Entry.Id).SequenceEqual([secondRow.Id, firstRow.Id]),
            $"physics re-save history: undoing the older re-save needs the newer one undone first (got {plan.Verdict})");
        var alone = undo.RunAsync(plan, undoChain: false, overwriteChanged: false, CancellationToken.None).GetAwaiter().GetResult();
        Require(alone.Stopped is not null && alone.Undone == 0 && BodyMapped(folder) == ThirdBody,
            "physics re-save history: the older row alone isn't undone without the chain");
        var result = undo.RunAsync(plan, undoChain: true, overwriteChanged: false, CancellationToken.None).GetAwaiter().GetResult();
        Require(result.Stopped is null && result.Undone == 2 && undone.SequenceEqual([ThirdBody, SecondBody]) &&
                log.Entries.All(entry => entry.State == HistoryState.Undone),
            $"physics re-save history: both re-saves are undone, newest first, and marked (got {result.Stopped ?? "no stop"})");
        Require(BodyMapped(folder) == FirstBody && File.ReadAllBytes(InMod(folder, FirstBody)).SequenceEqual(new byte[] { 1, 2, 3 }) &&
                File.Exists(InMod(folder, SecondBody)) && File.Exists(InMod(folder, ThirdBody)),
            "physics re-save history: the first version is mapped again, and the saves' numbered files stay unmapped");
    }

    private static void ResaveUndoWithoutItsCopy(string testRoot)
    {
        const string name = "Resave No Copy";
        var folder = BuilderMod(testRoot, name);
        var cache = ResaveCache(testRoot, name);
        var backups = Path.Combine(cache, ModBackupStore.FolderName);
        var (_, _, edit) = Resave(folder, [4, 5], KeepIn(cache));
        var meta = File.ReadAllBytes(Path.Combine(folder, "meta.json"));
        File.Delete(edit!.OldBackup!);
        var refusal = Refusal(() => PhysicsModService.UndoOwnerEdit(folder, edit, backups));
        Require(refusal is not null && File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta) &&
                !File.Exists(InMod(folder, FirstBody)),
            $"physics re-save undo: with its copy gone the undo refuses and changes nothing (got {refusal ?? "no refusal"})");
        File.WriteAllBytes(edit.OldBackup!, [9, 9]);
        refusal = Refusal(() => PhysicsModService.UndoOwnerEdit(folder, edit, backups));
        Require(refusal is not null && File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta) &&
                !File.Exists(InMod(folder, FirstBody)),
            $"physics re-save undo: a copy with other bytes doesn't count (got {refusal ?? "no refusal"})");
        // The old file is there with its bytes again: nothing needs the copy.
        File.WriteAllBytes(InMod(folder, FirstBody), [1, 2, 3]);
        refusal = Refusal(() => PhysicsModService.UndoOwnerEdit(folder, edit, backups));
        Require(refusal is null && BodyMapped(folder) == FirstBody && File.ReadAllBytes(InMod(folder, FirstBody)).SequenceEqual(new byte[] { 1, 2, 3 }),
            $"physics re-save undo: an old file that is there with its bytes needs no copy (got {refusal ?? "no refusal"})");
    }

    private static void ResaveCopyLookup(string testRoot)
    {
        var current = Path.Combine(testRoot, "PhysicsResaveLookup", "current");
        var recordedFolder = Path.Combine(testRoot, "PhysicsResaveLookup", "recorded");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(recordedFolder);
        byte[] bytes = [1, 2, 3];
        var hash = Hash(bytes);
        var inCurrent = Path.Combine(current, hash);
        var recorded = Path.Combine(recordedFolder, hash);
        File.WriteAllBytes(inCurrent, bytes);
        File.WriteAllBytes(recorded, bytes);
        Require(PhysicsModService.FindBackup(hash, current, recorded) is { } found && found.Path == inCurrent && found.Bytes.SequenceEqual(bytes),
            "physics re-save copy: the copy in the cache as it is now comes first");
        File.WriteAllBytes(inCurrent, [9]);
        Require(PhysicsModService.FindBackup(hash, current, recorded)?.Path == recorded,
            "physics re-save copy: a copy in the cache with other bytes is passed over for the recorded one");
        File.Delete(inCurrent);
        Require(PhysicsModService.FindBackup(hash, current, recorded)?.Path == recorded && PhysicsModService.FindBackup(hash, null, recorded)?.Path == recorded,
            "physics re-save copy: without one in the cache, the recorded copy is used");
        File.WriteAllBytes(recorded, [9]);
        Require(PhysicsModService.FindBackup(hash, current, recorded) is null, "physics re-save copy: no copy with the file's bytes gives none");
    }

    /// <summary> Adds a single-choice group to the builder mod whose one option maps the body physics to <paramref name="relative"/>. </summary>
    private static void AddBodyOption(string folder, string groupId, string optionId, string relative)
    {
        var path = Path.Combine(folder, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        if (meta["Groups"] is not JsonArray groups)
            meta["Groups"] = groups = new JsonArray();
        groups.Add(new JsonObject
        {
            ["Id"] = groupId, ["Name"] = "Style " + groups.Count, ["Type"] = "Single",
            ["Options"] = new JsonArray(new JsonObject
            {
                ["Id"] = optionId, ["Name"] = "Kept", ["Files"] = new JsonObject { [BodyGame] = relative.Replace('/', '\\') },
                ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
            }),
        });
        File.WriteAllText(path, meta.ToJsonString());
    }

    private static void ResaveNumbersPastTheFloor(string testRoot)
    {
        var folder = BuilderMod(testRoot, "Resave Floor");
        Resave(folder, [4], null);
        var (third, _, _) = Resave(folder, [5], null);
        var (next, _, _) = Resave(folder, [6], null, floor: 4);
        Require(third == ThirdBody && next == "physics/phy_c0801b0001.5.phyb" && BodyMapped(folder) == next &&
                PhysicsModService.FileNumber(ModFileKind.Physics, next) == 5 && PhysicsModService.FileNumber(ModFileKind.Physics, "physics/notes.phyb") == 0,
            $"physics re-save: the next number is past both the files on disk and the highest one written before (got {next})");
    }

    private static void ResaveUndoThenCleanUpNeverReusesANumber(string testRoot)
    {
        const string name = "Resave Clean Up";
        var folder = BuilderMod(testRoot, name);
        var cache = ResaveCache(testRoot, name);
        // As the builder keeps it in its settings: the highest number a save wrote.
        var last = 1;
        var written = new List<string> { FirstBody };
        var (saved, _, edit) = Resave(folder, [4, 5], KeepIn(cache), last);
        written.Add(saved);
        last = PhysicsModService.FileNumber(ModFileKind.Physics, saved);
        PhysicsModService.UndoOwnerEdit(folder, edit!, Path.Combine(cache, ModBackupStore.FolderName));
        // The Mod Browser's check then removes the file the undo left, unused.
        File.Delete(InMod(folder, saved));
        var (again, _, _) = Resave(folder, [6, 7], KeepIn(cache), last);
        written.Add(again);
        Require(saved == SecondBody && again == ThirdBody && written.Distinct(StringComparer.OrdinalIgnoreCase).Count() == written.Count &&
                BodyMapped(folder) == ThirdBody,
            $"physics re-save: save, undo, a clean-up of the left file, save: no number is written twice (got {string.Join(", ", written)})");
    }

    private static void ResaveOldFileAnotherOptionKeeps(string testRoot)
    {
        const string name = "Resave Kept Old";
        var folder = BuilderMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        AddBodyOption(folder, "5f2a8c41-93d7-4e06-b1c8-7a4e60d2f935", "c8e1b730-4f5a-42d9-8e63-1d9b7f0a2c46", FirstBody);
        var (_, _, edit) = Resave(folder, [4, 5], KeepIn(ResaveCache(testRoot, name)));
        var row = HistoryEntries.Physics(edit!, root, name, HistoryImport.HashFile, At);
        var old = row.Files.ElementAtOrDefault(1);
        Require(File.Exists(InMod(folder, FirstBody)) && old is not null && old.RelativePath == FirstBody && old.BeforeHash == Hash([1, 2, 3]) &&
                old.AfterHash == old.BeforeHash && old.BackupPath.Length == 0,
            "physics re-save row: an old file another option keeps is listed unchanged, without its copy");
        // Its copy gone, the undo still only maps the old file again.
        var log = new HistoryLog(null);
        var added = log.Add(row);
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.Physics] = HistoryUndoer(root) },
            HistoryImport.HashFile, (_, file) => file.BackupPath.Length == 0);
        var plan = undo.Plan(added.Id);
        var result = undo.RunAsync(plan, undoChain: false, overwriteChanged: false, CancellationToken.None).GetAwaiter().GetResult();
        Require(plan.Verdict == HistoryVerdict.Ready && result.Stopped is null && BodyMapped(folder) == FirstBody,
            $"physics re-save history: an undo that only maps the kept file again needs no copy (got {plan.Verdict}, {result.Stopped ?? "no stop"})");
    }

    private static void ResaveSweepKeepsAFileAnOptionMaps(string testRoot)
    {
        var folder = BuilderMod(testRoot, "Resave Sweep Option");
        const string optional = "physics/phy_c0801b0001.7.phyb";
        File.WriteAllBytes(InMod(folder, optional), [7]);
        AddBodyOption(folder, "e4b29d06-71c3-4a58-9f2e-38c0a6d1b597", "0a7f3e92-c815-4d6b-a4f0-6b2d91e8c3a7", optional);
        var (next, _, _) = Resave(folder, [4, 5], null);
        Require(next == "physics/phy_c0801b0001.8.phyb" && File.Exists(InMod(folder, optional)) && !File.Exists(InMod(folder, FirstBody)),
            $"physics re-save: a numbered file a group's option maps stays through the sweep (got {next})");
    }

    private static void ResaveUndoOverAChangedOldFile(string testRoot)
    {
        const string name = "Resave Changed Old";
        var folder = BuilderMod(testRoot, name);
        var cache = ResaveCache(testRoot, name);
        var (_, _, edit) = Resave(folder, [4, 5], KeepIn(cache));
        // Something wrote other bytes where the old file was; the history keeps a copy of them before it overwrites.
        File.WriteAllBytes(InMod(folder, FirstBody), [9, 9]);
        PhysicsModService.UndoOwnerEdit(folder, edit!, Path.Combine(cache, ModBackupStore.FolderName));
        Require(BodyMapped(folder) == FirstBody && File.ReadAllBytes(InMod(folder, FirstBody)).SequenceEqual(new byte[] { 1, 2, 3 }),
            "physics re-save undo: an old file holding other bytes gets the copy's bytes back");
    }

    private static string? HistoryRefusal(Func<Task> call)
    {
        try { call().GetAwaiter().GetResult(); }
        catch (Exception e) { return e.Message; }
        return null;
    }

    private static void HistoryRowListsTheNewAndOldFiles(string testRoot)
    {
        const string name = "History Row";
        var folder = OwnerMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var edit = PhysicsModService.WriteIntoOwner(folder, name, HairGame, OldFile, [7, 8, 9, 10]);
        var row = HistoryEntries.Physics(edit, root, "Hair Mod", HistoryImport.HashFile, At);
        var added = row.Files[0];
        var old = row.Files.ElementAtOrDefault(1);
        Require(row is { Source: HistorySource.Physics, Label: HistoryEntries.PhysicsLabel, ModDirectory: name, ModName: "Hair Mod", Files.Count: 2 } &&
                added.FullPath == InMod(folder, edit.NewRelative) && added.GamePath == HairGame && added.BeforeHash.Length == 0 &&
                added.AfterHash == HistoryImport.HashFile(InMod(folder, edit.NewRelative)) && added.AfterHash.Length > 0,
            "physics save history: a save into a mod lists its new file, made by the save, with the file's hash");
        Require(old is not null && old.FullPath == InMod(folder, OldFile) && old.BeforeHash.Length > 0 && old.BeforeHash == old.AfterHash,
            "physics save history: the file the options pointed at before is listed unchanged");
        Require(HistoryEntries.PhysicsEditOf(row) is { } back && back.ModDirectory == name && back.GamePath == HairGame && back.OldRelative == OldFile &&
                back.NewRelative == edit.NewRelative && back.CreatedFile && back.Mappings is null &&
                HistoryEntries.PhysicsRecord(back) == row.Record,
            "physics save history: the row's record gives back the edit its undo takes");
        Require(HistoryEntries.PhysicsEditOf(new HistoryEntry { Record = "not json" }) is null,
            "physics save history: a record that can't be read gives no edit");
    }

    private static void HistoryUndoesTwoSavesNewestFirst(string testRoot)
    {
        const string name = "History Chain";
        var folder = OwnerMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var log = new HistoryLog(null);
        var first = PhysicsModService.WriteIntoOwner(folder, name, HairGame, OldFile, [7, 8, 9, 10]);
        var firstRow = log.Add(HistoryEntries.Physics(first, root, name, HistoryImport.HashFile, At));
        var second = PhysicsModService.WriteIntoOwner(folder, name, HairGame, first.NewRelative, [11, 12, 13, 14]);
        var secondRow = log.Add(HistoryEntries.Physics(second, root, name, HistoryImport.HashFile, At.AddMinutes(1)));
        var undone = new List<string>();
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.Physics] = HistoryUndoer(root, undone) },
            HistoryImport.HashFile, (_, _) => true);
        Require(undo.Plan(secondRow.Id).Verdict == HistoryVerdict.Ready,
            "physics save history: the newest save into a mod undoes on its own");
        var plan = undo.Plan(firstRow.Id);
        Require(plan.Verdict == HistoryVerdict.NeedsChain && plan.Operations.Select(op => op.Entry.Id).SequenceEqual([secondRow.Id, firstRow.Id]),
            $"physics save history: undoing an older save into the same file undoes the newer one first (got {plan.Verdict})");
        var result = undo.RunAsync(plan, undoChain: true, overwriteChanged: false, CancellationToken.None).GetAwaiter().GetResult();
        var mapped = Mapped(folder);
        Require(result.Stopped is null && result.Undone == 2 && undone.SequenceEqual([second.NewRelative, first.NewRelative]) &&
                log.Entries.All(entry => entry.State == HistoryState.Undone),
            $"physics save history: both saves are undone, newest first, and marked (got {result.Stopped ?? "no stop"})");
        Require(mapped.Default == OldFile && mapped.A == OldFile && mapped.B == OtherFile && mapped.C is null &&
                !File.Exists(InMod(folder, first.NewRelative)) && !File.Exists(InMod(folder, second.NewRelative)) && File.Exists(InMod(folder, OldFile)),
            $"physics save history: the mod maps its own file again and the saved files are gone (got {mapped})");
    }

    private static void HistoryRowReadsUndoneAfterTheWindowsUndo(string testRoot)
    {
        const string name = "History Window Undo";
        var folder = OwnerMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var log = new HistoryLog(null);
        var edit = PhysicsModService.WriteIntoOwner(folder, name, HairGame, OldFile, [7, 8, 9, 10]);
        var row = log.Add(HistoryEntries.Physics(edit, root, name, HistoryImport.HashFile, At));
        PhysicsModService.UndoOwnerEdit(folder, edit);
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.Physics] = HistoryUndoer(root) },
            HistoryImport.HashFile, (_, _) => true);
        Require(undo.Plan(row.Id).Verdict == HistoryVerdict.AlreadyUndone,
            "physics save history: a save the Physics window's Undo took back reads as undone");

        // A save whose file was there already changes nothing the row lists: the window's Undo marks it.
        const string kept = "History Window Undo Kept";
        var keptFolder = OwnerMod(testRoot, kept);
        byte[] bytes = [7, 8, 9, 10];
        var existing = InMod(keptFolder, HairSkeletonFiles.ContentPath(HairGame, bytes));
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllBytes(existing, bytes);
        var keptEdit = PhysicsModService.WriteIntoOwner(keptFolder, kept, HairGame, OldFile, bytes);
        var keptRow = log.Add(HistoryEntries.Physics(keptEdit, root, kept, HistoryImport.HashFile, At.AddMinutes(1)));
        PhysicsModService.UndoOwnerEdit(keptFolder, keptEdit);
        var plannedBefore = undo.Plan(keptRow.Id).Verdict;
        HistoryUndoers.MarkPhysicsUndone(log, keptEdit, At.AddMinutes(2));
        Require(!keptEdit.CreatedFile && plannedBefore == HistoryVerdict.Ready &&
                log.Entries.Single(entry => entry.Id == keptRow.Id) is { State: HistoryState.Undone } &&
                log.Entries.Single(entry => entry.Id == row.Id).State == HistoryState.Done,
            $"physics save history: the window's Undo marks its own row undone, and only that one (planned {plannedBefore})");
    }

    private static void HistoryUndoesAHairModSave(string testRoot)
    {
        const string name = "History Hair";
        var folder = HairModelMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var edit = PhysicsModService.WriteIntoHairMod(folder, name, HairGame, ModelFile, [7, 8, 9, 10]);
        var row = HistoryEntries.Physics(edit, root, "Hair Mod", HistoryImport.HashFile, At);
        Require(row.Files.Count == 2 && row.Files[0].RelativePath == edit.NewRelative && row.Files[1].RelativePath == OldFile,
            $"physics save history: a hair mod save lists its new file and the one an option mapped before (got {string.Join(", ", row.Files.Select(file => file.RelativePath))})");
        Require(HistoryEntries.PhysicsEditOf(row)?.Mappings is { Count: 2 } mappings && mappings.SequenceEqual(edit.Mappings!),
            "physics save history: the row's record keeps every mapping the save set");
        HistoryUndoer(root).UndoAsync(row, null, false, CancellationToken.None).GetAwaiter().GetResult();
        var mapped = Mapped(folder);
        Require(mapped.Default is null && mapped.A == OldFile && mapped.B is null && mapped.C is null && !File.Exists(InMod(folder, edit.NewRelative)),
            $"physics save history: the undo removes the added mapping and points the replaced one back (got {mapped})");
    }

    private static void HistoryUndoerRefusals(string testRoot)
    {
        const string name = "History Refusals";
        var folder = OwnerMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var edit = PhysicsModService.WriteIntoOwner(folder, name, HairGame, OldFile, [7, 8, 9, 10]);
        var row = HistoryEntries.Physics(edit, root, name, HistoryImport.HashFile, At);
        var damaged = HistoryEntries.Physics(edit, root, name, HistoryImport.HashFile, At);
        damaged.Record = "{";
        Require(HistoryRefusal(() => HistoryUndoer(root).CheckAsync(damaged, null, false, CancellationToken.None)) is not null,
            "physics save history: a row whose edit can't be read refuses");
        var busy = new PhysicsUndoer(_ => Task.FromResult<string?>(null), _ => throw new InvalidOperationException("undid"), () => "Wait for the Physics window to finish.");
        Require(HistoryRefusal(() => busy.CheckAsync(row, null, false, CancellationToken.None)) == "Wait for the Physics window to finish." &&
                HistoryRefusal(() => busy.UndoAsync(row, null, false, CancellationToken.None)) == "Wait for the Physics window to finish.",
            "physics save history: the undo refuses while the Physics window works, at the check and before writing");
        File.Delete(InMod(folder, OldFile));
        var meta = File.ReadAllBytes(Path.Combine(folder, "meta.json"));
        Require(HistoryRefusal(() => HistoryUndoer(root).CheckAsync(row, null, false, CancellationToken.None)) is null &&
                HistoryRefusal(() => HistoryUndoer(root).UndoAsync(row, null, false, CancellationToken.None)) is not null &&
                File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta),
            "physics save history: with the old file gone the check passes (an earlier step may bring it back) and the undo refuses, writing nothing");
    }

    /// <summary> Puts one file back with the bytes it had: a stand-in for a Mod Browser restore. </summary>
    private sealed class RestoreFileUndoer(string path, byte[] bytes) : IHistoryUndoer
    {
        public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token) => Task.CompletedTask;

        public Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
        {
            File.WriteAllBytes(path, bytes);
            return Task.CompletedTask;
        }
    }

    private static void HistoryUndoesAfterTheOldFilesDelete(string testRoot)
    {
        const string name = "History Old File Deleted";
        var folder = OwnerMod(testRoot, name);
        var root = Path.GetDirectoryName(folder)!;
        var old = InMod(folder, OldFile);
        var oldBytes = File.ReadAllBytes(old);
        var log = new HistoryLog(null);
        var edit = PhysicsModService.WriteIntoOwner(folder, name, HairGame, OldFile, [7, 8, 9, 10]);
        var row = log.Add(HistoryEntries.Physics(edit, root, name, HistoryImport.HashFile, At));
        // The Mod Browser's check then deletes the old file, unused once the save pointed away from it, as a row of its own.
        var deleted = log.Add(new HistoryEntry
        {
            Source = HistorySource.ModBrowser, Label = "Remove unused files", ModDirectory = name, ModName = name, At = At.AddMinutes(1),
            LastAt = At.AddMinutes(1), Record = Guid.NewGuid().ToString("N"), State = HistoryState.Done,
            Files = [new HistoryFile { ModDirectory = name, ModName = name, ModRoot = root, RelativePath = OldFile, BeforeHash = HistoryImport.HashFile(old) }],
        });
        File.Delete(old);
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer>
        {
            [HistorySource.Physics] = HistoryUndoer(root), [HistorySource.ModBrowser] = new RestoreFileUndoer(old, oldBytes),
        }, HistoryImport.HashFile, (_, _) => true);
        var plan = undo.Plan(row.Id);
        var result = undo.RunAsync(plan, undoChain: true, overwriteChanged: false, CancellationToken.None).GetAwaiter().GetResult();
        var mapped = Mapped(folder);
        Require(plan.Verdict == HistoryVerdict.NeedsChain && plan.Operations.Select(op => op.Entry.Id).SequenceEqual([deleted.Id, row.Id]) &&
                result.Stopped is null && result.Undone == 2 && mapped.Default == OldFile && mapped.A == OldFile,
            $"physics save history: a delete of the old file since is undone first, then the save (got {plan.Verdict}, {result.Stopped ?? "no stop"})");
    }

    private const string HairModelGame = "chara/human/c0801/obj/hair/h0123/model/c0801h0123_hir.mdl";
    internal const string ModelFile = "hair/long.mdl";

    private static void CheckHairModel()
    {
        var tree = new Dictionary<string, HashSet<string>>
        {
            [@"C:\mods\Hair Mod\hair\long.mdl"] = [HairModelGame],
            [@"C:\mods\Body Mod\body.mdl"] = ["chara/human/c0801/obj/body/b0001/model/c0801b0001_top.mdl"],
            [HairGame] = [HairGame],
        };
        Require(PhysicsSlots.HairModel(tree) == @"C:\mods\Hair Mod\hair\long.mdl",
            "physics hair save: the drawn hair model is the mod file serving a hair model path, whatever its skeleton ID");
        Require(PhysicsSlots.HairModel(new Dictionary<string, HashSet<string>> { [HairModelGame] = [HairModelGame] }) is null && PhysicsSlots.HairModel(null) is null,
            "physics hair save: a hair the game draws itself has no model file in a mod");
    }

    private static void CheckHairSaveTargets()
    {
        var hairMod = new PhysicsHairMod("Hair Mod", "Hair Mod", @"C:\mods\Hair Mod\hair\long.mdl");
        var game = new PhysicsLoadedFile(HairGame, HairGame, "game file", false, false, Slot: PhysicsSlot.Hair, HairMod: hairMod);
        var mine = new PhysicsLoadedFile(HairGame, HairMod, "IE Hair Physics", true, false, "IE Hair Physics", PhysicsSlot.Hair, "IE Hair Physics", HairMod: hairMod);
        var other = new PhysicsLoadedFile(HairGame, HairMod, "Hair Mod", false, false, Slot: PhysicsSlot.Hair, Owner: "Hair Mod", HairMod: hairMod);
        Require(PhysicsSlots.HairSave(other, mapped: true, HairMod) == HairSaveTarget.Owner && PhysicsSlots.HairSave(other, mapped: false, HairMod) == HairSaveTarget.None,
            "physics hair save: physics from a mod goes into that mod while it maps the file, and nowhere else");
        Require(PhysicsSlots.HairSave(other, mapped: true, HairGame) == HairSaveTarget.None && PhysicsSlots.HairSaveProblem(other, true, HairGame).Length > 0,
            "physics hair save: a document from another file than the mod's isn't saved over it, and says why");
        Require(PhysicsSlots.HairSave(game, true, HairGame) == HairSaveTarget.HairMod && PhysicsSlots.HairSave(mine, true, "") == HairSaveTarget.HairMod,
            "physics hair save: the game's physics, or a builder mod's, goes into the hair model's mod");
        Require(PhysicsSlots.HairSave(game, false, HairGame) == HairSaveTarget.None,
            "physics hair save: a hair model's mod that no longer uses the model in any option isn't offered");
        Require(PhysicsSlots.HairSave(game with { HairMod = null }, true, HairGame) == HairSaveTarget.None &&
                PhysicsSlots.HairSave(game with { Preview = true }, true, HairGame) == HairSaveTarget.None &&
                PhysicsSlots.HairSave(game with { Problem = "unreadable" }, true, HairGame) == HairSaveTarget.None,
            "physics hair save: a hair from no mod, the preview or an unreadable file has nowhere to go");
        var reasons = new[]
        {
            PhysicsSlots.HairSaveProblem(game with { HairMod = null }, false, HairGame), PhysicsSlots.HairSaveProblem(other, false, HairMod),
            PhysicsSlots.HairSaveProblem(other, true, HairGame), PhysicsSlots.HairSaveProblem(game with { Preview = true }, false, HairGame),
            PhysicsSlots.HairSaveProblem(game, false, HairGame),
        };
        Require(reasons.All(reason => reason.Length > 0) && reasons.Distinct().Count() == reasons.Length,
            $"physics hair save: each way to have nowhere to go gives its own reason (got {string.Join(" | ", reasons)})");
        Require(PhysicsSlots.SameHairMod(hairMod, hairMod with { Directory = "HAIR MOD", Model = hairMod.Model.Replace('\\', '/').ToUpperInvariant() }) &&
                !PhysicsSlots.SameHairMod(hairMod, hairMod with { Directory = "Other Mod" }) &&
                !PhysicsSlots.SameHairMod(hairMod, hairMod with { Model = @"C:\mods\Hair Mod\hair\short.mdl" }),
            "physics hair save: only the mod and model the popup offered, whatever the case and slashes");
    }

    /// <summary>
    /// "Hair Mod" whose default option and option A use the hair model hair\long.mdl, option A also mapping the hair's physics to
    /// hair\old.phyb; option B uses another model, option C nothing.
    /// </summary>
    internal static string HairModelMod(string testRoot, string name)
    {
        var folder = Path.Combine(testRoot, "PhysicsIntoHairMod", name);
        Directory.CreateDirectory(Path.Combine(folder, "hair"));
        File.WriteAllBytes(Path.Combine(folder, "hair", "long.mdl"), [5, 5, 5]);
        File.WriteAllBytes(Path.Combine(folder, "hair", "old.phyb"), [1, 1, 1]);
        JsonObject Option(string id, string option, JsonObject files) => new()
        {
            ["Id"] = id, ["Name"] = option, ["Files"] = files, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        };
        var meta = new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = "7e2c9a14-5b83-4f06-9d1e-a36b0c8f2d57",
            ["Name"] = "Hair Mod",
            ["DefaultData"] = new JsonObject
            {
                ["Files"] = new JsonObject { [HairModelGame] = @"hair\long.mdl" }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
            },
            ["Groups"] = new JsonArray(new JsonObject
            {
                ["Id"] = "b4d07e39-2c61-4a85-8f13-6e9a0d5c27b1",
                ["Name"] = "Style",
                ["Type"] = "Single",
                ["Options"] = new JsonArray(
                    Option("1f8a3c62-d70e-4b94-a5c3-09e7b2d4f816", "A", new JsonObject { [HairModelGame] = @"hair\long.mdl", [HairGame] = @"hair\old.phyb" }),
                    Option("c93e5b07-4a2d-41f8-b6e0-7d1c8a3f5e92", "B", new JsonObject { [HairModelGame] = @"hair\short.mdl" }),
                    Option("6a0d2f85-e39b-4c71-9b46-f2c5a8e01d37", "C", new JsonObject())),
            }),
        };
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta.ToJsonString());
        return folder;
    }

    private static void HairModSaveAddsAndRepoints(string testRoot)
    {
        var folder = HairModelMod(testRoot, "AddAndRepoint");
        byte[] bytes = [7, 8, 9, 10];
        var edit = PhysicsModService.WriteIntoHairMod(folder, "Hair Mod", HairGame, ModelFile, bytes);
        var mapped = Mapped(folder);
        Require(mapped.Default == edit.NewRelative && mapped.A == edit.NewRelative && mapped.B is null && mapped.C is null,
            $"physics hair save: every option with the hair model maps the new physics, added or in place of its own; the others stay (got {mapped})");
        Require(File.ReadAllBytes(InMod(folder, edit.NewRelative)).SequenceEqual(bytes) && File.Exists(InMod(folder, OldFile)) && edit.CreatedFile &&
                edit.Mappings is { Count: 2 },
            "physics hair save: the new file holds the saved bytes, the old one stays, and both mappings are recorded");
        PhysicsModService.UndoOwnerEdit(folder, edit);
        mapped = Mapped(folder);
        Require(mapped.Default is null && mapped.A == OldFile && mapped.B is null && mapped.C is null,
            $"physics hair save: the undo removes the added mapping and points the replaced one back (got {mapped})");
        Require(!File.Exists(InMod(folder, edit.NewRelative)) && !Directory.Exists(Path.Combine(folder, "chara")),
            "physics hair save: the undo deletes the new file and the folders it made");
    }

    private static void HairModSaveRefusesAnUnmappedModel(string testRoot)
    {
        var folder = HairModelMod(testRoot, "Unmapped");
        var meta = File.ReadAllBytes(Path.Combine(folder, "meta.json"));
        var refusal = Refusal(() => PhysicsModService.WriteIntoHairMod(folder, "Hair Mod", HairGame, "hair/gone.mdl", [7, 8, 9, 10]));
        Require(refusal is not null && File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta) &&
                !Directory.Exists(Path.Combine(folder, "chara")),
            $"physics hair save: a model no option uses is refused, and nothing is written (got {refusal ?? "no refusal"})");
    }

    private static void HairModUndoWithOldFileGone(string testRoot)
    {
        var folder = HairModelMod(testRoot, "UndoGone");
        var edit = PhysicsModService.WriteIntoHairMod(folder, "Hair Mod", HairGame, ModelFile, [7, 8, 9, 10]);
        File.Delete(InMod(folder, OldFile));
        var meta = File.ReadAllBytes(Path.Combine(folder, "meta.json"));
        var refusal = Refusal(() => PhysicsModService.UndoOwnerEdit(folder, edit));
        Require(refusal is not null && File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta),
            $"physics hair save: an undo whose replaced file is gone changes nothing (got {refusal ?? "no refusal"})");
    }

    /// <summary> An older mod's group and options have no Id: they are saved into and undone like the others, also once Penumbra gave them Ids. </summary>
    private static void HairModWithoutIds(string testRoot)
    {
        foreach (var idsLater in new[] { false, true })
        {
            var folder = HairModelMod(testRoot, idsLater ? "NoIdsLater" : "NoIds");
            var metaPath = Path.Combine(folder, "meta.json");
            var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
            var group = meta["Groups"]![0]!.AsObject();
            var ids = new List<JsonNode?> { group["Id"]!.DeepClone() };
            group.Remove("Id");
            foreach (var option in group["Options"]!.AsArray())
            {
                ids.Add(option!["Id"]!.DeepClone());
                option.AsObject().Remove("Id");
            }
            // Only option A has the model, so the save has nowhere else to go.
            meta["DefaultData"]!["Files"] = new JsonObject();
            File.WriteAllText(metaPath, meta.ToJsonString());

            Require(PhysicsModService.HairMaps(folder, ModelFile) && !PhysicsModService.HairMaps(folder, "hair/gone.mdl"),
                "physics hair save: a mod whose options have no Id is offered when one has the hair model");
            var edit = PhysicsModService.WriteIntoHairMod(folder, "Hair Mod", HairGame, ModelFile, [7, 8, 9, 10]);
            var mapped = Mapped(folder);
            Require(mapped.Default is null && mapped.A == edit.NewRelative && mapped.B is null && mapped.C is null,
                $"physics hair save: an option without an Id maps the new physics (got {mapped})");
            if (idsLater)
            {
                meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
                meta["Groups"]![0]!["Id"] = ids[0];
                for (var o = 0; o < 3; o++)
                    meta["Groups"]![0]!["Options"]![o]!["Id"] = ids[o + 1];
                File.WriteAllText(metaPath, meta.ToJsonString());
            }
            PhysicsModService.UndoOwnerEdit(folder, edit);
            mapped = Mapped(folder);
            Require(mapped.Default is null && mapped.A == OldFile && mapped.B is null && mapped.C is null && !File.Exists(InMod(folder, edit.NewRelative)),
                $"physics hair save: the undo finds an option saved without an Id{(idsLater ? " that has one now" : "")} (got {mapped})");
        }
    }

    internal const string OldFile = "hair/old.phyb";
    private const string OtherFile = "hair/other.phyb";

    /// <summary>
    /// "Hair Mod" in a folder of its own: the default option and option A map the hair to hair\old.phyb, option B
    /// to hair\other.phyb, option C maps nothing.
    /// </summary>
    internal static string OwnerMod(string testRoot, string name)
    {
        var folder = Path.Combine(testRoot, "PhysicsIntoOwner", name);
        Directory.CreateDirectory(Path.Combine(folder, "hair"));
        File.WriteAllBytes(Path.Combine(folder, "hair", "old.phyb"), [1, 1, 1]);
        File.WriteAllBytes(Path.Combine(folder, "hair", "other.phyb"), [2, 2, 2]);
        JsonObject Option(string id, string option, string? file) => new()
        {
            ["Id"] = id, ["Name"] = option,
            ["Files"] = file is null ? new JsonObject() : new JsonObject { [HairGame] = file.Replace('/', '\\') },
            ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        };
        var meta = new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = "c41e7a52-9b3d-4f60-8e21-5d7a0b9c3f18",
            ["Name"] = "Hair Mod",
            ["DefaultData"] = new JsonObject
            {
                ["Files"] = new JsonObject { [HairGame] = OldFile.Replace('/', '\\') }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
            },
            ["Groups"] = new JsonArray(new JsonObject
            {
                ["Id"] = "2a9f6d13-48e5-4c7b-b0a2-71e3c95d84f6",
                ["Name"] = "Style",
                ["Type"] = "Single",
                ["Options"] = new JsonArray(
                    Option("e7b05c2d-3a14-49f8-9d61-0c8a4f2e7b35", "A", OldFile),
                    Option("5d3c81f9-6e27-4ab0-83f5-b19e0d4a6c72", "B", OtherFile),
                    Option("9f14a6e3-d250-47cb-a8e9-3b6c7d0f2154", "C", null)),
            }),
        };
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta.ToJsonString());
        return folder;
    }

    /// <summary> What the default option and options A, B and C map the hair to, with forward slashes. </summary>
    private static (string? Default, string? A, string? B, string? C) Mapped(string folder)
    {
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))!;
        string? Of(JsonNode? container) => container?["Files"]?[HairGame]?.GetValue<string>().Replace('\\', '/');
        var options = meta["Groups"]![0]!["Options"]!.AsArray();
        return (Of(meta["DefaultData"]), Of(options[0]), Of(options[1]), Of(options[2]));
    }

    private static string InMod(string folder, string relative) => Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string? Refusal(Action action)
    {
        try { action(); }
        catch (IOException e) { return e.Message; }
        return null;
    }

    private static void RepointsEveryContainerUsingTheFile(string testRoot)
    {
        var folder = OwnerMod(testRoot, "Repoint");
        Require(PhysicsModService.OwnerMaps(folder, HairGame, OldFile) && PhysicsModService.OwnerMaps(folder, HairGame.ToUpperInvariant(), @"hair\OLD.phyb") &&
                !PhysicsModService.OwnerMaps(folder, HairGame, "hair/gone.phyb"),
            "physics into owner: a mod maps the game path to the file in some option, whatever the slashes and case");
        byte[] bytes = [7, 8, 9, 10];
        var edit = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, bytes);
        var mapped = Mapped(folder);
        Require(Regex.IsMatch(edit.NewRelative, @"^chara/human/c0801/skeleton/hair/h3918/phy_c0801h3918\.[0-9a-f]{8}\.phyb$") &&
                edit.OldRelative == OldFile && edit.ModDirectory == "Hair Mod" && edit.GamePath == HairGame,
            $"physics into owner: the new file is named after its content in the game path's folder (got {edit.NewRelative})");
        Require(mapped.Default == edit.NewRelative && mapped.A == edit.NewRelative && mapped.B == OtherFile && mapped.C is null,
            $"physics into owner: every option mapping the old file maps the new one, the others stay (got {mapped})");
        Require(File.Exists(InMod(folder, OldFile)) && File.Exists(InMod(folder, edit.NewRelative)) &&
                File.ReadAllBytes(InMod(folder, edit.NewRelative)).SequenceEqual(bytes),
            "physics into owner: the new file holds the saved bytes, and the old file stays");
    }

    private static void RefusesAChangedMod(string testRoot)
    {
        var folder = OwnerMod(testRoot, "Changed");
        var meta = File.ReadAllBytes(Path.Combine(folder, "meta.json"));
        var refusal = Refusal(() => PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, "hair/gone.phyb", [7, 8, 9, 10]));
        Require(refusal is not null && File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta) &&
                !Directory.Exists(Path.Combine(folder, "chara")),
            $"physics into owner: a file the mod no longer maps is refused, and nothing is written (got {refusal ?? "no refusal"})");
    }

    private static void UndoRestoresTheOldFile(string testRoot)
    {
        var folder = OwnerMod(testRoot, "Undo");
        var edit = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, [7, 8, 9, 10]);
        PhysicsModService.UndoOwnerEdit(folder, edit);
        var mapped = Mapped(folder);
        Require(mapped.Default == OldFile && mapped.A == OldFile && mapped.B == OtherFile && mapped.C is null,
            $"physics into owner: the undo points the options back at the old file (got {mapped})");
        Require(edit.CreatedFile && !File.Exists(InMod(folder, edit.NewRelative)) && File.Exists(InMod(folder, OldFile)),
            "physics into owner: the undo deletes the new file nothing maps any more");
        Require(!Directory.Exists(Path.Combine(folder, "chara")) && Directory.Exists(folder),
            "physics into owner: the undo leaves no empty folders the save made, and keeps the mod's folder");
    }

    private static void WriteFailureLeavesNoNewFile(string testRoot)
    {
        var folder = OwnerMod(testRoot, "WriteFails");
        var meta = Path.Combine(folder, "meta.json");
        // A read-only meta.json can't be replaced, so the save fails after writing the new file.
        File.SetAttributes(meta, File.GetAttributes(meta) | FileAttributes.ReadOnly);
        Exception? failure = null;
        try { PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, [7, 8, 9, 10]); }
        catch (Exception e) { failure = e; }
        finally { File.SetAttributes(meta, File.GetAttributes(meta) & ~FileAttributes.ReadOnly); }
        Require(failure is not null && !Directory.Exists(Path.Combine(folder, "chara")) && Mapped(folder).Default == OldFile,
            $"physics into owner: a save whose meta.json can't be written leaves no new file or folder (got {failure?.GetType().Name ?? "no failure"})");
    }

    private static void RepointsCombiningAndSecondGroups(string testRoot)
    {
        const string otherHair = "chara/human/c0801/skeleton/hair/h3919/phy_c0801h3919.phyb";
        var folder = Path.Combine(testRoot, "PhysicsIntoOwner", "Groups");
        Directory.CreateDirectory(Path.Combine(folder, "hair"));
        File.WriteAllBytes(Path.Combine(folder, "hair", "old.phyb"), [1, 1, 1]);
        JsonObject Files(string gamePath, string file) => new() { [gamePath] = file };
        var meta = new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = "8d26f1a4-5c3e-4b97-a0d8-e41f7c96b2a5",
            ["Name"] = "Hair Mod",
            // Stored with a leading slash and another case: still the same file.
            ["DefaultData"] = new JsonObject { ["Files"] = Files(HairGame, @"\HAIR\Old.phyb"), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() },
            ["Groups"] = new JsonArray(
                new JsonObject
                {
                    ["Id"] = "61c9e0b3-7a42-4d15-9f83-2b5e8a07c4d6", ["Name"] = "Style", ["Type"] = "Single",
                    ["Options"] = new JsonArray(
                        new JsonObject { ["Id"] = "a3f75d28-1e96-4c0b-b7d4-90c2e6f1a853", ["Name"] = "X", ["Files"] = Files(HairGame, @"hair\old.phyb") },
                        // The same file under another game path stays as it is.
                        new JsonObject { ["Id"] = "4e08b6c1-d93a-47f2-8c5e-1b7a3f60d924", ["Name"] = "Y", ["Files"] = Files(otherHair, @"hair\old.phyb") }),
                },
                new JsonObject
                {
                    ["Id"] = "c5b21e97-4f06-4a8d-93e1-7d0f2a6c58b4", ["Name"] = "Extras", ["Type"] = "Combining",
                    ["Options"] = new JsonArray(new JsonObject { ["Id"] = "0d7e4a35-b81c-4f69-a2e0-5c93f17b6d48", ["Name"] = "Long" }),
                    ["Containers"] = new JsonArray(
                        new JsonObject { ["Files"] = Files(HairGame, "hair/old.phyb") },
                        new JsonObject { ["Files"] = Files(HairGame, @"hair\other.phyb") }),
                }),
        };
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta.ToJsonString());
        var edit = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, [7, 8, 9, 10]);
        var written = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))!;
        string? Of(JsonNode? container, string gamePath) => container?["Files"]?[gamePath]?.GetValue<string>().Replace('\\', '/');
        var style = written["Groups"]![0]!["Options"]!.AsArray();
        var containers = written["Groups"]![1]!["Containers"]!.AsArray();
        Require(Of(written["DefaultData"], HairGame) == edit.NewRelative && Of(style[0], HairGame) == edit.NewRelative && Of(containers[0], HairGame) == edit.NewRelative,
            "physics into owner: the default data, another group's option and a combining group's container are all repointed, a stored leading slash or case included");
        Require(Of(style[1], otherHair) == OldFile && Of(containers[1], HairGame) == OtherFile,
            "physics into owner: the same file under another game path, and a container mapping another file, stay as they are");
    }

    private static void UndoKeepsAFileThatWasThere(string testRoot)
    {
        var folder = OwnerMod(testRoot, "UndoKeeps");
        byte[] bytes = [7, 8, 9, 10];
        var existing = InMod(folder, HairSkeletonFiles.ContentPath(HairGame, bytes));
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllBytes(existing, bytes);
        var edit = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, bytes);
        PhysicsModService.UndoOwnerEdit(folder, edit);
        var mapped = Mapped(folder);
        Require(!edit.CreatedFile && File.Exists(existing) && mapped.Default == OldFile && mapped.A == OldFile && mapped.B == OtherFile,
            $"physics into owner: the undo keeps a file that was there before the save (got {mapped})");
    }

    private static void UndoWithOldFileGone(string testRoot)
    {
        var folder = OwnerMod(testRoot, "UndoGone");
        var edit = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, [7, 8, 9, 10]);
        File.Delete(InMod(folder, OldFile));
        var meta = File.ReadAllBytes(Path.Combine(folder, "meta.json"));
        var refusal = Refusal(() => PhysicsModService.UndoOwnerEdit(folder, edit));
        Require(refusal is not null && File.ReadAllBytes(Path.Combine(folder, "meta.json")).SequenceEqual(meta) &&
                File.Exists(InMod(folder, edit.NewRelative)),
            $"physics into owner: an undo without the old file changes nothing (got {refusal ?? "no refusal"})");
    }

    private static void SwapOnlyOffersNoInto(string testRoot)
    {
        var folder = Path.Combine(testRoot, "PhysicsIntoOwner", "Swap");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = "3b8e2f70-c615-4d9a-a4e7-6f02d81b5c93",
            ["Name"] = "Hair Mod",
            ["DefaultData"] = new JsonObject
            {
                ["Files"] = new JsonObject(),
                ["FileSwaps"] = new JsonObject { [HairGame] = "chara/human/c0801/skeleton/hair/h0001/phy_c0801h0001.phyb" },
                ["Manipulations"] = new JsonArray(),
            },
            ["Groups"] = new JsonArray(),
        }.ToJsonString());
        Require(!PhysicsModService.OwnerMaps(folder, HairGame, "chara/human/c0801/skeleton/hair/h0001/phy_c0801h0001.phyb"),
            "physics into owner: a mod that only swaps the file doesn't offer saving into it");
    }

    private static void IntoOfferedOnlyForOtherMods()
    {
        var game = new PhysicsLoadedFile(HairGame, HairGame, "game file", false, false, Slot: PhysicsSlot.Hair);
        var mine = new PhysicsLoadedFile(HairGame, HairMod, "IE Hair Physics", true, false, "IE Hair Physics", PhysicsSlot.Hair, "IE Hair Physics");
        var other = new PhysicsLoadedFile(HairGame, HairMod, "Hair Mod", false, false, Slot: PhysicsSlot.Hair, Owner: "Hair Mod");
        Require(!PhysicsSlots.CanSaveIntoOwner(game) && !PhysicsSlots.CanSaveIntoOwner(mine) && PhysicsSlots.CanSaveIntoOwner(other),
            "physics files: saving into the mod is offered for another mod's file, not a game file or your own mod's");
    }

    private static void IntoOfferedOnlyForTheDocumentsFile()
    {
        var loaded = new PhysicsLoadedFile(HairGame, HairMod, "Hair Mod", false, false, Slot: PhysicsSlot.Hair, Owner: "Hair Mod");
        Require(PhysicsSlots.IsDocumentSource(loaded, HairMod) && PhysicsSlots.IsDocumentSource(loaded, HairMod.ToUpperInvariant().Replace('\\', '/')),
            "physics files: saving into the mod is offered for the file the document came from, in another case or with other slashes");
        Require(!PhysicsSlots.IsDocumentSource(loaded, @"C:\mods\Hair Mod\chara\human\c0801\skeleton\hair\h3918\phy_c0801h3918.9e8d7c6b.phyb") &&
                !PhysicsSlots.IsDocumentSource(loaded, ""),
            "physics files: another file the slot loads now, or a document from no file, isn't offered");
    }

    private static void TwoIntoSavesThenUndo(string testRoot)
    {
        var folder = OwnerMod(testRoot, "TwoSaves");
        var first = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, OldFile, [7, 8, 9, 10]);
        var second = PhysicsModService.WriteIntoOwner(folder, "Hair Mod", HairGame, first.NewRelative, [11, 12, 13, 14]);
        PhysicsModService.UndoOwnerEdit(folder, second);
        var mapped = Mapped(folder);
        Require(second.OldRelative == first.NewRelative && mapped.Default == first.NewRelative && mapped.A == first.NewRelative &&
                mapped.B == OtherFile && mapped.C is null,
            $"physics into owner: undoing a second save points the options back at the first save's file (got {mapped})");
        Require(second.CreatedFile && !File.Exists(InMod(folder, second.NewRelative)) && File.Exists(InMod(folder, first.NewRelative)) &&
                File.Exists(InMod(folder, OldFile)),
            "physics into owner: the second save's file is gone, the first save's and the old file stay on disk");
    }

    private static void IntoGoesOnlyWhereThePopupSaid()
    {
        var offered = new PhysicsLoadedFile(HairGame, HairMod, "Hair Mod", false, false, Slot: PhysicsSlot.Hair, Owner: "Hair Mod");
        var variant = offered with { ResolvedPath = HairMod.ToUpperInvariant().Replace('\\', '/'), Owner = "HAIR MOD" };
        var otherFile = offered with { ResolvedPath = @"C:\mods\Hair Mod\chara\human\c0801\skeleton\hair\h3918\phy_c0801h3918.9e8d7c6b.phyb" };
        var otherMod = offered with { ResolvedPath = @"C:\mods\Body Mod\chara\human\c0801\skeleton\hair\h3918\phy_c0801h3918.1a2b3c4d.phyb", Owner = "Body Mod" };
        Require(PhysicsSlots.SameOwnerFile(offered, offered) && PhysicsSlots.SameOwnerFile(offered, variant),
            "physics files: the file the popup offered is the same file in another case or with other slashes");
        Require(!PhysicsSlots.SameOwnerFile(offered, otherFile) && !PhysicsSlots.SameOwnerFile(offered, otherMod) &&
                !PhysicsSlots.SameOwnerFile(offered, offered with { Owner = "Body Mod" }),
            "physics files: another file, or another mod above it, isn't saved into");
    }

    private static void CheckPreviewAndPreviousPaths()
    {
        const string preview = @"C:\cache\physics-preview\0f3a9c2e71b8d465\3\chara\human\c0801\skeleton\hair\h3918\phy_c0801h3918.phyb";
        Require(PhysicsSlots.PreviewGamePath(PhysicsSlot.Hair, preview) == HairGame && PhysicsSlots.PreviewGamePath(PhysicsSlot.Body, preview) is null &&
                PhysicsSlots.PreviewGamePath(PhysicsSlot.Hair, HairMod) is null,
            "physics files: a preview file stands for the game path after its session and revision folders, in its own slot only");
        Require(PhysicsSlots.GamePath(PhysicsSlot.Hair, preview, new Dictionary<string, HashSet<string>>()) == HairGame,
            "physics files: a previewed file the tree doesn't list yet keeps its game path");
        var previous = Target(Skeleton(), HairGame);
        Require(PhysicsSlots.PreviousGamePath(PhysicsSlot.Hair, HairMod, previous) == HairGame &&
                PhysicsSlots.PreviousGamePath(PhysicsSlot.Hair, @"C:\mods\Hair Mod\other.phyb", previous) is null &&
                PhysicsSlots.PreviousGamePath(PhysicsSlot.Hair, HairMod, null) is null,
            "physics files: the same file as the last reading keeps that reading's game path, another file doesn't");
    }

    private static void CheckManagedHair()
    {
        const string model = "chara/human/c0801/obj/hair/h3918/model/c0801h3918_hir.mdl";
        ManagedHairSkeleton[] records = [new("6b1e94d2-0c57-4f8a-b3e6-29d4a7c815f0", model, 3918, Folder: "Hair Mod")];
        Require(PhysicsSlots.ManagedHair(records, "Hair Mod", false, HairGame) && !PhysicsSlots.ManagedHair(records, "Body Mod", false, HairGame) &&
                !PhysicsSlots.ManagedHair(records, "Hair Mod", false, "chara/human/c0801/skeleton/hair/h3919/phy_c0801h3919.phyb"),
            "physics files: a hair is the export's when a record names its mod folder and skeleton ID");
        Require(PhysicsSlots.ManagedHair(records, "IE Hair Physics", true, HairGame) && !PhysicsSlots.ManagedHair(records, "", false, HairGame),
            "physics files: a hair your own physics mod replaces is the export's by its skeleton ID alone");
        ManagedHairSkeleton[] moving = [new("6b1e94d2-0c57-4f8a-b3e6-29d4a7c815f0", model, 4001, MovingFrom: [3918])];
        Require(PhysicsSlots.ManagedHair(moving, "Hair Mod", false, HairGame),
            "physics files: a skeleton ID the export is moving away from still counts, and a record without a folder fits any mod");
    }

    private static void CheckFreeModNames()
    {
        Require(PhysicsSlots.FreeModName(PhysicsSlot.Hair, name => name == "IE Hair Physics") == "IE Hair Physics (2)" &&
                PhysicsSlots.FreeModName(PhysicsSlot.Body, _ => false) == "IE Physics",
            "physics files: a free own-mod name is the slot's, numbered when it's taken");
    }

    private static void CheckGamePaths()
    {
        var tree = new Dictionary<string, HashSet<string>> { [HairMod] = [HairGame] };
        Require(PhysicsSlots.GamePath(PhysicsSlot.Hair, HairMod, tree) == HairGame,
            "physics files: a mod's file maps to its game path through the resource tree");
        Require(PhysicsSlots.GamePath(PhysicsSlot.Top, "chara/human/c0801/skeleton/top/t6016/phy_c0801t6016.phyb", null)
                == "chara/human/c0801/skeleton/top/t6016/phy_c0801t6016.phyb",
            "physics files: a game file the tree doesn't list is its own game path");
        Require(PhysicsSlots.GamePath(PhysicsSlot.Hair, @"C:\mods\x.phyb", new Dictionary<string, HashSet<string>>()) is null,
            "physics files: a file on disk the tree doesn't list has no game path");
        var headgear = new Dictionary<string, HashSet<string>> { [HairMod] = ["chara/human/c0801/skeleton/met/m6016/phy_c0801m6016.phyb"] };
        Require(PhysicsSlots.GamePath(PhysicsSlot.Hair, HairMod, headgear) is null,
            "physics files: a tree game path in another slot's folder isn't taken");
    }

    private static void CheckSlotOf()
    {
        Require(PhysicsSlots.SlotOf("chara/human/c0801/skeleton/met/m6016/phy_c0801m6016.phyb") == PhysicsSlot.Headgear &&
                PhysicsSlots.SlotOf("chara/human/c0801/skeleton/base/b0001/phy_c0801b0001.phyb") == PhysicsSlot.Body &&
                PhysicsSlots.SlotOf("chara/human/c0801/skeleton/base/b0001/skl_c0801b0001.sklb") is null,
            "physics files: a physics file's slot comes from its skeleton folder, and a skeleton file has none");
    }

    private static void CheckElsewhere()
    {
        IReadOnlyList<IReadOnlySet<string>> moved = [Set("a"), Set("b"), Set("c"), Set(), Set("d")];
        Require(PhysicsSlots.Elsewhere(moved, PhysicsSlot.Hair).SetEquals(["a", "b", "d"]),
            "physics files: moved elsewhere is every other file's bones, not the selected file's");
    }

    /// <summary> The open tab reads its file again only when the character loads something else than the document came from. </summary>
    private static void CheckLoadsAnother()
    {
        var target = Target(Skeleton(), HairGame);
        PhysicsTarget With(PhysicsLoadedFile hair) => target with { Files = [.. target.Files.Select(file => file.Slot == PhysicsSlot.Hair ? hair : file)] };
        var hair = target.File(PhysicsSlot.Hair);
        var document = new PhysicsDocument(new PhybFile(), new PhysicsSource(PhysicsSourceKind.Loaded, "Hair Mod", HairMod), 801, PhysicsSlot.Hair, HairGame);
        Require(!PhysicsSlots.LoadsAnother(document, target) &&
                !PhysicsSlots.LoadsAnother(document, With(hair with { ResolvedPath = HairMod.ToUpperInvariant().Replace('\\', '/') })),
            "physics files: the open tab keeps its document while the character loads the same file");
        Require(PhysicsSlots.LoadsAnother(document, Target(Skeleton(), "chara/human/c0801/skeleton/hair/h0002/phy_c0801h0002.phyb")) &&
                PhysicsSlots.LoadsAnother(document, target with { Character = target.Character with { Race = 1401 } }) &&
                PhysicsSlots.LoadsAnother(document, With(hair with { ResolvedPath = @"C:\mods\Hair Mod\other.phyb" })),
            "physics files: another hair, race or mod option makes the open tab read its file again");
        var preview = hair with { ResolvedPath = @"C:\cache\physics-preview\phy_c0801h3918.phyb", Label = "the preview", Preview = true, Owner = "" };
        Require(!PhysicsSlots.LoadsAnother(document, With(preview)) && PhysicsSlots.LoadsAnother(document, With(preview with { GamePath = "other.phyb" })),
            "physics files: the document's own preview isn't another file");
        document.MarkSaved(new PhysicsSource(PhysicsSourceKind.Mine, "IE Hair Physics", "IE Hair Physics", "IE Hair Physics"), []);
        var mine = hair with { ResolvedPath = @"C:\mods\IE Hair Physics\hair_2.phyb", Mine = true, Mod = "IE Hair Physics", Owner = "IE Hair Physics" };
        Require(!PhysicsSlots.LoadsAnother(document, With(mine)) && PhysicsSlots.LoadsAnother(document, target),
            "physics files: a document saved into your own mod is that mod's file, whatever file the save wrote");
        var body = target.File(PhysicsSlot.Body);
        var game = new PhysicsDocument(new PhybFile(), new PhysicsSource(PhysicsSourceKind.Loaded, "The game's own file", body.GamePath), 801);
        Require(!PhysicsSlots.LoadsAnother(game, target), "physics files: the game's own file is the same file by its game path");
    }

    private static void CheckDocumentSlot()
    {
        var document = new PhysicsDocument(new PhybFile(), new PhysicsSource(PhysicsSourceKind.File, "Sample", "sample.phyb"), 801);
        Require(document.GamePath == "chara/human/c0801/skeleton/base/b0001/phy_c0801b0001.phyb" && document.Slot == PhysicsSlot.Body,
            "physics files: a document made without a slot is the race's body physics");
    }

    private static void CheckPrepareLoadedPath()
    {
        const string loaded = "chara/human/c0801/skeleton/hair/h0002/phy_c0801h0002.phyb";
        const string edited = "chara/human/c0801/skeleton/hair/h0001/phy_c0801h0001.phyb";
        var skeleton = Skeleton();
        var file = new PhybFile();
        file.Simulators.Add(PhysicsTemplates.Build(PhysicsAreas.Find("hair-custom")!, skeleton)!);
        var document = new PhysicsDocument(PhybFile.Parse(file.ToBytes()), new PhysicsSource(PhysicsSourceKind.Loaded, "Hair Mod", edited), 801,
            PhysicsSlot.Hair, edited);
        string? refusal = null;
        try { PhysicsBuilderService.Prepare(document, Target(skeleton, loaded)); }
        catch (InvalidOperationException e) { refusal = e.Message; }
        Require(refusal is not null,
            $"physics files: a file the character no longer loads isn't previewed or saved (got {refusal ?? "no refusal"})");
        byte[]? bytes = null;
        refusal = null;
        try { bytes = PhysicsBuilderService.Prepare(document, Target(skeleton, edited.ToUpperInvariant())); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { refusal = e.Message; }
        Require(bytes is { Length: > 0 }, $"physics files: the same file is prepared while the character loads it (got {refusal ?? "bytes"})");
    }

    private static void CheckModNames()
    {
        const string body = "chara/human/c0801/skeleton/base/b0001/phy_c0801b0001.phyb";
        Require(PhysicsSlots.HeldSlot([body], HairGame) == PhysicsSlot.Body,
            "physics files: a mod holding body physics isn't saved into for hair");
        Require(PhysicsSlots.HeldSlot([body, "chara/human/c0101/skeleton/base/b0001/phy_c0101b0001.phyb"], body) is null,
            "physics files: a body physics mod holding two races' files still takes the body");
    }

    private static void CheckMappedGamePaths(string testRoot)
    {
        var folder = Path.Combine(testRoot, "PhysicsFilesMod");
        Directory.CreateDirectory(folder);
        PhysicsModService.CreatePhysicsModFiles(folder, "IE Hair Physics", "test", HairGame, [1, 2, 3]);
        Require(PhysicsModService.MappedGamePaths(folder).SequenceEqual([HairGame]),
            "physics files: an own mod's mapped game paths are its default option's files");
    }

    private static void CheckAddable()
    {
        var skeleton = Skeleton();
        var hairBones = Set("j_ex_hair_01_a", "j_ex_hair_01_b");
        var hair = PhysicsSlots.Addable(new PhybFile(), PhysicsSlot.Hair, skeleton, hairBones, Set()).Select(kind => kind.Key).ToList();
        Require(hair.Contains("hair-custom") && !hair.Contains("chest"),
            $"physics files: a hair file offers only areas on its own skeleton's bones (got {string.Join(", ", hair)})");
        var body = PhysicsSlots.Addable(new PhybFile(), PhysicsSlot.Body, skeleton, Set("n_root", "j_kosi", "j_sebo_b", "j_mune_l", "j_mune_r", "j_kao"), Set())
            .Select(kind => kind.Key).ToList();
        Require(body.Contains("chest"), "physics files: the body file still offers the chest");
    }

    /// <summary> A body with breasts and a head, and a hair skeleton's two-bone chain under the head. </summary>
    private static PhysicsSkeleton Skeleton()
    {
        var turn = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.5f));
        return new PhysicsSkeleton(
        [
            new PhysicsBone("n_root", "", Vector3.Zero, Quaternion.Identity),
            new PhysicsBone("j_kosi", "n_root", new Vector3(0, 1, 0), Quaternion.Identity),
            new PhysicsBone("j_sebo_b", "j_kosi", new Vector3(0, 0.2f, 0), Quaternion.Identity),
            new PhysicsBone("j_mune_l", "j_sebo_b", new Vector3(0.0573f, 0.0045f, 0.0332f), turn),
            new PhysicsBone("j_mune_r", "j_sebo_b", new Vector3(0.0573f, 0.0045f, -0.0332f), turn),
            new PhysicsBone("j_kao", "j_sebo_b", new Vector3(0, 0.4f, 0), Quaternion.Identity),
        ], others:
        [
            new PhysicsBone("j_ex_hair_01_a", "j_kao", new Vector3(0, 0.1f, -0.08f), turn),
            new PhysicsBone("j_ex_hair_01_b", "j_ex_hair_01_a", new Vector3(0.08f, 0, 0), Quaternion.Identity),
        ]);
    }

    /// <summary> A character loading the race's body physics and a hair mod's file at <paramref name="hairPath"/>, nothing else. </summary>
    private static PhysicsTarget Target(PhysicsSkeleton skeleton, string hairPath)
    {
        var body = PhysicsPaths.BodyPhysics(801);
        var files = Enum.GetValues<PhysicsSlot>().Select(slot => slot switch
        {
            PhysicsSlot.Body => new PhysicsLoadedFile(body, body, "the game's material file", false, false, Slot: slot),
            PhysicsSlot.Hair => new PhysicsLoadedFile(hairPath, HairMod, "Hair Mod", false, false, Slot: slot, Owner: "Hair Mod"),
            _ => new PhysicsLoadedFile("", "", "no physics file", false, false, Slot: slot),
        }).ToList();
        IReadOnlyList<IReadOnlySet<string>> none = [Set(), Set(), Set(), Set(), Set()];
        var character = new PhysicsCharacter(0, "Your Character", 801, skeleton, "", files.Select(file => file.ResolvedPath).ToList(), none, 0);
        var skeletonFile = new PhysicsLoadedFile(PhysicsPaths.BodySkeleton(801), PhysicsPaths.BodySkeleton(801), "the game's material file", false, false);
        return new PhysicsTarget(character, new Guid("3f6c2a91-7d84-4b0e-9a15-c2e8d47b60f3"), "Test Collection", files, skeletonFile, none);
    }

    private static HashSet<string> Set(params string[] bones) => new(bones, StringComparer.Ordinal);
}
