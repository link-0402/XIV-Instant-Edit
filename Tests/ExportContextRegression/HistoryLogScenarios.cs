using InstantEdit.Services.History;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The save history log: what it keeps, how it saves, and what it drops. </summary>
internal static class HistoryLogScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "history-log");
        CheckRoundTrip(Path.Combine(root, "round-trip"));
        CheckUpsert(Path.Combine(root, "upsert"));
        CheckParallel(Path.Combine(root, "parallel"));
        CheckUnreadable(Path.Combine(root, "unreadable"));
        CheckUnavailable();
        CheckPrune(Path.Combine(root, "prune"));
        CheckKindOf();
        CheckThrowingListener();
        CheckClosed(Path.Combine(root, "closed"));
        CheckTwoClients(Path.Combine(root, "two-clients"));
        CheckTwoClientsHeld(Path.Combine(root, "two-clients-held"));
    }

    private static HistoryEntry Plain(string label, DateTimeOffset at) => new() { Source = HistorySource.Heels, Label = label, At = at, LastAt = at };

    private static string Labels(HistoryLog log) => string.Join(", ", log.Entries.Select(entry => entry.Label).Order(StringComparer.Ordinal));

    /// <summary> Two game clients keep one log open: each one's change goes onto what the other saved. </summary>
    private static void CheckTwoClients(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        HistoryLog one = new(folder, retention: () => TimeSpan.FromDays(7)), two = new(folder);
        var a = one.Add(Plain("a", now));
        two.Add(Plain("b", now));
        one.Upsert(HistorySource.Material, "c", _ => new HistoryEntry { Source = HistorySource.Material, Record = "c", Label = "c", At = now, LastAt = now });
        Require(Labels(new HistoryLog(folder)) == "a, b, c" && Labels(one) == "a, b, c", $"history log: entries another game client added since are kept ({Labels(new HistoryLog(folder))})");

        two.MarkUndone(a.Id, now);
        var changes = 0;
        one.Changed += () => changes++;
        one.Refresh();
        one.Refresh();
        Require(one.Entries.Single(entry => entry.Id == a.Id).State == HistoryState.Undone && changes == 1,
            "history log: a refresh takes in another client's undo and says so once");
        one.Update(a.Id, entry =>
        {
            entry.Label = "a again";
            return entry;
        });
        Require(new HistoryLog(folder).Entries.Single(entry => entry.Id == a.Id) is { State: HistoryState.Undone, Label: "a again" },
            "history log: an update goes onto the entry as another client left it");

        Require(two.AddImported([Plain("imported", now)]) && !one.AddImported([Plain("imported twice", now)]) &&
                Labels(new HistoryLog(folder)) == "a again, b, c, imported", "history log: old stores another client imported aren't imported again");

        // Pruning looks at the entry as it is now.
        var old = one.Add(Plain("old", now.AddDays(-9)));
        two.MarkUndone(old.Id, now);
        Require(one.Prune(now) == 0 && Labels(two) == "a again, b, c, imported, old", "history log: an old entry another client undid lately isn't pruned");

        // A log broken meanwhile is set aside, and the entries known here are saved again.
        System.IO.File.WriteAllText(Path.Combine(folder, HistoryLog.FileName), "{not json");
        one.Add(Plain("d", now));
        Require(Labels(new HistoryLog(folder)) == "a again, b, c, d, imported, old" && Directory.GetFiles(folder, HistoryLog.FileName + ".unreadable-*").Length == 1,
            "history log: a log that breaks while open is set aside and written again whole");
    }

    /// <summary> A log another client changed and holds open: nothing is written over it, and the entries made meanwhile are saved later. </summary>
    private static void CheckTwoClientsHeld(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(folder, HistoryLog.FileName);
        var warnings = new List<string>();
        HistoryLog one = new(folder, warnings.Add, () => TimeSpan.FromDays(7)), two = new(folder);
        two.Add(Plain("a", now.AddDays(-9)));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            one.Add(Plain("b", now));
            Require(warnings.Count == 1 && Labels(one) == "b" && one.Available, "history log: an entry made while the log is held open stays in memory, with a warning");
            Require(one.Prune(now) == 0 && !one.AddImported([Plain("imported", now)]) && !one.ImportedOldStores,
                "history log: nothing is pruned or imported while the log is held open");
        }
        Require(Labels(new HistoryLog(folder)) == "a", "history log: a log held open isn't written over");
        one.Add(Plain("c", now));
        Require(Labels(new HistoryLog(folder)) == "a, b, c", $"history log: the next save adds what couldn't be saved ({Labels(new HistoryLog(folder))})");

        two.Add(Plain("d", now));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            one.Add(Plain("e", now));
        one.Close();
        Require(Labels(new HistoryLog(folder)) == "a, b, c, d, e", $"history log: closing saves what couldn't be saved before ({Labels(new HistoryLog(folder))})");
    }

    /// <summary> An unloaded plugin's log no longer touches the file and the kept copies, which the next instance has by then. </summary>
    private static void CheckClosed(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        var log = new HistoryLog(folder, retention: () => TimeSpan.FromDays(7));
        var old = log.Add(new HistoryEntry { Source = HistorySource.Material, Label = "old", At = now.AddDays(-8), LastAt = now.AddDays(-8) });
        var kept = HistoryLog.KeptPath(folder, old.Id);
        Directory.CreateDirectory(kept);
        log.Close();
        var next = new HistoryLog(folder);
        next.Add(new HistoryEntry { Source = HistorySource.Heels, Label = "next", At = now, LastAt = now });

        log.Add(new HistoryEntry { Source = HistorySource.Heels, Label = "late", At = now, LastAt = now });
        log.Upsert(HistorySource.TextureSession, "late-session", _ => new HistoryEntry { Source = HistorySource.TextureSession, Record = "late-session" });
        log.SetImported();
        log.Prune(now);
        var read = new HistoryLog(folder);
        Require(read.Entries.Select(entry => entry.Label).Order(StringComparer.Ordinal).SequenceEqual(["next", "old"]) && !read.ImportedOldStores && Directory.Exists(kept),
            $"history log: a closed log leaves the next instance's file and kept copies alone ({string.Join(", ", read.Entries.Select(entry => entry.Label))})");
    }

    /// <summary> A listener that throws never fails the save that was already written. </summary>
    private static void CheckThrowingListener()
    {
        var warnings = new List<string>();
        var log = new HistoryLog(null, warnings.Add);
        var heard = 0;
        log.Changed += () => throw new InvalidOperationException("The listener failed.");
        log.Changed += () => heard++;
        var added = log.Add(new HistoryEntry { Source = HistorySource.Material, Record = "listener", Files = [File("chara/ring.mtrl")] });
        var upserted = log.Upsert(HistorySource.TextureSession, "listener-session", _ => new HistoryEntry { Source = HistorySource.TextureSession, Record = "listener-session" });
        Require(log.Entries.Count == 2 && log.Entries.Any(entry => entry.Id == added.Id) && log.Entries.Any(entry => entry.Id == upserted.Id) &&
                warnings.Count == 2 && warnings.All(warning => warning.Contains("The listener failed.")),
            "history log: a listener that throws is warned about, and the entry is still added");
        Require(heard == 2, "history log: a listener after one that throws still hears of each change");
    }

    private static HistoryFile File(string relative, string before = "AA", string after = "BB") => new()
    {
        ModDirectory = "Ring Mod", ModName = "Ring Mod", ModRoot = Path.Combine("C:\\", "Mods"), RelativePath = relative,
        BeforeHash = before, AfterHash = after,
    };

    private static void CheckRoundTrip(string folder)
    {
        var now = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        var log = new HistoryLog(folder);
        var older = log.Add(new HistoryEntry
        {
            Source = HistorySource.Material, Label = "Material saved", ModDirectory = "Ring Mod", ModName = "Ring Mod",
            At = now.AddHours(-2), LastAt = now.AddHours(-2), Record = "material-1",
            Files = [File("chara/ring.mtrl") with { PreviousRelativePath = "old/ring.mtrl", GamePath = "chara/ring.mtrl", ModStableId = Guid.Parse("7d3c1f9e-2b4a-4c6d-8e0f-a1b2c3d4e5f6"), BackupTargetId = "target", BackupName = "ring.mtrl.bak", BackupPath = "D:\\cache\\x.tex" }],
        });
        var newer = log.Add(new HistoryEntry
        {
            Source = HistorySource.TextureSession, Label = "Texture saved", ModDirectory = "Ring Mod", ModName = "Ring Mod",
            At = now.AddHours(-1), LastAt = now, Record = "session", State = HistoryState.Undone, UndoneAt = now, Imported = true,
            Files = [File("chara/ring.tex")],
            Saves = [new HistorySave { At = now, BeforeHash = "AA", AfterHash = "BB", BackupTargetId = "t", BackupName = "n", Replaced = true }],
            Kept = [File("chara/kept.tex")],
        });
        Require(log.Available && log.Directory == folder && System.IO.File.Exists(Path.Combine(folder, HistoryLog.FileName)),
            "history log: a log with a folder saves History.json there");

        var reopened = new HistoryLog(folder);
        var entries = reopened.Entries;
        Require(entries.Count == 2 && entries[0].Id == newer.Id && entries[1].Id == older.Id, "history log: a reopened log lists both, newest first");
        var a = entries[1];
        var b = entries[0];
        Require(a.Source == HistorySource.Material && a.Label == "Material saved" && a.ModDirectory == "Ring Mod" && a.ModName == "Ring Mod"
                && a.At == now.AddHours(-2) && a.LastAt == now.AddHours(-2) && a.Record == "material-1" && a.State == HistoryState.Done
                && a.UndoneAt is null && !a.Imported && a.Files.Count == 1 && a.Files[0] == older.Files[0]
                && a.Files[0].FullPath == Path.Combine("C:\\", "Mods", "Ring Mod", "chara", "ring.mtrl"),
            "history log: every field of an entry and its files is kept");
        Require(b.State == HistoryState.Undone && b.UndoneAt == now && b.Imported && b.Saves.Count == 1 && b.Saves[0] == newer.Saves[0]
                && b.Kept.Count == 1 && b.Kept[0] == newer.Kept[0] && b.Files[0] == newer.Files[0],
            "history log: state, saves and kept copies are kept");
        var text = System.IO.File.ReadAllText(Path.Combine(folder, HistoryLog.FileName));
        Require(text.Contains("\"TextureSession\"") && text.Contains("\"Undone\"") && !text.Contains("FullPath"),
            "history log: enums are stored by name, the full path is not stored");
        Require(!ReferenceEquals(log.Entries, log.Entries), "history log: Entries is a snapshot");

        // Entries hands out copies: changing one changes neither the log nor what it saved.
        var listed = log.Entries[0];
        listed.Saves.Add(new HistorySave { At = now });
        listed.Files.Clear();
        listed.Label = "changed";
        Require(log.Entries[0].Saves.Count == 1 && log.Entries[0].Files.Count == 1 && log.Entries[0].Label == "Texture saved"
                && new HistoryLog(folder).Entries[0].Saves.Count == 1,
            "history log: changing an entry from Entries changes neither the log nor its file");

        // An update that throws leaves the stored entry untouched.
        try
        {
            log.Upsert(HistorySource.Material, "material-1", existing =>
            {
                existing!.Files.Clear();
                throw new InvalidOperationException("stop");
            });
        }
        catch (InvalidOperationException) { }
        Require(log.Entries.Single(entry => entry.Record == "material-1").Files.Count == 1, "history log: an update that throws changes nothing");

        // Null items a hand-edited log holds are dropped.
        var nulls = Path.Combine(folder, "nulls");
        Directory.CreateDirectory(nulls);
        System.IO.File.WriteAllText(Path.Combine(nulls, HistoryLog.FileName),
            "{\"Version\":1,\"Entries\":[{\"Source\":\"Material\",\"Files\":[null,{\"RelativePath\":\"a.mtrl\"}],\"Saves\":[null],\"Kept\":[null]}]}");
        var cleaned = new HistoryLog(nulls).Entries.Single();
        Require(cleaned.Files.Count == 1 && cleaned.Files[0].RelativePath == "a.mtrl" && cleaned.Saves.Count == 0 && cleaned.Kept.Count == 0,
            "history log: null files, saves and kept copies are dropped on load");
    }

    private static void CheckUpsert(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        var log = new HistoryLog(folder);
        var changes = 0;
        log.Changed += () => changes++;
        HistoryEntry Save(DateTimeOffset at) => log.Upsert(HistorySource.TextureSession, "abc", existing =>
        {
            var entry = existing ?? new HistoryEntry { Source = HistorySource.TextureSession, Record = "abc", Label = "Texture saved", At = at };
            entry.LastAt = at;
            entry.Saves.Add(new HistorySave { At = at });
            return entry;
        });
        var first = Save(now.AddMinutes(-2));
        var second = Save(now.AddMinutes(-1));
        Require(first.Id == second.Id && log.Entries.Count == 1 && log.Entries[0].Saves.Count == 2 && changes == 2,
            "history log: upserts with the same record give one entry with two saves");
        log.MarkUndone(first.Id, now);
        var third = Save(now);
        var reopened = new HistoryLog(folder).Entries;
        Require(third.Id != first.Id && reopened.Count == 2 && reopened[0].Id == third.Id && reopened[0].Saves.Count == 1
                && reopened[1].State == HistoryState.Undone && reopened[1].UndoneAt == now && changes == 4,
            "history log: after an undo, the same record starts a new entry");
        Require(!log.ImportedOldStores, "history log: old stores aren't imported at first");
        Require(!log.UndoReady, "history log: rows wait for the import at first");
        log.DeferImport();
        Require(log.UndoReady && !log.ImportedOldStores && !new HistoryLog(folder).UndoReady,
            "history log: a deferred import frees this session's undo and saves nothing");
        log.SetImported();
        Require(new HistoryLog(folder).ImportedOldStores, "history log: the import flag is saved");

        // Update finds an entry by its id, whatever its record, and never adds one.
        var plain = log.Add(new HistoryEntry { Source = HistorySource.Heels, Label = "Heels offset", At = now, LastAt = now });
        log.Add(new HistoryEntry { Source = HistorySource.Heels, Label = "Heels offset", At = now, LastAt = now });
        var updated = log.Update(plain.Id, entry =>
        {
            entry.Kept.Add(File("chara/kept.mtrl"));
            return entry;
        });
        Require(updated?.Id == plain.Id && new HistoryLog(folder).Entries.Single(entry => entry.Id == plain.Id).Kept.Count == 1 &&
                log.Entries.Count(entry => entry.Kept.Count > 0) == 1,
            "history log: an update by id changes that entry only, and is saved");
        var count = log.Entries.Count;
        Require(log.Update(Guid.Parse("b5d1e7a3-6f2c-4e8b-9a04-3c7f1d2e8b96"), entry => entry) is null && log.Entries.Count == count,
            "history log: an update of an id the log doesn't have adds nothing");
    }

    private static void CheckParallel(string folder)
    {
        var log = new HistoryLog(folder);
        var at = DateTimeOffset.UtcNow;
        Task.WaitAll(Enumerable.Range(0, 8).Select(task => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
                log.Add(new HistoryEntry { Source = HistorySource.Heels, Label = $"{task}/{i}", At = at, LastAt = at });
        })).ToArray());
        Require(log.Entries.Count == 200 && new HistoryLog(folder).Entries.Count == 200, "history log: adds from 8 tasks at once all land");
    }

    private static void CheckUnreadable(string folder)
    {
        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllText(Path.Combine(folder, HistoryLog.FileName), "{not json");
        var warnings = new List<string>();
        var log = new HistoryLog(folder, warnings.Add);
        var aside = Directory.GetFiles(folder, HistoryLog.FileName + ".unreadable-*", SearchOption.TopDirectoryOnly);
        Require(log.Entries.Count == 0 && aside.Length == 1 && warnings.Count == 1
                && System.IO.File.ReadAllText(aside[0]) == "{not json" && !System.IO.File.Exists(Path.Combine(folder, HistoryLog.FileName)),
            "history log: an unreadable log is set aside, warned about once, and the log opens empty");

        // One that can't be set aside (held open) is never overwritten: the log keeps this session in memory only.
        var held = Path.Combine(folder, "held");
        Directory.CreateDirectory(held);
        var heldPath = Path.Combine(held, HistoryLog.FileName);
        System.IO.File.WriteAllText(heldPath, "{not json");
        var heldWarnings = new List<string>();
        HistoryLog heldLog;
        using (new FileStream(heldPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            heldLog = new HistoryLog(held, heldWarnings.Add);
            heldLog.Add(new HistoryEntry { Source = HistorySource.Heels, Label = "Heels" });
        }
        heldLog.Add(new HistoryEntry { Source = HistorySource.Heels, Label = "Heels again" });
        Require(System.IO.File.ReadAllText(heldPath) == "{not json" && heldWarnings.Count == 1 && !heldLog.Available && heldLog.Entries.Count == 2
                && Directory.GetFiles(held).Length == 1,
            "history log: an unreadable log that can't be set aside is never overwritten");
    }

    private static void CheckUnavailable()
    {
        var log = new HistoryLog(null);
        var entry = log.Add(new HistoryEntry { Source = HistorySource.Refit, Label = "Refit" });
        log.SetImported();
        Require(!log.Available && log.Directory is null && log.Entries.Count == 1 && log.Entries[0].Id == entry.Id && log.ImportedOldStores,
            "history log: without a folder it keeps entries in memory only");
    }

    private static void CheckPrune(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        var log = new HistoryLog(folder, retention: () => TimeSpan.FromDays(7));
        var old = log.Add(new HistoryEntry { Source = HistorySource.Material, Label = "old", At = now.AddDays(-8), LastAt = now.AddDays(-8) });
        var recent = log.Add(new HistoryEntry { Source = HistorySource.Material, Label = "recent", At = now.AddDays(-1), LastAt = now.AddDays(-1) });
        var oldKept = HistoryLog.KeptPath(folder, old.Id);
        var recentKept = HistoryLog.KeptPath(folder, recent.Id);
        Directory.CreateDirectory(Path.Combine(oldKept, "chara"));
        System.IO.File.WriteAllText(Path.Combine(oldKept, "chara", "a.mtrl"), "kept");
        Directory.CreateDirectory(recentKept);
        Require(oldKept == Path.Combine(folder, HistoryLog.KeptFolder, old.Id.ToString("N")), "history log: kept copies sit under history-kept\\<id>");
        Require(log.Prune(now) == 1 && !Directory.Exists(oldKept) && Directory.Exists(recentKept)
                && log.Entries.Count == 1 && log.Entries[0].Id == recent.Id && new HistoryLog(folder).Entries.Count == 1,
            "history log: prune drops entries older than retention and their kept copies");
        Require(log.Prune(now) == 0, "history log: a second prune drops nothing");

        // An old entry undone or kept from lately stays as long as that is inside retention.
        var undone = log.Add(new HistoryEntry
        {
            Source = HistorySource.Material, Label = "undone lately", At = now.AddDays(-9), LastAt = now.AddDays(-9), State = HistoryState.Undone, UndoneAt = now.AddDays(-1),
        });
        var kept = log.Add(new HistoryEntry
        {
            Source = HistorySource.Material, Label = "kept lately", At = now.AddDays(-9), LastAt = now.AddDays(-9),
            Kept = [File("chara/a.mtrl") with { KeptAt = now.AddDays(-2) }, File("chara/b.mtrl") with { KeptAt = now.AddDays(-20) }],
        });
        var stale = log.Add(new HistoryEntry
        {
            Source = HistorySource.Material, Label = "kept long ago", At = now.AddDays(-9), LastAt = now.AddDays(-9), UndoneAt = now.AddDays(-8),
            Kept = [File("chara/a.mtrl") with { KeptAt = now.AddDays(-8) }],
        });
        Require(log.Prune(now) == 1 && log.Entries.Any(entry => entry.Id == undone.Id) && log.Entries.Any(entry => entry.Id == kept.Id) &&
                log.Entries.All(entry => entry.Id != stale.Id),
            "history log: prune keeps an entry while its undo or newest kept copy is inside retention");
        Require(new HistoryLog(folder).Entries.Single(entry => entry.Id == kept.Id).Kept[0].KeptAt == now.AddDays(-2),
            "history log: a kept copy's time is saved");
    }

    private static void CheckKindOf()
    {
        Require(HistoryEntry.KindOf(HistorySource.TextureSession, ".tex") == HistoryKind.Textures
                && HistoryEntry.KindOf(HistorySource.TextureCopy, "") == HistoryKind.Textures
                && HistoryEntry.KindOf(HistorySource.TextureVariant, "") == HistoryKind.Textures
                && HistoryEntry.KindOf(HistorySource.Material, "") == HistoryKind.Materials
                && HistoryEntry.KindOf(HistorySource.Animation, "") == HistoryKind.Animations
                && HistoryEntry.KindOf(HistorySource.AnimationBatch, "") == HistoryKind.Animations
                && HistoryEntry.KindOf(HistorySource.ModelImport, "") == HistoryKind.Models
                && HistoryEntry.KindOf(HistorySource.RaceExport, "") == HistoryKind.Models
                && HistoryEntry.KindOf(HistorySource.SizesExport, "") == HistoryKind.Models
                && HistoryEntry.KindOf(HistorySource.ImportedBackup, ".tex") == HistoryKind.Textures
                && HistoryEntry.KindOf(HistorySource.ImportedBackup, ".MTRL") == HistoryKind.Materials
                && HistoryEntry.KindOf(HistorySource.ImportedBackup, ".mdl") == HistoryKind.Models
                && HistoryEntry.KindOf(HistorySource.ImportedBackup, ".pap") == HistoryKind.Fixes
                && new[] { HistorySource.Compression, HistorySource.Refit, HistorySource.NeckSeam, HistorySource.SkinSeam, HistorySource.FaceAsymmetry,
                    HistorySource.Heels, HistorySource.BodyParts, HistorySource.ModBrowser }.All(source => HistoryEntry.KindOf(source, ".tex") == HistoryKind.Fixes),
            "history log: KindOf maps each source to its kind, an imported backup by extension");
    }
}
