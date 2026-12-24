using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Services.Backups;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The one-time import of the old stores into the save history: one row per save they still hold, marked imported. </summary>
internal static class HistoryImportScenarios
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "history-import");
        CheckJournals(Path.Combine(root, "journals"));
        CheckModBrowser();
        CheckCompression();
        CheckSession(Path.Combine(root, "session"));
        CheckMainStore(Path.Combine(root, "main-store"));
        CheckMapTargets(Path.Combine(root, "map"));
        CheckMainStoreInput(Path.Combine(root, "main-input"));
        CheckRunOnce(Path.Combine(root, "run-once"));
    }

    private static IReadOnlyList<HistoryEntry> Build(IReadOnlyList<AnimationEditJournal>? journals = null, IReadOnlyList<BackupEntry>? modBrowser = null,
        TextureBackupJournal? compression = null, IReadOnlyList<TextureEditSession>? sessions = null,
        IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)>? mainStore = null, Func<string, string>? hashOf = null,
        IReadOnlyList<HistoryEntry>? existing = null, List<Exception>? skipped = null)
        => HistoryImport.Build(journals ?? [], modBrowser ?? [], compression ?? new TextureBackupJournal(), sessions ?? [], mainStore ?? [],
            hashOf ?? (_ => string.Empty), Now, Week, existing ?? [], skipped is null ? null : skipped.Add);

    private static AnimationEditJournal Journal(string mods, string state, DateTimeOffset at, string relative, string backup, Guid? batch = null) => new()
    {
        Id = Guid.NewGuid(), State = state, ModDirectory = "Ring Poses", ModRoot = Path.Combine(mods, "Ring Poses"), CreatedUtc = at.UtcDateTime,
        Files =
        {
            new AnimationFileChange("chara/pose_ring.pap", Path.Combine(mods, "Ring Poses", relative), "Ring Poses", Path.Combine(mods, "Ring Poses"), relative,
                "B0", "A0", backup, ""),
        },
        Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline) { Batch = batch },
    };

    private static void CheckJournals(string folder)
    {
        var mods = Path.Combine(folder, "Mods");
        var backups = Path.Combine(folder, "Backups", new string('a', 64));
        var done = Journal(mods, "Completed", Now.AddDays(-1), "pose/one.pap", Path.Combine(backups, "one.pap.1.bak"));
        var undone = Journal(mods, "Undone", Now.AddDays(-2), "pose/two.pap", Path.Combine(backups, "two.pap.1.bak"));
        var failed = Journal(mods, "Prepared", Now.AddDays(-1), "pose/three.pap", Path.Combine(backups, "three.pap.1.bak"));
        var batch = Guid.Parse("6b1e4f2a-9c3d-4e8b-a7f1-2d5c8e9b0a14");
        var first = Journal(mods, "Completed", Now.AddHours(-3), "pose/four.pap", "", batch);
        var second = Journal(mods, "Completed", Now.AddHours(-2), "pose/five.pap", "", batch);
        var old = Journal(mods, "Completed", Now.AddDays(-10), "pose/six.pap", "");
        var rows = Build(journals: [done, undone, failed, first, second, old]);
        Require(rows.All(row => row.Imported), "history import: every imported row is marked imported");
        Require(rows.SingleOrDefault(row => row.Record == done.Id.ToString("N")) is
                { Source: HistorySource.Animation, State: HistoryState.Done } single && single.At == Now.AddDays(-1) &&
                single.LastAt == Now.AddDays(-1) && single.Files is [{ RelativePath: "pose/one.pap", BackupName: "one.pap.1.bak" }],
            "history import: a completed animation save is one Done row, dated when it was saved");
        Require(rows.SingleOrDefault(row => row.Record == undone.Id.ToString("N")) is { State: HistoryState.Undone },
            "history import: an undone animation save is an Undone row");
        Require(rows.All(row => row.Record != failed.Id.ToString("N") && row.Record != old.Id.ToString("N")),
            "history import: a save that didn't finish, and one older than the retention, are left out");
        Require(rows.SingleOrDefault(row => row.Source == HistorySource.AnimationBatch) is
                { State: HistoryState.Done, Files.Count: 2, Saves.Count: 2 } row && row.Record == batch.ToString("N") &&
                row.At == Now.AddHours(-3) && row.LastAt == Now.AddHours(-2) && row.Saves[0].At == Now.AddHours(-3),
            "history import: a Save every actor batch is one row with a save per animation");
        var undoneBatch = Guid.Parse("9a3f6c1e-4b7d-4e2a-b5c8-0d1e7f3a9b62");
        var batchRows = Build(journals:
        [
            Journal(mods, "Undone", Now.AddHours(-3), "pose/seven.pap", "", undoneBatch),
            Journal(mods, "FilesUndone", Now.AddHours(-2), "pose/eight.pap", "", undoneBatch),
        ]);
        Require(batchRows is [{ Source: HistorySource.AnimationBatch, State: HistoryState.Undone, Saves.Count: 2 }],
            "history import: a batch whose every save was undone is one Undone row");
        // "Keep for" raised since: a record trimmed for its layers is young again by its date, but can't be undone any more.
        var layersOnly = Journal(mods, "Completed", Now.AddDays(-1), "pose/nine.pap", Path.Combine(backups, "nine.pap.1.bak"));
        layersOnly.LayersOnly = true;
        var third = Journal(mods, "Completed", Now.AddHours(-1), "pose/ten.pap", "", batch);
        third.LayersOnly = true;
        Require(Build(journals: [layersOnly]).Count == 0 && Build(journals: [first, second, third]) is [{ Saves.Count: 2 }],
            "history import: a record kept only for its layers is no row, nor a save of its batch's");
        var known = Build(journals: [done], existing: [new HistoryEntry { Source = HistorySource.Animation, Record = done.Id.ToString("N") }]);
        Require(known.Count == 0, "history import: a save the log already lists isn't imported again");
    }

    private static void CheckModBrowser()
    {
        var folder = Path.Combine(Path.GetTempPath(), "Mods", "Ring Mod");
        BackupEntry Entry(DateTimeOffset at, DateTimeOffset? restored) => new()
        {
            Id = Guid.NewGuid(), ModFolder = folder, At = at.UtcDateTime, Label = "Applied 2 fixes", RestoredAt = restored?.UtcDateTime,
            Files = [new BackupFile { RelPath = "chara/ring.mtrl", ShaBefore = "AA", ShaAfter = "BB" }],
        };
        var kept = Entry(Now.AddDays(-1), null);
        var restored = Entry(Now.AddDays(-2), Now.AddDays(-1));
        var old = Entry(Now.AddDays(-10), null);
        var broken = Entry(Now.AddDays(-1), null);
        broken.ModFolder = string.Empty;
        var skipped = new List<Exception>();
        var rows = Build(modBrowser: [kept, broken, restored, old], skipped: skipped);
        Require(skipped.Count == 1, "history import: a record that can't be read is left out and counted; the others still come in");
        Require(rows.Count == 2 && rows.All(row => row is { Imported: true, Source: HistorySource.ModBrowser, Label: "Applied 2 fixes", ModName: "Ring Mod" }),
            $"history import: Mod Browser operations within the retention are imported under their own label ({rows.Count} rows)");
        Require(rows.Single(row => row.Record == kept.Id.ToString("N")).State == HistoryState.Done &&
                rows.Single(row => row.Record == restored.Id.ToString("N")) is { State: HistoryState.Undone } undone && undone.UndoneAt == Now.AddDays(-1),
            "history import: a restored Mod Browser operation is Undone, when it was restored");
    }

    private static void CheckCompression()
    {
        var mods = Path.Combine(Path.GetTempPath(), "Mods");
        CompressedTexture Texture(string relative, DateTimeOffset at, Guid run) => new()
        {
            File = Path.Combine(mods, "Ring Mod", relative.Replace('/', Path.DirectorySeparatorChar)), ModDirectory = "Ring Mod", ModName = "Ring Mod",
            RelativePath = relative, Backup = Path.Combine(mods, "texture-backups", "AA.tex"), OriginalSha256 = "AA", CompressedSha256 = "BB",
            Compressed = at, Run = run,
        };
        var a = Texture("chara/a_d.tex", Now.AddHours(-5), Guid.Empty);
        var b = Texture("chara/b_d.tex", Now.AddHours(-5).AddSeconds(10), Guid.Empty);
        var c = Texture("chara/c_d.tex", Now.AddHours(-4), Guid.Empty);
        var crashed = Guid.Parse("c2a7e5d1-8f3b-4a6c-9e0d-1b4f7a2c5e83");
        var logged = Guid.Parse("e9d4b2f6-1a7c-4e3b-8d5a-6c0f9b2e7a41");
        var d = Texture("chara/d_d.tex", Now.AddHours(-3), crashed);
        var e = Texture("chara/e_d.tex", Now.AddHours(-3).AddSeconds(5), crashed);
        var f = Texture("chara/f_d.tex", Now.AddHours(-2), logged);
        var refit = new RefitGroup
        {
            ModDirectory = "Hair Mod", ModName = "Hair Mod", Refit = Now.AddHours(-1),
            Files = [new RefitFile { File = Path.Combine(mods, "Hair Mod", "chara", "hair.mdl"), RelativePath = "chara/hair.mdl", Backup = "m.mdl", OriginalSha256 = "A1", NewSha256 = "B1" }],
        };
        var journal = new TextureBackupJournal { Compressed = [a, b, c, d, e, f], Refits = [refit], Restored = [c.File.ToUpperInvariant()] };
        var rows = Build(compression: journal, existing: [new HistoryEntry { Source = HistorySource.Compression, Record = logged.ToString("N") }]);
        var empty = Guid.Empty.ToString("N");
        Require(rows.Where(row => row.Source == HistorySource.Compression && row.Record == empty).OrderBy(row => row.At).ToList() is [var together, var alone] &&
                together is { State: HistoryState.Done, Files.Count: 2 } && together.At == a.Compressed && together.LastAt == b.Compressed &&
                alone is { State: HistoryState.Undone, Files: [{ RelativePath: "chara/c_d.tex" }] },
            "history import: old compression records 30 seconds apart are one row; a restored one is Undone");
        Require(rows.SingleOrDefault(row => row.Record == crashed.ToString("N")) is { Source: HistorySource.Compression, Files.Count: 2 },
            "history import: a run's records that the log doesn't list are one row keyed by the run");
        Require(rows.All(row => row.Record != logged.ToString("N")), "history import: a run the log already lists isn't imported again");
        Require(rows.SingleOrDefault(row => row.Source == HistorySource.Refit) is { Imported: true, Files.Count: 1 } hair &&
                hair.Record == refit.Refit.ToString("O"),
            "history import: a refit group is one row");
        var partly = Build(compression: new TextureBackupJournal { Compressed = [a, b], Restored = [b.File] });
        Require(partly is [{ State: HistoryState.Done, Files: [{ RelativePath: "chara/a_d.tex" }] }],
            "history import: a compression row where only some files were restored lists the others, still Done");
    }

    private static void CheckSession(string folder)
    {
        var target = Path.Combine(folder, "Backups", new string('b', 64));
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(target, "ring_d.tex.1.bak")] = "H1",
            [Path.Combine(target, "ring_d.tex.2.bak")] = "H2",
        };
        var session = new TextureEditSession
        {
            ModDirectory = "Ring Mod", ModRoot = Path.Combine(folder, "Mods", "Ring Mod"), RelativePath = "chara/ring_d.tex", GamePath = "chara/ring_d.tex",
            LastCommittedHash = "H3", LastBackup = Path.Combine(target, "ring_d.tex.2.bak"), LastSaved = Now.AddHours(-1),
            Versions =
            [
                new TextureVersion { Backup = Path.Combine(target, "ring_d.tex.2.bak"), Replaced = Now.AddHours(-1) },
                new TextureVersion { Backup = Path.Combine(target, "ring_d.tex.1.bak"), Replaced = Now.AddHours(-2) },
            ],
        };
        var unsaved = new TextureEditSession { ModDirectory = "Ring Mod", RelativePath = "chara/band_d.tex", GamePath = "chara/band_d.tex" };
        var rows = Build(sessions: [session, unsaved], hashOf: path => hashes.GetValueOrDefault(path, string.Empty));
        Require(rows is [{ Source: HistorySource.TextureSession, State: HistoryState.Done, Imported: true } row] &&
                row.Record == session.Id.ToString("N") && row.At == Now.AddHours(-2) && row.LastAt == Now.AddHours(-1) &&
                row.Files is [{ BeforeHash: "H1", AfterHash: "H3", BackupName: "ring_d.tex.1.bak" } file] && file.BackupTargetId == new string('b', 64) &&
                row.Saves.Count == 2 && row.Saves[0] is { BeforeHash: "H1", AfterHash: "H2" } && row.Saves[1] is { BeforeHash: "H2", AfterHash: "H3" },
            "history import: a live texture session is one row, its saves oldest first from its versions");
        hashes.Remove(Path.Combine(target, "ring_d.tex.1.bak"));
        var gone = Build(sessions: [session], hashOf: path => hashes.GetValueOrDefault(path, string.Empty));
        Require(gone is [{ Saves: [{ BeforeHash: "H2", AfterHash: "H3" }], Files: [{ BeforeHash: "H2", BackupName: "ring_d.tex.2.bak" }] }],
            "history import: a session save whose backup is gone is left out, not read as a new file");
        CheckSessionFirstBackup(folder);
        CheckSessionMerge(Path.Combine(folder, "merge"));
    }

    /// <summary> A session's first save's backup (the captured original) isn't in its versions: the main store's backup since it opened is. </summary>
    private static void CheckSessionFirstBackup(string folder)
    {
        var id = ModelBackupStore.Unavailable("test").Describe("Ring Mod", "chara/ring_d.tex").Id;
        var target = Path.Combine(folder, "Store", id);
        var session = new TextureEditSession
        {
            CacheRoot = Path.Combine(folder, "Cache"), ModDirectory = "Ring Mod", ModRoot = Path.Combine(folder, "Mods", "Ring Mod"), RelativePath = "chara/ring_d.tex",
            GamePath = "chara/ring_d.tex", LastCommittedHash = "H3", LastBackup = Path.Combine(target, "ring_d.tex.2.bak"), LastSaved = Now.AddHours(-1),
            Versions =
            [
                new TextureVersion { Backup = Path.Combine(target, "ring_d.tex.2.bak"), Replaced = Now.AddHours(-1) },
                new TextureVersion { Backup = Path.Combine(target, "ring_d.tex.1.bak"), Replaced = Now.AddHours(-2) },
            ],
        };
        Directory.CreateDirectory(session.Directory);
        Directory.SetCreationTimeUtc(session.Directory, Now.AddHours(-3).UtcDateTime);
        var mods = Path.Combine(folder, "Mods");
        var store = new[]
        {
            Backup(mods, "Ring Mod", "chara/ring_d.tex", id, "ring_d.tex.old.bak", Now.AddHours(-4), "H-1"),
            Backup(mods, "Ring Mod", "chara/ring_d.tex", id, "ring_d.tex.0.bak", Now.AddHours(-2.5), "H0"),
            Backup(mods, "Ring Mod", "chara/ring_d.tex", id, "ring_d.tex.1.bak", Now.AddHours(-2).AddSeconds(-1), "H1"),
            Backup(mods, "Ring Mod", "chara/ring_d.tex", id, "ring_d.tex.2.bak", Now.AddHours(-1).AddSeconds(-1), "H2"),
        };
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(target, "ring_d.tex.1.bak")] = "H1", [Path.Combine(target, "ring_d.tex.2.bak")] = "H2",
        };
        var rows = Build(sessions: [session], mainStore: store, hashOf: path => hashes.GetValueOrDefault(path, "CUR"));
        Require(rows.Where(row => row.Source == HistorySource.TextureSession).ToList() is [var row] && row.Saves.Count == 3 &&
                row.Saves[0] is { BeforeHash: "H0", AfterHash: "H1", BackupName: "ring_d.tex.0.bak" } && row.Files[0] is { BeforeHash: "H0", BackupName: "ring_d.tex.0.bak" } &&
                row.At == Now.AddHours(-2.5) &&
                rows.Where(other => other.Source == HistorySource.ImportedBackup).SelectMany(other => other.Files).Select(file => file.BackupName)
                    .SequenceEqual(["ring_d.tex.old.bak"]),
            "history import: a session's first backup joins its row, not a Saved file row; a backup from before it opened stays a Saved file");
    }

    /// <summary> A session the log already lists live gets the imported saves from before its first live save. </summary>
    private static void CheckSessionMerge(string folder)
    {
        var log = new HistoryLog(folder);
        var record = Guid.Parse("4d8e2b7a-1c5f-4a9e-b3d6-7f0a2c9e5b18").ToString("N");
        HistorySave Save(int hours, string before, string after, string name) => new()
            { At = Now.AddHours(hours), BeforeHash = before, AfterHash = after, BackupTargetId = "t", BackupName = name };
        HistoryEntry Row(params HistorySave[] saves) => new()
        {
            Source = HistorySource.TextureSession, Label = "Texture edit", Record = record, At = saves[0].At, LastAt = saves[^1].At, Saves = [.. saves],
            Files = [new HistoryFile { ModDirectory = "Ring Mod", RelativePath = "chara/ring_d.tex", BeforeHash = saves[0].BeforeHash, BackupTargetId = "t", BackupName = saves[0].BackupName }],
        };
        var live = log.Add(Row(Save(-1, "H2", "H3", "2.bak")));
        var imported = Row(Save(-3, "H0", "H1", "0.bak"), Save(-2, "H1", "H2", "1.bak"), Save(-1, "H2", "H3", "2.bak"));
        imported.Imported = true;
        var count = HistoryImport.RunOnce(log, () => [imported], _ => { });
        Require(count == 1 && log.Entries is [var merged] && merged.Id == live.Id && merged.Saves.Select(save => save.BackupName).SequenceEqual(["0.bak", "1.bak", "2.bak"]) &&
                merged.Files[0] is { BeforeHash: "H0", BackupName: "0.bak" } && merged.At == Now.AddHours(-3),
            "history import: a live session row takes the imported saves from before it, keeping its own");
    }

    private static (PreviewSource, ManagedBackup) Backup(string mods, string mod, string relative, string target, string name, DateTimeOffset at, string hash) =>
        (new PreviewSource
        {
            GamePath = string.Empty, ActualPath = Path.Combine(mods, mod, relative.Replace('/', Path.DirectorySeparatorChar)), State = ResourceSourceState.LoadedMod,
            ModName = mod, ModDirectory = mod, ModRootPath = Path.Combine(mods, mod), RelativePath = relative, Sha256 = hash,
        }, new ManagedBackup(target, name, at));

    private static void CheckMainStore(string folder)
    {
        var mods = Path.Combine(folder, "Mods");
        var ring = new string('c', 64);
        var band = new string('d', 64);
        var journalBackup = Path.Combine(folder, "Backups", ring, "ring.mtrl.1.bak");
        var journal = Journal(mods, "Completed", Now.AddHours(-6), "pose/ring.pap", journalBackup);
        var current = Path.Combine(mods, "Ring Mod", "chara", "ring.mtrl");
        var store = new[]
        {
            Backup(mods, "Ring Mod", "chara/ring.mtrl", ring, "ring.mtrl.1.bak", Now.AddHours(-6), "R1"),
            Backup(mods, "Ring Mod", "chara/ring.mtrl", ring, "ring.mtrl.2.bak", Now.AddHours(-4), "R2"),
            Backup(mods, "Ring Mod", "chara/band.mtrl", band, "band.mtrl.1.bak", Now.AddHours(-4).AddSeconds(3), "D1"),
            Backup(mods, "Ring Mod", "chara/ring.mtrl", ring, "ring.mtrl.3.bak", Now.AddHours(-2), "R3"),
            Backup(mods, "Ring Mod", "chara/ring.mtrl", ring, "ring.mtrl.0.bak", Now.AddDays(-10), "R0"),
        };
        var rows = Build(journals: [journal], mainStore: store, hashOf: path => string.Equals(path, current, StringComparison.OrdinalIgnoreCase) ? "NOW" : "OTHER")
            .Where(row => row.Source == HistorySource.ImportedBackup).OrderBy(row => row.At).ToList();
        Require(rows.All(row => row is { Imported: true, State: HistoryState.Done, ModDirectory: "Ring Mod" }) &&
                rows.SelectMany(row => row.Files).All(file => file.BackupName != "ring.mtrl.1.bak"),
            "history import: a main-store backup a journal names isn't imported twice; the others are Saved file rows");
        Require(rows is [var together, var last] && together.Files.Count == 2 &&
                together.Files.Single(file => file.BackupName == "ring.mtrl.2.bak") is { BeforeHash: "R2", AfterHash: "R3" } &&
                together.Files.Single(file => file.BackupName == "band.mtrl.1.bak") is { BeforeHash: "D1", AfterHash: "OTHER" } &&
                last.Files is [{ BackupName: "ring.mtrl.3.bak", BeforeHash: "R3", AfterHash: "NOW" } newest] && newest.BackupTargetId == ring &&
                string.Equals(newest.FullPath, current, StringComparison.OrdinalIgnoreCase),
            $"history import: backups of one mod made together are one row; the newest backup's after-hash is the file's own ({rows.Count} rows)");
        var live = Build(mainStore: [store[3], Backup(mods, "Ring Mod", "chara/ring.mtrl", ring, "ring.mtrl.4.bak", Now.AddMinutes(1), "R4")],
            hashOf: _ => "NOW");
        Require(live is [{ Files: [{ BackupName: "ring.mtrl.3.bak", AfterHash: "R4" }] }],
            "history import: a backup made after the import began isn't listed, but the one before it takes its hash as after-hash");
    }

    private static void CheckMapTargets(string folder)
    {
        var mods = Path.Combine(folder, "Mods");
        foreach (var (mod, relative) in new[] { ("Ring Mod", "chara/ring.mtrl"), ("Band Mod", "chara/band/band_d.tex"), ("Band Mod", "notes.txt") })
        {
            var path = Path.Combine(mods, mod, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1]);
        }
        var describe = ModelBackupStore.Unavailable("test");
        var band = describe.Describe("Band Mod", "chara/band/band_d.tex").Id;
        var gone = describe.Describe("Gone Mod", "chara/gone.mtrl").Id;
        // A linked mod folder, where the test may make one (a symbolic link needs a privilege on Windows), is counted and not followed.
        var linked = false;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(mods, "Linked Mod"), Path.Combine(mods, "Band Mod"));
            linked = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var map = HistoryImport.MapTargets(mods, new HashSet<string> { band, gone }, out var links);
        Require(map is { Count: 1 } && map.TryGetValue(band, out var found) && found == ("Band Mod", "chara/band/band_d.tex"),
            "history import: the mod folder walk names a backed-up file it holds and leaves out one it doesn't");
        Require(links == (linked ? 1 : 0), $"history import: a linked mod folder is counted, not followed (link made: {linked})");
        Require(HistoryImport.MapTargets(Path.Combine(folder, "Missing"), new HashSet<string> { band }) is null,
            "history import: a missing mod folder gives no map, so the import isn't marked done");
    }

    private static void CheckMainStoreInput(string folder)
    {
        var mods = Path.Combine(folder, "Mods");
        var file = Path.Combine(mods, "Ring Mod", "chara", "ring.mtrl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var store = new ModelBackupStore(Path.Combine(folder, "Cache"));
        File.WriteAllBytes(file, [1]);
        var first = store.Create(file, "Ring Mod", "chara/ring.mtrl");
        File.WriteAllBytes(file, [2]);
        var restore = store.Create(file, "Ring Mod", "chara/ring.mtrl");
        store.WriteRestoredFrom(restore, Now);
        File.WriteAllBytes(file, [3]);
        var third = store.Create(file, "Ring Mod", "chara/ring.mtrl");
        var id = store.Describe("Ring Mod", "chara/ring.mtrl").Id;
        Require(HistoryImport.TargetIds(Path.Combine(folder, "Cache", "Backups")).SetEquals([id]),
            "history import: the main store's targets are its folder names");
        var input = HistoryImport.MainStore(store, mods, new Dictionary<string, (string, string)> { [id] = ("Ring Mod", "chara/ring.mtrl") },
            HistoryImport.HashFile, out var unreadable);
        Require(unreadable == 0 && input.Select(item => item.Backup.Name).OrderBy(name => name).SequenceEqual([Path.GetFileName(first), Path.GetFileName(third)]) &&
                input.Single(item => item.Backup.Name == Path.GetFileName(first)).Source is var only && only.Sha256 == HistoryImport.HashFile(first) &&
                only is { ModDirectory: "Ring Mod", RelativePath: "chara/ring.mtrl" } && string.Equals(only.ActualPath, file, StringComparison.OrdinalIgnoreCase),
            "history import: a restore's own backup is left out; each backup carries its hash");
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [first] = "H1" };
        var missing = HistoryImport.MainStore(store, mods, new Dictionary<string, (string, string)> { [id] = ("Ring Mod", "chara/ring.mtrl") },
            path => hashes.GetValueOrDefault(path, string.Empty), out var gone);
        Require(missing is [{ Source.Sha256: "H1" }] && gone == 1, "history import: a backup that can't be read is left out and counted");
        Require(HistoryImport.HashFile(Path.Combine(folder, "missing.tex")) == string.Empty, "history import: a missing file hashes as empty");
    }

    private static void CheckRunOnce(string folder)
    {
        var log = new HistoryLog(folder);
        var built = 0;
        var errors = new List<Exception>();
        IReadOnlyList<HistoryEntry> Rows()
        {
            built++;
            return [new HistoryEntry { Source = HistorySource.ModBrowser, Record = "import", Imported = true, LastAt = Now }];
        }
        using (var unloaded = new CancellationTokenSource())
        {
            unloaded.Cancel();
            Require(HistoryImport.RunOnce(log, Rows, errors.Add, unloaded.Token) is null && built == 0 && !log.ImportedOldStores,
                "history import: an import after the plugin unloaded does nothing and isn't marked done");
            using var during = new CancellationTokenSource();
            Require(HistoryImport.RunOnce(log, () => { during.Cancel(); return []; }, errors.Add, during.Token) is null && !log.ImportedOldStores,
                "history import: an unload during the import adds nothing");
        }
        var failing = HistoryImport.RunOnce(log, () => throw new IOException("The mod folder couldn't be read."), errors.Add);
        Require(failing is null && errors.Count == 1 && !log.ImportedOldStores && log.Entries.Count == 0,
            "history import: an import that fails is warned about and not marked done");
        var count = HistoryImport.RunOnce(log, Rows, errors.Add);
        var reopened = new HistoryLog(folder);
        var again = HistoryImport.RunOnce(reopened, Rows, errors.Add);
        Require(count == 1 && again is null && built == 1 && reopened.ImportedOldStores && reopened.Entries is [{ Imported: true }],
            "history import: the import runs once; reopening the log keeps it done");
    }
}
