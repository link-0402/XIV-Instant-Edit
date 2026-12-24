using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The undoers: each source goes through its feature's own restore, here stand-ins that record what they were handed. </summary>
internal static class HistoryUndoerScenarios
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly Task<IReadOnlyList<string>> NoWarnings = Task.FromResult<IReadOnlyList<string>>([]);

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "history-undoers");
        CheckSources(Path.Combine(root, "sources"));
        CheckModel();
        CheckPreview();
        CheckImported();
        CheckTextureSession();
        CheckCompression();
        CheckAnimation();
        CheckAnimationTimelineHooks();
        CheckAnimationChainCarry();
        CheckModBrowser(Path.Combine(root, "mod-browser"));
        CheckModBrowserFlush(Path.Combine(root, "mod-browser-flush"));
        CheckModBrowserRenamed(Path.Combine(root, "mod-browser-renamed"));
        CheckModBrowserRefusals(Path.Combine(root, "mod-browser-refusals"));
        CheckModBrowserRedo(Path.Combine(root, "mod-browser-redo"));
        CheckModBrowserRedraw(Path.Combine(root, "mod-browser-redraw"));
        CheckModSteps();
        CheckHeels();
        CheckBodyParts();
        CheckKeepsBytes();
        CheckRowRestore(Path.Combine(root, "row-restore"));
    }

    /// <summary>
    /// A heels row tells the heels service around its restore, whichever button started it: starting before the write, the end once after it,
    /// also when it fails; a busy service refuses at the check.
    /// </summary>
    private static void CheckHeels()
    {
        var calls = new List<string>();
        string? fails = null;
        var preview = new PreviewUndoer(_ =>
        {
            calls.Add("check");
            return Task.CompletedTask;
        }, _ =>
        {
            calls.Add("restore");
            return fails is null ? Task.FromResult<IReadOnlyList<string>>(["Redraw your character."]) : Task.FromException<IReadOnlyList<string>>(new IOException(fails));
        }, _ => "BB");
        string? busy = null;
        var heels = new HeelsUndoer(preview, () => busy, files =>
        {
            calls.Add($"starting {files.Count}");
            return (undone, warnings) => calls.Add($"ended {undone} {warnings.Count}");
        });
        var row = Entry(HistorySource.Heels, File("Ring Mod", "chara/shoe.mdl", "AA", "BB"));
        heels.CheckAsync(row, null, false, CancellationToken.None).GetAwaiter().GetResult();
        var warnings = new List<string>();
        heels.UndoAsync(row, null, false, CancellationToken.None, warnings).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["check", "starting 1", "restore", "ended True 1"]) && warnings.SequenceEqual(["Redraw your character."]),
            "history undoers: a heels undo tells the service before the write and after it, with the warnings: " + string.Join(", ", calls));

        calls.Clear();
        fails = "The backup is locked.";
        Require(Refusal(() => heels.UndoAsync(row, null, false, CancellationToken.None)) == fails && calls.SequenceEqual(["starting 1", "restore", "ended False 0"]),
            "history undoers: a heels undo that fails still ends the service's hook, as not undone: " + string.Join(", ", calls));

        calls.Clear();
        busy = "Wait for the heels fix to finish.";
        Require(Refusal(() => heels.CheckAsync(row, null, false, CancellationToken.None)) == busy && calls.Count == 0,
            "history undoers: a heels undo refuses at the check while a fix runs");

        var model = new ModelUndoer((_, _) => Task.FromResult<string?>(null), _ => Task.FromResult<string?>(null));
        Require(HistoryUndoers.Build(preview, model, null!, null!, null!, null!, null!, null!, null!, heels)[HistorySource.Heels] == heels &&
                HistoryUndoers.Build(preview, model, null!, null!, null!, null!, null!, null!, null!)[HistorySource.Heels] == preview,
            "history undoers: a heels row goes to the heels undoer whichever button undoes it");
    }

    /// <summary>
    /// A body parts row puts its models back, then takes out the options it added; an option that stays is a warning. A restore that fails
    /// leaves the options, as their parts are still there.
    /// </summary>
    private static void CheckBodyParts()
    {
        var calls = new List<string>();
        string? fails = null, busy = null;
        var preview = new PreviewUndoer(_ => Task.CompletedTask, _ =>
        {
            calls.Add("restore");
            return fails is null ? NoWarnings : Task.FromException<IReadOnlyList<string>>(new IOException(fails));
        }, _ => "BB");
        var parts = new BodyPartsUndoer(preview, () => busy, _ =>
        {
            calls.Add("starting");
            return (undone, warnings) => calls.Add($"ended {undone} {warnings.Count}");
        }, record =>
        {
            calls.Add("options " + record);
            return Task.FromResult<IReadOnlyList<string>>(["The options are still there."]);
        });
        var row = Entry(HistorySource.BodyParts, File("Ring Mod", "chara/top.mdl", "AA", "BB"));
        row.Record = "";
        parts.UndoAsync(row, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["starting", "restore", "ended True 0"]), "history undoers: body parts without options only put the models back: " + string.Join(", ", calls));

        calls.Clear();
        row.Record = "[1]";
        var warnings = new List<string>();
        parts.UndoAsync(row, null, false, CancellationToken.None, warnings).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["starting", "restore", "options [1]", "ended True 1"]) && warnings.SequenceEqual(["The options are still there."]),
            "history undoers: body parts take their options out after the models went back: " + string.Join(", ", calls));

        calls.Clear();
        fails = "The backup is locked.";
        Require(Refusal(() => parts.UndoAsync(row, null, false, CancellationToken.None)) == fails && calls.SequenceEqual(["starting", "restore", "ended False 0"]),
            "history undoers: body parts whose models can't go back keep their options: " + string.Join(", ", calls));
        busy = "Wait until the body parts are added.";
        Require(Refusal(() => parts.CheckAsync(row, null, false, CancellationToken.None)) == busy, "history undoers: body parts refuse at the check while the service works");
        var model = new ModelUndoer((_, _) => Task.FromResult<string?>(null), _ => Task.FromResult<string?>(null));
        Require(HistoryUndoers.Build(preview, model, null!, null!, null!, null!, null!, null!, null!, null, parts)[HistorySource.BodyParts] == parts,
            "history undoers: a body parts row goes to its undoer whichever button undoes it");
    }

    /// <summary>
    /// A Mod Browser row whose folder Penumbra renamed: planned and restored where the mod is now, found by its id; without a way to find it
    /// the row reads as changed and its check refuses, and the old folder is never made again.
    /// </summary>
    private static void CheckModBrowserRenamed(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var mods = Path.Combine(folder, "mods");
        var mod = Path.Combine(mods, "Ring Mod");
        var cache = Path.Combine(folder, "cache");
        Directory.CreateDirectory(mod);
        Directory.CreateDirectory(cache);
        System.IO.File.WriteAllBytes(Path.Combine(mod, "one.tex"), [1, 1]);
        var store = new ModBackupStore(Path.Combine(folder, "config"));
        store.Load();
        var log = new HistoryLog(Path.Combine(folder, "history"));
        store.Recorded += entry => log.Add(HistoryEntries.ModBrowser(entry));
        var id = Guid.Parse("6e2a9c47-1d83-4f5b-a0e9-7c3b5d8f1a24");
        using (var operation = store.Begin(mod, id, "Applied 1 fix", cache))
        {
            operation.Keep("one.tex");
            System.IO.File.WriteAllBytes(Path.Combine(mod, "one.tex"), [9]);
            operation.Commit();
        }
        var renamed = Path.Combine(mods, "Ring Mod v2");
        Directory.Move(mod, renamed);
        var row = log.Entries.Single();
        var calls = new List<string>();
        var undoer = new ModBrowserUndoer(store, () => cache, new CallReloader(calls), path => calls.Add("flush:" + path), path => calls.Add("recheck:" + path));
        var undoers = new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.ModBrowser] = undoer };

        var lost = new HistoryUndo(log, undoers, HistoryImport.HashFile, (_, _) => true, _ => null);
        Require(lost.Plan(row.Id).Verdict == HistoryVerdict.ChangedOutside &&
                Refusal(() => undoer.CheckAsync(row, null, true, CancellationToken.None)) is not null,
            "history undoers: a renamed Mod Browser row that can't be found reads as changed and refuses");

        var asked = new List<Guid>();
        var undo = new HistoryUndo(log, undoers, HistoryImport.HashFile, (_, _) => true, wanted =>
        {
            asked.Add(wanted);
            return wanted == id ? renamed : null;
        });
        var plan = undo.Plan(row.Id);
        Require(plan.Verdict == HistoryVerdict.Ready && plan.Steps[^1].Files[0].FullPath == Path.Combine(renamed, "one.tex") && asked.SequenceEqual([id]),
            $"history undoers: a renamed Mod Browser row plans where the mod is now ({plan.Verdict}, {plan.Steps[^1].Files[0].FullPath})");
        var result = undo.RunAsync(plan, false, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(result.Stopped is null && System.IO.File.ReadAllBytes(Path.Combine(renamed, "one.tex")).SequenceEqual(new byte[] { 1, 1 }) && !Directory.Exists(mod) &&
                calls.SequenceEqual([$"flush:{renamed}", "restore", $"recheck:{renamed}"]) &&
                log.Entries.Single() is { State: HistoryState.Undone } logged && logged.Files[0].ModDirectory == "Ring Mod",
            $"history undoers: a renamed Mod Browser row is restored into the renamed folder, and the log keeps what it recorded ({result.Stopped}, {string.Join(", ", calls)})");
    }

    /// <summary> A Mod Browser row refuses when its folder holds another mod by now, and when a kept copy is damaged; a list that can't be saved is a warning. </summary>
    private static void CheckModBrowserRefusals(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var mod = Directory.CreateDirectory(Path.Combine(folder, "mods", "Ring Mod")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(folder, "cache")).FullName;
        var config = Path.Combine(folder, "config");
        var one = Path.Combine(mod, "one.tex");
        void Identify(Guid id) => System.IO.File.WriteAllText(Path.Combine(mod, "meta.json"), $$"""{ "FileVersion": 4, "Identifier": "{{id}}", "Name": "Ring Mod" }""");
        var mine = Guid.Parse("9d4b1e72-6c05-4a38-8f1d-2e7a90c3b564");
        Identify(mine);
        System.IO.File.WriteAllBytes(one, [1, 1]);
        var store = new ModBackupStore(config);
        store.Load();
        var log = new HistoryLog(null);
        store.Recorded += entry => log.Add(HistoryEntries.ModBrowser(entry));
        using (var operation = store.Begin(mod, ModBackupStore.IdOf(mod), "Applied 1 fix", cache))
        {
            operation.Keep("one.tex");
            System.IO.File.WriteAllBytes(one, [9]);
            operation.Commit();
        }
        var row = log.Entries.Single();
        var calls = new List<string>();
        var undoer = new ModBrowserUndoer(store, () => cache, new CallReloader(calls), _ => calls.Add("flush"), _ => calls.Add("recheck"));
        string? Check() => Refusal(() => undoer.CheckAsync(row, null, true, CancellationToken.None));

        // The mod was renamed away and another took its folder name.
        Identify(Guid.Parse("51c7f0a6-3b2e-4d94-a8e5-7f60d1b9c423"));
        Require(Check() is not null &&
                Refusal(() => undoer.UndoAsync(row, null, true, CancellationToken.None)) is not null &&
                System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 9 }) && calls.Count == 0,
            $"history undoers: a Mod Browser undo refuses a folder that holds another mod, at the check and at the undo ({Check()})");
        System.IO.File.Delete(Path.Combine(mod, "meta.json"));
        Require(Check() is null, "history undoers: a folder whose id can't be read isn't refused for it");
        Identify(mine);

        var copy = Directory.GetFiles(Path.Combine(cache, ModBackupStore.FolderName)).Single();
        System.IO.File.WriteAllBytes(copy, [7, 7]);
        Require(Check() is not null, $"history undoers: a Mod Browser undo refuses a damaged copy at the check ({Check()})");
        System.IO.File.WriteAllBytes(copy, [1, 1]);

        Directory.CreateDirectory(Path.Combine(config, ModBackupStore.JournalName + ".tmp"));   // the journal's save fails on it
        var warnings = new List<string>();
        undoer.UndoAsync(row, null, false, CancellationToken.None, warnings).GetAwaiter().GetResult();
        Require(System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 1, 1 }) && calls.SequenceEqual(["flush", "restore", "recheck"]) && warnings.Count == 1,
            $"history undoers: a Mod Browser undo whose list can't be saved still goes through, with a warning ({string.Join(", ", calls)}; {string.Join(", ", warnings)})");
    }

    /// <summary>
    /// Redo puts an undone Mod Browser change back, as a row of its own that can be undone again: a file changed, one added, one deleted and one
    /// moved. A meta.json written again with the same content counts as unchanged; a file changed since refuses the whole redo.
    /// </summary>
    private static void CheckModBrowserRedo(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var mod = Directory.CreateDirectory(Path.Combine(folder, "mods", "Ring Mod")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(folder, "cache")).FullName;
        string At(string rel) => Path.Combine(mod, rel);
        void Meta(string order) => System.IO.File.WriteAllText(At("meta.json"), order);
        const string before = """{ "FileVersion": 4, "Name": "Ring Mod", "LastWrite": "1" }""";
        const string after = """{ "FileVersion": 4, "Name": "Ring Mod", "LastWrite": "2", "Tags": ["New"] }""";
        Meta(before);
        System.IO.File.WriteAllBytes(At("changed.tex"), [1]);
        System.IO.File.WriteAllBytes(At("deleted.tex"), [2]);
        var store = new ModBackupStore(Path.Combine(folder, "config"));
        store.Load();
        var log = new HistoryLog(null);
        var steps = new ModSteps();
        store.Recorded += entry => log.Add(HistoryEntries.ModBrowser(entry));
        store.Recorded += _ => steps.Changed();
        store.Undone += steps.RowUndone;
        using (var operation = store.Begin(mod, Guid.Empty, "Replaced files", cache))
        {
            foreach (var rel in new[] { "meta.json", "changed.tex", "deleted.tex", "added.tex" })
                operation.Keep(rel);
            Meta(after);
            System.IO.File.WriteAllBytes(At("changed.tex"), [9]);
            System.IO.File.Delete(At("deleted.tex"));
            System.IO.File.WriteAllBytes(At("added.tex"), [3]);
            operation.Commit();
        }
        var undoer = new ModBrowserUndoer(store, () => cache, new CallReloader([]), _ => { }, _ => { });
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.ModBrowser] = undoer },
            path => store.HashAs(path) ?? string.Empty, (_, _) => true);
        HistoryRunResult Undo() => undo.RunAsync(undo.Plan(log.Entries.First(e => e.State == HistoryState.Done).Id), false, false, CancellationToken.None).GetAwaiter().GetResult();
        string State() => string.Join(",", new[] { "changed.tex", "deleted.tex", "added.tex" }.Select(rel => System.IO.File.Exists(At(rel)) ? System.IO.File.ReadAllBytes(At(rel))[0].ToString() : "-"))
                          + (System.IO.File.ReadAllText(At("meta.json")).Contains("Tags") ? ",tags" : "");
        Require(State() == "9,-,3,tags", "redo: the change is made");

        // Set-ups saved and undone since wrote it again: the same content in another order.
        Meta("""{ "Tags": ["New"], "Name": "Ring Mod", "FileVersion": 4, "LastWrite": "7" }""");
        Require(undo.Plan(log.Entries.Single().Id).Verdict == HistoryVerdict.Ready, "redo: a meta.json that says the same is no change to undo over");
        var undone = Undo();
        Require(undone.Stopped is null && State() == "1,2,-" && steps.Next is BackupEntry, $"redo: undone, the change can be redone ({undone.Stopped}; {State()})");

        void Redo()
        {
            var row = (BackupEntry)steps.Next!;
            steps.BeginRow(row);
            bool done = false;
            try { undoer.Redo(row, mod); done = true; }
            finally { steps.EndRow(done); }
        }
        Redo();
        Require(State() == "9,-,3,tags" && steps.Next is null && log.Entries.Count == 2 && log.Entries[0] is { State: HistoryState.Done, Label: "Replaced files" },
            $"redo: every file is back as it was, as a new row ({State()}, {log.Entries.Count} rows)");
        var written = System.IO.File.ReadAllBytes(At("meta.json"));
        Meta(after);
        Require(store.HashAs(At("meta.json")) == ModBackupStore.HashOf(At("meta.json")), "redo: a meta.json still as an earlier change wrote it keeps its own hash");
        System.IO.File.WriteAllBytes(At("meta.json"), written);
        Require(Undo().Stopped is null && State() == "1,2,-" && steps.Next is BackupEntry, $"redo: the redone change is undone again ({State()})");

        var next = (BackupEntry)steps.Next!;
        var copy = Path.Combine(cache, ModBackupStore.FolderName, next.Files.Single(f => f.RelPath == "changed.tex").ShaBefore!);
        System.IO.File.Move(copy, copy + ".away");
        string? gone = null;
        try { undoer.Redo(next, mod); }
        catch (IOException ex) { gone = ex.Message; }
        Require(gone is not null && State() == "1,2,-", $"redo: a kept copy that is gone refuses it, with nothing written ({gone}; {State()})");
        System.IO.File.Move(copy + ".away", copy);

        System.IO.File.WriteAllBytes(At("changed.tex"), [5]);
        string? refused = null;
        try { Redo(); }
        catch (IOException ex) { refused = ex.Message; }
        Require(refused is not null && State() == "5,2,-" && steps.Next is null,
            $"redo: a file changed since refuses it, with nothing written ({refused}; {State()})");
    }

    /// <summary>
    /// A Mod Browser undo or redo that puts back a model, a face file or a metadata entry redraws the player, once at the end of the whole run;
    /// one of a gear texture or of the mod's name doesn't.
    /// </summary>
    private static void CheckModBrowserRedraw(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var mod = Directory.CreateDirectory(Path.Combine(folder, "mods", "Ring Mod")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(folder, "cache")).FullName;
        string At(string rel) => Path.Combine(mod, rel);
        void Meta(string name, string manipulations = "") => System.IO.File.WriteAllText(At("meta.json"), $$"""
            { "FileVersion": 4, "Name": "{{name}}", "DefaultData": { "Files": {
                "chara/equipment/e0001/model/c0201e0001_top.mdl": "top.mdl",
                "chara/equipment/e0001/texture/v01_c0201e0001_top_d.tex": "top.tex",
                "chara/human/c0201/obj/face/f0001/texture/c0201f0001_fac_d.tex": "face.tex" },
              "Manipulations": [{{manipulations}}] } }
            """);
        Meta("Ring Mod");
        foreach (var rel in new[] { "top.mdl", "top.tex", "face.tex" })
            System.IO.File.WriteAllBytes(At(rel), [1]);
        var store = new ModBackupStore(Path.Combine(folder, "config"));
        store.Load();
        var log = new HistoryLog(null);
        BackupEntry? redo = null;
        store.Recorded += entry => log.Add(HistoryEntries.ModBrowser(entry));
        store.Undone += (_, kept) => redo = kept;
        var calls = new List<string>();
        var undoer = new ModBrowserUndoer(store, () => cache, new CallReloader(calls), _ => { }, _ => { }, redraw: () => calls.Add("redraw"));
        var undo = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.ModBrowser] = undoer },
            path => store.HashAs(path) ?? string.Empty, (_, _) => true);

        Guid Change(string rel, Action write)
        {
            using var operation = store.Begin(mod, Guid.Empty, "Changed " + rel, cache);
            operation.Keep(rel);
            write();
            operation.Commit();
            return log.Entries.Single(e => e.Record == operation.Entry.Id.ToString("N")).Id;
        }
        void UndoIs(Guid row, string expected, string what)
        {
            calls.Clear();
            var result = undo.RunAsync(undo.Plan(row), true, false, CancellationToken.None).GetAwaiter().GetResult();
            Require(result.Stopped is null && string.Join(",", calls) == expected, $"undo redraw: {what} ({result.Stopped}; {string.Join(",", calls)})");
        }
        void RedoIs(string expected, string what)
        {
            calls.Clear();
            undoer.Redo(redo!, mod);
            Require(string.Join(",", calls) == expected, $"redo redraw: {what} ({string.Join(",", calls)})");
        }

        var first = Change("top.mdl", () => System.IO.File.WriteAllBytes(At("top.mdl"), [2]));
        Change("top.mdl", () => System.IO.File.WriteAllBytes(At("top.mdl"), [3]));
        UndoIs(first, "restore,restore,redraw", "two changes of a model are undone with one redraw, after both");
        RedoIs("restore,redraw", "a model put back is redrawn");
        UndoIs(Change("face.tex", () => System.IO.File.WriteAllBytes(At("face.tex"), [2])), "restore,redraw", "so is a face texture");
        UndoIs(Change("top.tex", () => System.IO.File.WriteAllBytes(At("top.tex"), [2])), "restore", "a gear texture shows without one");
        RedoIs("restore", "and so it does put back");
        UndoIs(Change("meta.json", () => Meta("Ring Mod 2")), "restore", "a name needs none");
        UndoIs(Change("meta.json", () => Meta("Ring Mod", """{ "Type": "Eqp", "Manipulation": { "Entry": 1, "SetId": 1, "Slot": "Body" } }""")), "restore,redraw",
            "a metadata entry does");
        RedoIs("restore,redraw", "and does put back");
    }

    /// <summary>The steps of an open mod's window: an edit clears what could be redone, an undone row takes the steps after it, and a redone row keeps the rest to redo.</summary>
    private static void CheckModSteps()
    {
        SetUpStep Step(int minute) => new(T0.AddMinutes(minute), $"Step {minute}", []);
        BackupEntry Row(int minute) => new() { At = T0.AddMinutes(minute).UtcDateTime, Label = $"Row {minute}" };
        var steps = new ModSteps();
        var (one, three) = (Step(1), Step(3));
        steps.Edited(one);
        steps.Edited(three);
        Require(steps.Newest == three && steps.Next is null, "mod steps: the newest is undone first");
        steps.Undone(three);
        Require(steps.Newest == one && steps.Next == (object)three, "mod steps: an undone step is redone next");
        steps.Redone(three, T0.AddMinutes(5));
        Require(steps.Newest is { Label: "Step 3" } again && again.At == T0.AddMinutes(5) && steps.Next is null, "mod steps: a redone step is the newest change");

        var back = Row(2);
        steps.RowUndone(Row(2), back);
        Require(steps.Newest == one && steps.Next == (object)back, "mod steps: a row undone takes the steps made after it");
        steps.Undone(one);
        steps.Redone(one, T0.AddMinutes(6));
        steps.BeginRow(back);
        steps.Changed();
        steps.EndRow(true);
        Require(steps.Next is null, "mod steps: the redone row is gone");
        var (first, second) = (Row(7), Row(8));
        steps.RowUndone(Row(8), second);
        steps.RowUndone(Row(7), first);
        steps.BeginRow(first);
        steps.Changed();   // the row the redo makes
        steps.EndRow(true);
        Require(steps.Next == (object)second, "mod steps: redoing one row keeps the next to redo");
        steps.Changed();
        Require(steps.Next is null, "mod steps: another change leaves nothing to redo");
        steps.RowUndone(Row(8), second);
        steps.RowUndone(Row(7), first);
        steps.BeginRow(first);
        steps.EndRow(false);
        Require(steps.Next is null, "mod steps: a redo that failed leaves nothing to redo");
        steps.Undone(one with { At = T0 }, dropped: true);
        Require(steps.Newest is not null, "mod steps: only a kept step is taken off");

        // Steps on the mod's replacements follow the options they are in.
        const string path = "chara/equipment/e0101/material/v0001/mt_c0201e0101_top_a.mtrl";
        OptionRef red = new("#0", "#0"), blue = new("#0", "#1"), green = new("#0", "#2");
        ReplacementStep Edit(int minute, OptionRef option)
            => new(T0.AddMinutes(minute), $"Edit {minute}", [new ReplacementChange(null, new ResourceReplacement { Option = option.Serialize(), GamePath = path })]);
        steps = new ModSteps();
        steps.Edited(one);
        steps.Edited(Edit(2, red));
        steps.Edited(Edit(3, blue));
        var undone = Edit(4, green);
        steps.Edited(undone);
        steps.Undone(undone);
        steps.Readdress([red], new Dictionary<OptionRef, OptionRef> { [blue] = red, [green] = blue });
        Require(steps.Newest is ReplacementStep { Label: "Edit 3" } moved && moved.Changes[0].Option == red && moved.Changes[0].After!.GamePath == path
                && steps.Next is ReplacementStep { Label: "Edit 4" } next && next.Changes[0].Option == blue,
            "mod steps: an option that moved up takes its steps along, to undo and to redo");
        steps.Undone(steps.Newest!, dropped: true);
        Require(steps.Newest == one, "mod steps: the steps in an option that went are gone, the others stay");
        steps.Forget(new HashSet<string> { WriteConflict.KeyFor(blue, path) });
        Require(steps.Newest == one && steps.Next is null, "mod steps: only the forgotten replacement's steps go");
    }

    /// <summary> Restore this version on a texture row: which backup holds each listed version, the live path through the session, and the discarded path writing the file. </summary>
    private static void CheckRowRestore(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var store = Path.Combine(folder, "store");
        Directory.CreateDirectory(store);
        var modsRoot = Path.Combine(folder, "mods");
        var modFile = Path.Combine(modsRoot, "Ring Mod", "chara", "ring_d.tex");
        Directory.CreateDirectory(Path.GetDirectoryName(modFile)!);
        void Put(string name, string text) => System.IO.File.WriteAllText(Path.Combine(store, name), text);
        Put("save0.bak", "ORIG");
        Put("save1.bak", "V1");
        Put("save2.bak", "V2");
        System.IO.File.WriteAllText(modFile, "V3");
        var id = Guid.Parse("5d1e7a90-2c43-4b86-9f0a-31c7e8b4d256");
        HistorySave Save(int n, string before, string after, bool replaced = false) => new()
        {
            At = T0.AddMinutes(n), BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = $"save{n}.bak", Replaced = replaced,
        };
        string Sha(string text) => HistoryImport.HashFile(WriteTemp(folder, text));
        HistoryEntry Row(bool firstBackup = true) => new()
        {
            Source = HistorySource.TextureSession, Label = "Texture edit", ModDirectory = "Ring Mod", ModName = "Ring Mod", At = T0, LastAt = T0.AddMinutes(2),
            Record = id.ToString("N"), State = HistoryState.Done,
            Files = [File("Ring Mod", "chara/ring_d.tex", Sha("ORIG"), Sha("V3")) with { ModRoot = modsRoot, GamePath = "chara/ring_d.tex" }],
            Saves =
            [
                Save(0, Sha("ORIG"), Sha("V1")) with { BackupName = firstBackup ? "save0.bak" : string.Empty },
                Save(1, Sha("V1"), Sha("V2")),
                Save(2, Sha("V2"), Sha("V3")),
            ],
        };

        // Which backup holds each listed version: a save's own file is the next save's backup, the newest is the file now, the original is the first save's backup.
        var shape = Row();
        Require(TextureRowRestore.BackupOf(shape, 0) is ("ab", "save1.bak") && TextureRowRestore.BackupOf(shape, 1) is ("ab", "save2.bak") &&
                TextureRowRestore.BackupOf(shape, 2) is null && TextureRowRestore.BackupOf(shape, null) is ("ab", "save0.bak") &&
                TextureRowRestore.BackupOf(shape, 3) is null && TextureRowRestore.BackupOf(shape, -1) is null,
            "history restore: each version maps to the next save's backup, the newest to none, the original to the first backup");
        // One line per backup, newest first: saves 0 normal, 1 a drop, 2 normal each list "Saved", the newest is current.
        shape.Saves[1] = shape.Saves[1] with { Replaced = true };
        var lines = TextureRowRestore.Lines(shape);
        Require(lines.Select(l => (l.Save, l.FileBefore, l.Current)).SequenceEqual([(2, false, true), (1, false, false), (0, false, false)]) &&
                lines[1].At == T0.AddMinutes(1) && TextureRowRestore.BackupOf(shape, 1) is ("ab", "save2.bak"),
            "history restore: a drop save is an ordinary Saved line, one line per backup");
        // A hash break (the file changed between two saves, such as a reconnect) reads "Mod file before" the next save, and the newest drop is current.
        var broken = Row();
        broken.Saves[2] = broken.Saves[2] with { BeforeHash = "FF", Replaced = true };
        lines = TextureRowRestore.Lines(broken);
        Require(lines.Select(l => (l.Save, l.FileBefore, l.Current)).SequenceEqual([(2, false, true), (1, true, false), (0, false, false)]) &&
                lines[1].At == T0.AddMinutes(2) && TextureRowRestore.BackupOf(broken, 1) is ("ab", "save2.bak"),
            "history restore: a file that changed between two saves is Mod file before the next save");

        var log = new HistoryLog(Path.Combine(folder, "history"));
        log.Add(Row());
        var live = false;
        var liveCalls = new List<string>();
        var reloads = new List<string>();
        var taken = 0;
        (string Hash, string TargetId, string Name) liveKept = default;
        var blocked = string.Empty;
        string? liveRefusal = null;
        string Resolve(string target, string name)
        {
            var path = Path.Combine(store, name);
            return target == "ab" && System.IO.File.Exists(path) ? path : throw new FileNotFoundException("gone", name);
        }
        (string, string)? newest = null;
        string? writerWarning = null;
        // The preview writer's restore: the file as it is goes to the store, the backup goes over it, the mod reloads.
        var writer = new PreviewUndoer(_ => Task.CompletedTask, pairs =>
        {
            foreach (var (source, backup) in pairs)
            {
                var name = $"taken{++taken}.bak";
                System.IO.File.Copy(source.ActualPath, Path.Combine(store, name));
                System.IO.File.Copy(Resolve(backup.TargetId, backup.Name), source.ActualPath, true);
                newest = ("ab", name);
                reloads.Add(source.ModDirectory);
            }
            return writerWarning is null ? NoWarnings : Task.FromResult<IReadOnlyList<string>>([writerWarning]);
        }, HistoryImport.HashFile);
        var restore = new TextureRowRestore(log, _ => live, _ => Path.Combine(folder, "original.tex"),
            (session, backup) =>
            {
                liveCalls.Add($"{session == id}:{backup}");
                // The session's commit: the file is the version, and the backup it took is the file as it was.
                var name = $"taken{++taken}.bak";
                System.IO.File.Copy(modFile, Path.Combine(store, name));
                System.IO.File.WriteAllText(modFile, "LIVE");
                liveKept = (Sha("LIVE"), "ab", name);
                return Task.CompletedTask;
            },
            _ => liveKept, Resolve, writer, _ => newest, HistoryImport.HashFile, _ => blocked, () => T0.AddMinutes(30), _ => liveRefusal);
        var entry = () => log.Entries.Single();

        // A discarded session: the file goes back to what save 0 wrote, as a new save; the newer saves stay.
        var result = restore.RestoreAsync(entry(), 0, false).GetAwaiter().GetResult();
        Require(result.Error is null && !result.ChangedOutside && System.IO.File.ReadAllText(modFile) == "V1", "history restore: the file holds the restored version: " + result.Error);
        var row = entry();
        var last = row.Saves[^1];
        Require(row.Saves.Count == 4 && last.BeforeHash == Sha("V3") && last.AfterHash == Sha("V1") && !last.Replaced && last.At == T0.AddMinutes(30) &&
                row.Saves[2].AfterHash == Sha("V3") && row.Files[0].AfterHash == Sha("V1") && row.LastAt == T0.AddMinutes(30) &&
                System.IO.File.ReadAllText(Path.Combine(store, last.BackupName)) == "V3" && reloads.SequenceEqual(["Ring Mod"]),
            "history restore: a fourth save holds the old file's backup and the restored hash; the mod reloads");
        // The new newest save is the restored file: the version before it is that backup.
        Require(TextureRowRestore.BackupOf(row, 2) is ("ab", var keep) && keep == last.BackupName, "history restore: the version the file had is the new save's backup");

        // A file changed outside is asked about first, and left alone.
        System.IO.File.WriteAllText(modFile, "EDITED");
        result = restore.RestoreAsync(entry(), 1, false).GetAwaiter().GetResult();
        Require(result.ChangedOutside && result.Error is not null && System.IO.File.ReadAllText(modFile) == "EDITED" &&
                entry().Saves.Count == 4 && taken == 1, "history restore: a changed file is not overwritten without a yes: " + result.Error);
        result = restore.RestoreAsync(entry(), 1, true).GetAwaiter().GetResult();
        Require(result.Error is null && System.IO.File.ReadAllText(modFile) == "V2" && entry().Saves.Count == 5 &&
                System.IO.File.ReadAllText(Path.Combine(store, entry().Saves[^1].BackupName)) == "EDITED",
            "history restore: with a yes the file is written and a copy of what was there is kept: " + result.Error);

        // The original: the first save's backup; none kept is refused.
        result = restore.RestoreAsync(entry(), null, false).GetAwaiter().GetResult();
        Require(result.Error is null && System.IO.File.ReadAllText(modFile) == "ORIG" && entry().Saves.Count == 6, "history restore: the original goes back: " + result.Error);
        var before = entry().Saves.Count;
        System.IO.File.Delete(Path.Combine(store, "save2.bak"));
        result = restore.RestoreAsync(entry(), 1, false).GetAwaiter().GetResult();
        Require(result.Error is { Length: > 0 } && System.IO.File.ReadAllText(modFile) == "ORIG" && entry().Saves.Count == before,
            "history restore: an expired backup is refused with the file untouched");
        log.Update(entry().Id, e => { e.Saves[0] = e.Saves[0] with { BackupName = string.Empty }; return e; });
        result = restore.RestoreAsync(entry(), null, false).GetAwaiter().GetResult();
        Require(result.Error is { Length: > 0 } && entry().Saves.Count == before, "history restore: an original that was not kept is refused");

        // Shared textures are not written.
        blocked = "That texture is shared.";
        result = restore.RestoreAsync(entry(), 0, false).GetAwaiter().GetResult();
        Require(result.Error == "That texture is shared." && entry().Saves.Count == before, "history restore: a shared texture is refused");
        blocked = string.Empty;

        // A row that was undone is not restored over.
        log.Update(entry().Id, e => { e.State = HistoryState.Undone; return e; });
        result = restore.RestoreAsync(entry(), 0, false).GetAwaiter().GetResult();
        Require(result.Error is { Length: > 0 } && entry().Saves.Count == before, "history restore: an undone row is refused");
        log.Update(entry().Id, e => { e.State = HistoryState.Done; return e; });

        // A live session restores through itself; the row gets exactly one save with the hash the file had, the session's hash and its backup.
        live = true;
        var heldBefore = Sha(System.IO.File.ReadAllText(modFile));
        restore.RestoreAsync(entry(), 0, false).GetAwaiter().GetResult();
        var liveRow = entry();
        Require(liveCalls.Count == 1 && liveCalls[0] == "True:save1.bak" && liveRow.Saves.Count == before + 1 &&
                liveRow.Saves[^1].BeforeHash == heldBefore && liveRow.Saves[^1].AfterHash == Sha("LIVE") && liveRow.Saves[^1].BackupName == liveKept.Name &&
                liveRow.Files[0].AfterHash == Sha("LIVE") && liveRow.LastAt == T0.AddMinutes(30) && reloads.Count == 3,
            "history restore: a live session restores through its own restore and the row gains that save: " + string.Join(", ", liveCalls));
        // A row that changed since the tab saw it is not restored over.
        var stale = liveRow.Copy();
        stale.Saves.RemoveAt(stale.Saves.Count - 1);
        result = restore.RestoreAsync(stale, 0, false).GetAwaiter().GetResult();
        Require(result.Error is not null && liveCalls.Count == 1, "history restore: a row that changed since the tab drew it is refused");
        log.Update(entry().Id, e => { e.Saves[0] = e.Saves[0] with { BackupName = string.Empty }; return e; });
        restore.RestoreAsync(entry(), null, false).GetAwaiter().GetResult();
        Require(liveCalls[^1] == "True:", "history restore: a live session's original is its own captured file");
        Require(restore.PreviewFile(entry(), 0) == Path.Combine(store, "save1.bak") && restore.PreviewFile(entry(), null) == Path.Combine(folder, "original.tex") &&
                restore.PreviewFile(entry(), entry().Saves.Count - 1) is null,
            "history restore: a version's picture is its backup file, the live original, none for the current file");

        // A discarded restore whose mod didn't reload says so, and the row still gets the save the written file holds.
        live = false;
        writerWarning = "Penumbra could not reload Ring Mod.";
        var saves = entry().Saves.Count;
        result = restore.RestoreAsync(entry(), 0, true).GetAwaiter().GetResult();
        Require(result.Error is not null && !result.ChangedOutside &&
                System.IO.File.ReadAllText(modFile) == "V1" && entry().Saves.Count == saves + 1 && entry().Saves[^1].AfterHash == Sha("V1"),
            "history restore: a mod that didn't reload after a discarded restore is told, with the save added: " + result.Error);

        // A live session whose file changed outside it is asked about before its own restore pauses it; a yes puts the backup back as for a
        // discarded session, still without the session's restore.
        writerWarning = null;
        live = true;
        var sessionRestores = liveCalls.Count;
        liveKept = (Sha(System.IO.File.ReadAllText(modFile)), "ab", liveKept.Name ?? string.Empty);
        System.IO.File.WriteAllText(modFile, "OUTSIDE");
        saves = entry().Saves.Count;
        result = restore.RestoreAsync(entry(), 0, false).GetAwaiter().GetResult();
        Require(result.ChangedOutside && result.Error is not null && liveCalls.Count == sessionRestores &&
                System.IO.File.ReadAllText(modFile) == "OUTSIDE" && entry().Saves.Count == saves,
            "history restore: a live session's file changed outside is asked about, and the session isn't touched: " + result.Error);
        result = restore.RestoreAsync(entry(), 0, true).GetAwaiter().GetResult();
        Require(result.Error is null && liveCalls.Count == sessionRestores && System.IO.File.ReadAllText(modFile) == "V1" && entry().Saves.Count == saves + 1,
            "history restore: a yes writes the version over a live session's changed file without its restore: " + result.Error);
        // A session that conflicts or needs its mod is refused before its restore pauses it.
        liveRefusal = "Reconnect the session first.";
        result = restore.RestoreAsync(entry(), 0, true).GetAwaiter().GetResult();
        Require(result.Error == liveRefusal && !result.ChangedOutside && liveCalls.Count == sessionRestores && entry().Saves.Count == saves + 1,
            "history restore: a live session that can't restore is refused before anything runs: " + result.Error);
        // The original a live session keeps itself can't be written over a file changed outside: reconnect first, nothing asked.
        liveRefusal = null;
        System.IO.File.WriteAllText(modFile, "OUTSIDE AGAIN");
        result = restore.RestoreAsync(entry(), null, true).GetAwaiter().GetResult();
        Require(result.Error == TextureRowRestore.ReconnectFirst && !result.ChangedOutside && liveCalls.Count == sessionRestores &&
                System.IO.File.ReadAllText(modFile) == "OUTSIDE AGAIN",
            "history restore: a live session's own original over a changed file asks to reconnect first: " + result.Error);
    }

    private static string WriteTemp(string folder, string text)
    {
        var path = Path.Combine(folder, "hash-" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(text)) + ".tmp");
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    /// <summary> The Mod Browser undo saves the mod's open editor before the restore and checks the mod after it, also when files were left alone. </summary>
    private static void CheckModBrowserFlush(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var mod = Path.Combine(folder, "mods", "Ring Mod");
        var cache = Path.Combine(folder, "cache");
        Directory.CreateDirectory(mod);
        Directory.CreateDirectory(cache);
        var one = Path.Combine(mod, "one.tex");
        System.IO.File.WriteAllBytes(one, [1, 1]);
        var store = new ModBackupStore(Path.Combine(folder, "config"));
        store.Load();
        var log = new HistoryLog(Path.Combine(folder, "history"));
        store.Recorded += entry => log.Add(HistoryEntries.ModBrowser(entry));
        using (var operation = store.Begin(mod, Guid.Empty, "Applied 1 fix", cache))
        {
            operation.Keep("one.tex");
            System.IO.File.WriteAllBytes(one, [9]);
            operation.Commit();
        }
        var row = log.Entries.Single();
        var calls = new List<string>();
        var undoer = new ModBrowserUndoer(store, () => cache, new CallReloader(calls), folder => calls.Add("flush:" + folder), folder => calls.Add("recheck:" + folder));

        undoer.UndoAsync(row, null, true, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual([$"flush:{mod}", "restore", $"recheck:{mod}"]),
            "history undoers: a Mod Browser undo saves the open editor, restores, then checks the mod: " + string.Join(", ", calls));

        // A file changed since is left alone, and the undo still says so after it checked the mod for what did go back.
        System.IO.File.WriteAllBytes(one, [7]);
        calls.Clear();
        Require(Refusal(() => undoer.UndoAsync(row, null, false, CancellationToken.None)) is not null &&
                calls.Count > 0 && calls[0] == $"flush:{mod}" && calls[^1] == $"recheck:{mod}",
            "history undoers: a Mod Browser undo with a file left alone still checks the mod: " + string.Join(", ", calls));

        // While an editor of the mod still writes into it, the undo refuses at the check, and again right before the restore: nothing goes back.
        const string moving = "A move is in progress.";
        string? busy = moving;
        var asked = new List<string>();
        var guarded = new ModBrowserUndoer(store, () => cache, new CallReloader(calls), folder => calls.Add("flush:" + folder), folder => calls.Add("recheck:" + folder),
            folder => { asked.Add(folder); return busy; });
        Require(Refusal(() => guarded.CheckAsync(row, null, true, CancellationToken.None)) == moving && asked.SequenceEqual([mod]),
            "history undoers: a Mod Browser undo refuses at the check while the mod's editor is busy");
        busy = null;
        guarded.CheckAsync(row, null, true, CancellationToken.None).GetAwaiter().GetResult();
        busy = moving;
        calls.Clear();
        Require(Refusal(() => guarded.UndoAsync(row, null, true, CancellationToken.None)) == moving && !calls.Contains("restore") &&
                !calls.Contains($"recheck:{mod}") && System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 7 }),
            "history undoers: a Mod Browser undo whose editor got busy since puts nothing back: " + string.Join(", ", calls));
        busy = null;
        guarded.UndoAsync(row, null, true, CancellationToken.None).GetAwaiter().GetResult();
        Require(System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 1, 1 }) && calls.Contains("restore"),
            "history undoers: a Mod Browser undo whose editor is idle again restores");

        // With a hold, the editors are held for the whole restore and let go before the check; a hold that can't be had puts nothing back.
        string? holdRefusal = null;
        var held = new ModBrowserUndoer(store, () => cache, new CallReloader(calls), folder => calls.Add("flush:" + folder), folder => calls.Add("recheck:" + folder),
            _ => null, folder => { calls.Add("hold:" + folder); return holdRefusal; }, folder => calls.Add("release:" + folder));
        System.IO.File.WriteAllBytes(one, [5]);
        calls.Clear();
        held.UndoAsync(row, null, true, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual([$"flush:{mod}", $"hold:{mod}", "restore", $"release:{mod}", $"recheck:{mod}"]) &&
                System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 1, 1 }),
            "history undoers: a Mod Browser undo holds the mod's editors for the restore: " + string.Join(", ", calls));
        holdRefusal = moving;
        System.IO.File.WriteAllBytes(one, [5]);
        calls.Clear();
        Require(Refusal(() => held.UndoAsync(row, null, true, CancellationToken.None)) == moving &&
                calls.SequenceEqual([$"flush:{mod}", $"hold:{mod}"]) && System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 5 }),
            "history undoers: a Mod Browser undo that can't hold the mod puts nothing back: " + string.Join(", ", calls));
    }

    private sealed class CallReloader(List<string> calls) : InstantEdit.Studio.Services.Check.IModReloader
    {
        public bool Reload(string folderName)
        {
            calls.Add("restore");
            return true;
        }

        public bool IsPresent(string folderName) => true;
    }

    /// <summary> The texture undo's choice: a backup whose mip table the session's restore would rebuild doesn't keep its bytes. </summary>
    private static void CheckKeepsBytes()
    {
        static byte[] Tex(uint firstMip)
        {
            var bytes = new byte[80 + 4 * 4 * 4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x00800000);         // 2D
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0x1450);   // B8G8R8A8
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), 4);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), 4);
            bytes[14] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), firstMip);
            for (var i = 80; i < bytes.Length; i++)
                bytes[i] = (byte)i;
            return bytes;
        }
        Require(TextureFiles.KeepsBytes(Tex(80)) && !TextureFiles.KeepsBytes(Tex(0)),
            "history undoers: a texture whose mip table is right keeps its bytes through the session's restore, one with a bad table doesn't");
    }

    private static void CheckSources(string folder)
    {
        var undoers = Build(new ModBackupStore(folder), out _);
        var undo = new HistoryUndo(new HistoryLog(null), undoers, _ => string.Empty, (_, _) => true);
        Require(Enum.GetValues<HistorySource>().All(undoers.ContainsKey) && undo.Sources.ToHashSet().SetEquals(Enum.GetValues<HistorySource>()),
            $"history undoers: every history source has an undoer ({string.Join(", ", Enum.GetValues<HistorySource>().Where(source => !undoers.ContainsKey(source)))})");
    }

    private static void CheckModel()
    {
        var restores = new List<ModelRestore>();
        string? fails = null;
        string? unregistered = null;
        var undoer = new ModelUndoer((restore, warnings) =>
        {
            restores.Add(restore);
            warnings?.Add($"warned {restore.RelativePath}");
            return Task.FromResult(fails);
        }, _ => Task.FromResult(unregistered));
        var stable = Guid.Parse("4b1e9c27-7a3d-4f60-9e85-2d6c0a8f13b4");
        var point = File("Ring Mod", "chara/ring.mdl", "AA", "AA") with { GamePath = "chara/equipment/e0001/model/ring.mdl", ModStableId = stable };
        var race = File("Ring Mod", "chara/ring_c0201.mdl", "", "CC") with { BackupTargetId = "", BackupName = "", GamePath = "chara/equipment/e0001/model/ring_c0201.mdl" };
        var entry = Entry(HistorySource.RaceExport, point, race);
        undoer.CheckAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        undoer.UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(restores is [var only] && only.ModDirectory == "Ring Mod" && only.FilePath == point.FullPath &&
                only.ModFolder == Path.Combine(point.ModRoot, "Ring Mod") && only.RelativePath == "chara/ring.mdl" && only.GamePath == point.GamePath &&
                only.BackupName == "ring.bak" && only.BackupTargetId == "ab" && only.ModStableId == stable,
            $"history undoers: a race export restores its restore point from the mod's own folder and skips the race file ({restores.Count})");

        restores.Clear();
        var noStable = Entry(HistorySource.ModelImport, point with { ModStableId = null, BeforeHash = "AA", AfterHash = "BB" });
        undoer.UndoAsync(noStable, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(restores is [{ ModStableId: null }], "history undoers: a model file without a stable id passes none");

        var unbacked = Entry(HistorySource.ModelImport, point with { BackupTargetId = "", BackupName = "", BeforeHash = "AA", AfterHash = "BB" });
        Require(Refusal(() => undoer.CheckAsync(unbacked, null, false, CancellationToken.None)) is not null,
            "history undoers: a model file with no backup refuses rather than being skipped");
        var sizes = Entry(HistorySource.SizesExport, race with { BeforeHash = "BB" });
        Require(Refusal(() => undoer.CheckAsync(sizes, null, false, CancellationToken.None)) is not null,
            "history undoers: only a race export's race file may go without a backup");
        var pointless = Entry(HistorySource.RaceExport, point with { BackupTargetId = "", BackupName = "" }, race);
        Require(Refusal(() => undoer.CheckAsync(pointless, null, false, CancellationToken.None)) is not null,
            "history undoers: a race export whose restore point has no backup refuses rather than undoing nothing");
        var noGamePath = Entry(HistorySource.ModelImport, point with { GamePath = "" });
        Require(Refusal(() => undoer.CheckAsync(noGamePath, null, false, CancellationToken.None)) is null,
            "history undoers: only an imported backup is sent to Blender's Backups panel");
        var imported = Entry(HistorySource.ImportedBackup, point with { GamePath = "" });
        Require(Refusal(() => undoer.CheckAsync(imported, null, false, CancellationToken.None)) is not null,
            "history undoers: an imported model backup without a game path refuses");

        unregistered = "The original Penumbra mod is no longer available.";
        restores.Clear();
        Require(Refusal(() => undoer.CheckAsync(noStable, null, false, CancellationToken.None)) == unregistered && restores.Count == 0,
            "history undoers: a model whose mod is no longer registered refuses at the check, before any undo");
        unregistered = null;

        fails = "The backup doesn't match this model.";
        var failWarnings = new List<string>();
        Require(Refusal(() => undoer.UndoAsync(noStable, null, false, CancellationToken.None, failWarnings)) == fails &&
                failWarnings.SequenceEqual(["warned chara/ring.mdl"]),
            "history undoers: a failed model restore throws its message and keeps its warnings");
    }

    private static void CheckPreview()
    {
        var checks = new List<IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)>>();
        var restores = new List<IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)>>();
        var undoer = new PreviewUndoer(pairs => { checks.Add(pairs); return Task.CompletedTask; },
            pairs => { restores.Add(pairs); return Task.FromResult<IReadOnlyList<string>>(["The player wasn't redrawn."]); },
            path => path.EndsWith("ring.mtrl", StringComparison.Ordinal) ? "CC" : "DD");
        var material = File("Ring Mod", "chara/ring.mtrl", "AA", "BB");
        var other = File("Band Mod", "chara/band.mtrl", "AA", "BB") with { BackupTargetId = "cd", BackupName = "band.bak" };
        var entry = Entry(HistorySource.Material, material, other);
        undoer.CheckAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        var warnings = new List<string>();
        undoer.UndoAsync(entry, null, true, CancellationToken.None, warnings).GetAwaiter().GetResult();
        Require(warnings.SequenceEqual(["The player wasn't redrawn."]), "history undoers: a preview restore's warnings reach the run");
        Require(checks is [{ Count: 2 }] && restores is [{ Count: 2 } pairs] &&
                pairs[0].Source is { State: ResourceSourceState.LoadedMod, ModDirectory: "Ring Mod", RelativePath: "chara/ring.mtrl", Sha256: "CC", IsModFile: true } first &&
                first.ActualPath == material.FullPath && pairs[0].Backup is { TargetId: "ab", Name: "ring.bak" } && pairs[1].Backup is { TargetId: "cd", Name: "band.bak" } &&
                pairs[1].Source.Sha256 == "DD" && pairs.All(pair => pair.Source.BackupSha256 == "AA"),
            "history undoers: a preview-family entry checks, then restores every file from its own backup, as the file is now");

        var unbacked = Entry(HistorySource.Heels, material with { BackupName = "" });
        Require(Refusal(() => undoer.CheckAsync(unbacked, null, false, CancellationToken.None)) is not null,
            "history undoers: a preview-family file with no backup refuses");

        // A file the save added (no before-hash, no backup) goes back through the added-file undo, after the restore of the others.
        var calls = new List<string>();
        string? restoreFails = null;
        var adds = new PreviewUndoer(pairs => { calls.Add($"check {pairs.Count}"); return Task.CompletedTask; },
            pairs =>
            {
                calls.Add($"restore {pairs.Count}");
                return restoreFails is null ? NoWarnings : Task.FromException<IReadOnlyList<string>>(new IOException(restoreFails));
            }, _ => "DD",
            files => { calls.Add($"check added {files.Count} {files[0].RelativePath}"); return Task.CompletedTask; },
            (files, at) =>
            {
                calls.Add($"undo added {files.Count} {at == T0}");
                return Task.FromResult<IReadOnlyList<string>>(["ring_n.tex couldn't be deleted."]);
            });
        var addedFile = File("Ring Mod", "chara/ring_n.tex", "", "EE") with { BackupTargetId = "", BackupName = "" };
        var mixed = Entry(HistorySource.FaceAsymmetry, material, addedFile);
        adds.CheckAsync(mixed, null, false, CancellationToken.None).GetAwaiter().GetResult();
        var addedWarnings = new List<string>();
        adds.UndoAsync(mixed, null, false, CancellationToken.None, addedWarnings).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["check 1", "check added 1 chara/ring_n.tex", "restore 1", "undo added 1 True"]) &&
                addedWarnings.SequenceEqual(["ring_n.tex couldn't be deleted."]),
            "history undoers: a preview row's files are all checked, then the others restored, then its added files taken back: " + string.Join(", ", calls));

        calls.Clear();
        restoreFails = "The backup is locked.";
        Require(Refusal(() => adds.UndoAsync(mixed, null, false, CancellationToken.None)) == restoreFails && calls.SequenceEqual(["restore 1"]),
            "history undoers: a restore that fails leaves the added files and their mappings alone: " + string.Join(", ", calls));
        restoreFails = null;

        calls.Clear();
        var addsOnly = Entry(HistorySource.SkinSeam, addedFile);
        adds.CheckAsync(addsOnly, null, false, CancellationToken.None).GetAwaiter().GetResult();
        adds.UndoAsync(addsOnly, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["check added 1 chara/ring_n.tex", "undo added 1 True"]),
            "history undoers: a row that only added files takes them back, with no restore: " + string.Join(", ", calls));
        Require(Refusal(() => undoer.CheckAsync(addsOnly, null, false, CancellationToken.None)) is not null,
            "history undoers: without the added-file undo an added file refuses");

        calls.Clear();
        adds.CheckAsync(Entry(HistorySource.Material, material with { BeforeHash = "" }), null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["check 1"]), "history undoers: a file with a backup is restored, whatever its before-hash");
    }

    private static void CheckImported()
    {
        var models = new List<ModelRestore>();
        var previews = new List<IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)>>();
        var preview = new PreviewUndoer(_ => Task.CompletedTask, pairs => { previews.Add(pairs); return NoWarnings; }, _ => "BB");
        var model = new ModelUndoer((restore, _) => { models.Add(restore); return Task.FromResult<string?>(null); }, _ => Task.FromResult<string?>(null));
        var undoers = HistoryUndoers.Build(preview, model, null!, null!, null!, null!, null!, null!, null!);
        var imported = undoers[HistorySource.ImportedBackup];
        var texture = File("Ring Mod", "chara/ring_d.tex", "AA", "BB");
        var mdl = File("Ring Mod", "chara/ring.mdl", "AA", "BB") with { GamePath = "chara/equipment/e0001/model/ring.mdl" };
        var mixed = Entry(HistorySource.ImportedBackup, texture, mdl);
        imported.CheckAsync(mixed, null, false, CancellationToken.None).GetAwaiter().GetResult();
        imported.UndoAsync(mixed, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(previews is [[{ Source.RelativePath: "chara/ring_d.tex" }]] && models is [{ RelativePath: "chara/ring.mdl" }],
            "history undoers: an imported backup row puts a model back as a model, any other file as a preview save");
        var old = Entry(HistorySource.ImportedBackup, mdl with { GamePath = "" });
        Require(Refusal(() => imported.CheckAsync(old, null, false, CancellationToken.None)) is not null,
            "history undoers: an imported .mdl row without a game path refuses");
    }

    private static void CheckTextureSession()
    {
        var calls = new List<string>();
        var previewChecks = new List<(PreviewSource Source, ManagedBackup Backup)>();
        var previewRestores = new List<(PreviewSource Source, ManagedBackup Backup)>();
        var disk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Hash(string path) => disk.TryGetValue(Path.GetFullPath(path), out var hash) ? hash : string.Empty;
        var preview = new PreviewUndoer(pairs => { previewChecks.AddRange(pairs); return Task.CompletedTask; },
            pairs => { previewRestores.AddRange(pairs); return NoWarnings; }, Hash);
        TextureEditSession? session = null;
        var claimed = false;
        string? unstable = null;
        var undoer = new TextureSessionUndoer(_ => session, _ => claimed,
            (id, version) => { calls.Add($"restore {version?.Backup ?? "original"}"); return Task.CompletedTask; },
            id => { calls.Add("undo replace"); return Task.CompletedTask; },
            s => s.Replacement is { } drop && drop.Hash == s.LastCommittedHash && !s.NeedsMod && !s.Conflict, target => target.BackupName != unstable, preview, Hash);

        var id = Guid.Parse("9f2c6e41-3b8a-4d17-a5c0-7e14b2d93f68");
        var row = new HistoryEntry
        {
            Source = HistorySource.TextureSession, Label = "Texture edit", ModDirectory = "Ring Mod", ModName = "Ring Mod", At = T0, LastAt = T0.AddMinutes(20),
            Record = id.ToString("N"), State = HistoryState.Done,
            Files = [File("Ring Mod", "chara/ring_d.tex", "AA", "CC") with { BackupTargetId = "ab", BackupName = "first.bak" }],
            Saves =
            [
                new HistorySave { At = T0, BeforeHash = "AA", AfterHash = "BB", BackupTargetId = "ab", BackupName = "save0.bak" },
                new HistorySave { At = T0.AddMinutes(20), BeforeHash = "BB", AfterHash = "CC", BackupTargetId = "ab", BackupName = "save1.bak", Replaced = true },
            ],
        };
        var file = row.Files[0].FullPath;
        TextureEditSession Live(string committed, TextureReplacement? drop = null) => new()
        {
            Id = id, ModDirectory = "Ring Mod", ModRoot = Path.Combine(row.Files[0].ModRoot, "Ring Mod"),
            RelativePath = "chara/ring_d.tex", LastCommittedHash = committed, Replacement = drop,
        };

        // A live session whose file holds its last save goes back through its own restore, to the version that save replaced.
        session = Live("CC");
        disk[file] = "CC";
        undoer.CheckAsync(row, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        undoer.UndoAsync(row, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["restore save0.bak"]) && previewRestores.Count == 0,
            $"history undoers: a live texture session is restored to the version before the save ({string.Join(", ", calls)})");

        // The last save a drop the session can still undo: Undo replace.
        calls.Clear();
        session = Live("CC", new TextureReplacement { File = "ring.png", Hash = "CC" });
        undoer.UndoAsync(row, 1, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["undo replace"]), $"history undoers: undoing a drop the session holds goes through Undo replace ({string.Join(", ", calls)})");

        // The session's file changed since its last save: the file is put back from that save's backup instead.
        calls.Clear();
        session = Live("CC");
        disk[file] = "ZZ";
        undoer.CheckAsync(row, 1, true, CancellationToken.None).GetAwaiter().GetResult();
        undoer.UndoAsync(row, 1, true, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.Count == 0 && previewRestores is [{ Backup: { TargetId: "ab", Name: "save1.bak" } } changed] && changed.Source.ActualPath == file &&
                changed.Source.Sha256 == "ZZ",
            "history undoers: a session whose file changed outside is put back from the save's own backup, not the row's first");

        // The session is gone: the same file path, checked and restored from that save's backup.
        previewChecks.Clear();
        previewRestores.Clear();
        session = null;
        disk[file] = "BB";
        undoer.CheckAsync(row, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        undoer.UndoAsync(row, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.Count == 0 && previewChecks is [{ Backup.Name: "save0.bak" }] && previewRestores is [{ Backup.Name: "save0.bak" }],
            "history undoers: a texture row whose session is gone is put back from its save's backup");

        // The check runs before any undo of the run, so it never asks for the file to hold the session's last save.
        session = Live("CC");
        disk[file] = "DD";
        undoer.CheckAsync(row, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        claimed = true;
        Require(Refusal(() => undoer.CheckAsync(row, 0, false, CancellationToken.None)) is not null,
            "history undoers: a texture session open in the Texture Editor refuses");
        claimed = false;
        Require(Refusal(() => undoer.CheckAsync(row, 2, false, CancellationToken.None)) is not null,
            "history undoers: a save the row doesn't have refuses");

        // A backup the session's restore would rewrite (its mip table normalises) is put back byte for byte, even with the session in step.
        calls.Clear();
        previewRestores.Clear();
        session = Live("CC");
        disk[file] = "CC";
        unstable = "save0.bak";
        undoer.UndoAsync(row, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.Count == 0 && previewRestores is [{ Backup.Name: "save0.bak" }],
            "history undoers: a backup the session's restore wouldn't write as it is goes back byte for byte");
        unstable = null;

        // A save over the captured original (no backup) needs a session that can take the restore for the whole run.
        var original = new HistoryEntry
        {
            Source = row.Source, Label = row.Label, ModDirectory = row.ModDirectory, ModName = row.ModName, At = row.At, LastAt = row.At, Record = row.Record,
            State = HistoryState.Done, Files = row.Files,
            Saves = [new HistorySave { At = T0, BeforeHash = "AA", AfterHash = "BB" }],
        };
        session = Live("BB");
        undoer.CheckAsync(original, 0, false, CancellationToken.None).GetAwaiter().GetResult();
        session = Live("BB") with { Conflict = true };
        Require(Refusal(() => undoer.CheckAsync(original, 0, false, CancellationToken.None)) is not null,
            "history undoers: a save with no backup refuses when the session is in conflict, before the run");
        session = Live("BB") with { NeedsMod = true };
        Require(Refusal(() => undoer.CheckAsync(original, 0, false, CancellationToken.None)) is not null,
            "history undoers: and when the session has no mod to restore into");
    }

    private static void CheckCompression()
    {
        var calls = new List<string>();
        var result = new CompressionRestore(1, [], [], []);
        string? refused = null;
        var undoer = new CompressionUndoer((run, overwrite) =>
        {
            calls.Add($"run {run:N}{(overwrite ? " overwrite" : "")}");
            return Task.FromResult(result);
        }, (files, overwrite) =>
        {
            calls.Add($"files {string.Join("|", files.Select(Path.GetFileName))}");
            return Task.FromResult(result);
        }, (run, files) =>
        {
            calls.Add($"check {(run == Guid.Empty ? string.Join("|", files.Select(Path.GetFileName)) : run.ToString("N"))}");
            return refused;
        });
        var run = Guid.Parse("e3a7c1d5-62b9-4f08-8d4e-1a5f9b2c7e30");
        var entry = Entry(HistorySource.Compression, File("Ring Mod", "a/one_d.tex", "AA", "BB"));
        entry.Record = run.ToString("N");
        undoer.UndoAsync(entry, null, true, CancellationToken.None).GetAwaiter().GetResult();
        var imported = Entry(HistorySource.Compression, File("Ring Mod", "a/one_d.tex", "AA", "BB"), File("Ring Mod", "a/two_d.tex", "AA", "BB"));
        imported.Record = Guid.Empty.ToString("N");
        undoer.UndoAsync(imported, null, false, CancellationToken.None).GetAwaiter().GetResult();
        undoer.CheckAsync(imported, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual([$"run {run:N} overwrite", "files one_d.tex|two_d.tex", "check one_d.tex|two_d.tex"]),
            $"history undoers: a compression run is restored by its id, an imported row by its own files, never by an empty id ({string.Join(", ", calls)})");

        result = new CompressionRestore(1, [], [], ["Ring Mod: a/one_d.tex: the mod wasn't reloaded"]);
        var warnings = new List<string>();
        undoer.UndoAsync(entry, null, false, CancellationToken.None, warnings).GetAwaiter().GetResult();
        Require(warnings.SequenceEqual(["Ring Mod: a/one_d.tex: the mod wasn't reloaded"]), "history undoers: a compression restore's warnings reach the run");

        result = new CompressionRestore(0, [], ["Ring Mod: a/one_d.tex: its backup is missing or damaged"], ["Ring Mod: a/two_d.tex: the mod wasn't reloaded"]);
        warnings.Clear();
        Require(Refusal(() => undoer.UndoAsync(entry, null, false, CancellationToken.None, warnings)) == "Ring Mod: a/one_d.tex: its backup is missing or damaged" &&
                warnings.SequenceEqual(["Ring Mod: a/two_d.tex: the mod wasn't reloaded"]),
            "history undoers: a texture that couldn't be restored throws, and the restore's warnings are kept");
        result = new CompressionRestore(0, ["Ring Mod: a/one_d.tex"], [], []);
        Require(Refusal(() => undoer.UndoAsync(entry, null, false, CancellationToken.None)) is not null,
            "history undoers: a texture left as it is because it changed throws");
        refused = "Its backups are no longer listed.";
        Require(Refusal(() => undoer.CheckAsync(entry, null, false, CancellationToken.None)) == refused,
            "history undoers: a compression run no longer listed refuses at the check");

        var groups = new List<DateTimeOffset>();
        string? refitRefused = null;
        var refit = new RefitUndoer((at, _) =>
        {
            groups.Add(at);
            return Task.FromResult(new CompressionRestore(0, [], [], ["Hair Mod wasn't reloaded"], 1));
        }, _ => refitRefused);
        var at = new DateTimeOffset(2026, 11, 21, 12, 0, 0, 123, TimeSpan.Zero).AddTicks(4567);
        var group = Entry(HistorySource.Refit, File("Hair Mod", "chara/hair.mdl", "AA", "BB"));
        group.Record = at.ToString("O");
        refit.CheckAsync(group, null, false, CancellationToken.None).GetAwaiter().GetResult();
        var refitWarnings = new List<string>();
        refit.UndoAsync(group, null, false, CancellationToken.None, refitWarnings).GetAwaiter().GetResult();
        Require(groups is [var asked] && asked == at && asked.Ticks == at.Ticks, "history undoers: a refit row restores the group of its exact time");
        Require(refitWarnings.SequenceEqual(["Hair Mod wasn't reloaded"]), "history undoers: a refit restore's warnings reach the run");
        refitRefused = "The cache folder can't be opened. Choose another one in Settings.";
        Require(Refusal(() => refit.CheckAsync(group, null, false, CancellationToken.None)) == refitRefused,
            "history undoers: a refit whose list can't be written refuses at the check");
    }

    private static void CheckAnimation()
    {
        string? refusal = null;
        Task? started = null;
        var undone = false;
        var undoer = new AnimationUndoer(new InlineThread(), _ => refusal, _ => null, _ => new OpenClipsUndoing(() => true), (_, _) => started, _ => undone, () => "The mod changed after this save.");
        var entry = Entry(HistorySource.Animation, File("Ring Poses", "chara/pose.pap", "AA", "BB"));
        undoer.CheckAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        refusal = "Its edit record expired.";
        Require(Refusal(() => undoer.CheckAsync(entry, null, false, CancellationToken.None)) == refusal, "history undoers: an animation without its record refuses");
        Require(Refusal(() => undoer.UndoAsync(entry, null, false, CancellationToken.None)) == refusal, "history undoers: an animation undo checks again in its own visit");
        refusal = null;

        Require(Refusal(() => undoer.UndoAsync(entry, null, false, CancellationToken.None)) is not null,
            "history undoers: an animation undo while the editor is busy throws");
        started = Task.CompletedTask;
        Require(Refusal(() => undoer.UndoAsync(entry, null, false, CancellationToken.None)) == "The mod changed after this save.",
            "history undoers: an animation undo whose journal isn't undone after it throws the editor's status");
        undone = true;
        undoer.UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(Refusal(() => undoer.CheckAsync(entry, null, true, CancellationToken.None)) is { Length: > 0 },
            "history undoers: an animation undo never overwrites a file changed since");
    }

    private static void CheckAnimationTimelineHooks()
    {
        const string block = "Save or undo your changes to this timeline first.";
        var calls = new List<string>();
        string? openBlock = block;
        var undoer = new AnimationUndoer(new InlineThread(), _ => { calls.Add("refusal"); return null; }, _ => { calls.Add("openBlock"); return openBlock; },
            _ => { calls.Add("undoing"); return new OpenClipsUndoing(() => true); },
            (_, prepare) => { calls.Add("start"); prepare(); return Task.CompletedTask; }, _ => true, () => string.Empty);
        var entry = Entry(HistorySource.Animation, File("Ring Poses", "chara/pose.pap", "AA", "BB"));
        Require(Refusal(() => undoer.CheckAsync(entry, null, false, CancellationToken.None)) == block,
            "history undoers: an animation undo refuses with the Timeline's text while an open clip it wrote has changes");
        calls.Clear();
        Require(Refusal(() => undoer.UndoAsync(entry, null, false, CancellationToken.None)) == block && !calls.Contains("undoing") && !calls.Contains("start"),
            "history undoers: a blocked animation undo prepares nothing and never starts");
        openBlock = null;
        calls.Clear();
        undoer.UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(calls.SequenceEqual(["refusal", "openBlock", "start", "undoing"]),
            "history undoers: an animation undo checks, then starts, which prepares the open clips, in one visit");

        // The checks that pass but a job that can't start prepare nothing.
        calls.Clear();
        var busy = new AnimationUndoer(new InlineThread(), _ => null, _ => null, _ => { calls.Add("undoing"); return new OpenClipsUndoing(() => true); },
            (_, _) => null, _ => true, () => string.Empty);
        Require(Refusal(() => busy.UndoAsync(entry, null, false, CancellationToken.None)) is not null && calls.Count == 0,
            "history undoers: an animation undo whose job can't start prepares no open clip");

        // A step whose open clips are still busy after the job waits for them instead of refusing, so the next chain step finds them settled.
        var frames = 0;
        var gate = new InlineThread();
        var settledAfter = 3;
        var checks = 0;
        var chain = new AnimationUndoer(gate, _ => null, _ => { checks++; return null; }, _ => new OpenClipsUndoing(() => frames >= settledAfter),
            (_, prepare) => { prepare(); return Task.CompletedTask; }, _ => true, () => string.Empty);
        gate.OnFrame = () => frames++;
        chain.UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        Require(frames == settledAfter && checks == 1, "history undoers: an animation undo waits for the open clips to settle before the next step");
        frames = 0;
        settledAfter = int.MaxValue;
        var impatient = new AnimationUndoer(gate, _ => null, _ => null, _ => new OpenClipsUndoing(() => false), (_, prepare) => { prepare(); return Task.CompletedTask; },
            _ => true, () => string.Empty, TimeSpan.Zero);
        Require(Refusal(() => impatient.UndoAsync(entry, null, false, CancellationToken.None)) == AnimationUndoer.WaitForSave,
            "history undoers: open clips that never settle stop the run with the wait text");
    }

    /// <summary>
    /// Undo both over two saves of a clip open in the Timeline, the newer one layered: its undo carries the layers back as unsaved edits, and the
    /// older save's step of the same run drops them and runs. A clip with your own changes before the run still refuses at once, and what one run
    /// carried back is never dropped by a later run. When the older save's undo fails or never starts, the layers it dropped come back.
    /// </summary>
    private static void CheckAnimationChainCarry()
    {
        const string block = "Save or undo your changes to this timeline first.";
        const string failed = "The mod changed after this save.";
        var userDirty = false;
        var carriedDirty = false;
        var started = new List<string>();
        var drops = 0;
        var putBacks = 0;
        var olderFails = false;
        var olderNeverStarts = false;
        var disk = "CC";
        var undoer = new AnimationUndoer(new InlineThread(), _ => null, _ => userDirty || carriedDirty ? block : null,
            // The newer save's undo brings its layers back; a later step may drop them while they are all that blocks it, and put them back.
            entry => new OpenClipsUndoing(() => true, () => entry.Label == "Newer" && carriedDirty
                ? _ => userDirty ? null : () =>
                {
                    drops++;
                    carriedDirty = false;
                    return () =>
                    {
                        putBacks++;
                        carriedDirty = true;
                    };
                }
                : null),
            (entry, prepare) =>
            {
                prepare();
                if (entry.Label == "Older" && olderNeverStarts)
                    return null;
                started.Add(entry.Label);
                if (entry.Label == "Newer")
                    carriedDirty = true;
                return Task.CompletedTask;
            }, entry => !(olderFails && entry.Label == "Older"), () => failed);
        var undoers = new Dictionary<HistorySource, IHistoryUndoer> { [HistorySource.Animation] = undoer, [HistorySource.AnimationBatch] = undoer };
        (HistoryUndo Undo, HistoryEntry Older, HistoryEntry Newer) Saves()
        {
            var log = new HistoryLog(null);
            var older = Entry(HistorySource.Animation, File("Ring Poses", "chara/pose.pap", "AA", "BB"));
            older.Label = "Older";
            var newer = Entry(HistorySource.Animation, File("Ring Poses", "chara/pose.pap", "BB", "CC"));
            newer.Label = "Newer";
            newer.At = newer.LastAt = T0.AddMinutes(10);
            log.Add(older);
            log.Add(newer);
            return (new HistoryUndo(log, undoers, _ => disk, (_, _) => true), older, newer);
        }
        HistoryRunResult Run(HistoryUndo undo, Guid id, bool chain) => undo.RunAsync(undo.Plan(id), chain, false, CancellationToken.None).GetAwaiter().GetResult();

        var (both, older, _) = Saves();
        var result = Run(both, older.Id, chain: true);
        Require(result is { Undone: 2, Of: 2, Stopped: null } && started.SequenceEqual(["Newer", "Older"]) && drops == 1 && !carriedDirty,
            $"history undoers: Undo both drops the layers the newer save's undo carried back and undoes the older save too ({result}, {string.Join(", ", started)}, {drops})");

        started.Clear();
        drops = 0;
        carriedDirty = false;
        userDirty = true;
        var (dirty, dirtyOlder, _) = Saves();
        result = Run(dirty, dirtyOlder.Id, chain: true);
        Require(result is { Undone: 0, Stopped: "Newer: " + block } && started.Count == 0 && drops == 0,
            $"history undoers: a clip with your own changes before the run refuses at the first step and nothing runs ({result})");

        started.Clear();
        userDirty = false;
        var (single, singleOlder, singleNewer) = Saves();
        result = Run(single, singleNewer.Id, chain: false);
        disk = "BB";
        var later = Run(single, singleOlder.Id, chain: false);
        Require(result is { Undone: 1, Stopped: null } && later is { Undone: 0, Stopped: "Older: " + block } && started.SequenceEqual(["Newer"]) && drops == 0,
            $"history undoers: layers one run carried back stay for a later run's undo, which refuses as today ({later})");

        // Undo both whose older step fails after dropping the layers: they come back as unsaved edits on the clip.
        started.Clear();
        carriedDirty = false;
        disk = "CC";
        olderFails = true;
        var (failing, failingOlder, _) = Saves();
        result = Run(failing, failingOlder.Id, chain: true);
        Require(result is { Undone: 1, Of: 2, Stopped: { } failedStop } && failedStop.StartsWith("Older: " + failed, StringComparison.Ordinal) &&
                started.SequenceEqual(["Newer", "Older"]) && drops == 1 && putBacks == 1 && carriedDirty,
            $"history undoers: a failed older step puts back the layers it dropped ({result}, {drops}, {putBacks})");

        // The same when the older step's job never starts after the drop.
        started.Clear();
        drops = 0;
        putBacks = 0;
        carriedDirty = false;
        olderFails = false;
        olderNeverStarts = true;
        var (stuck, stuckOlder, _) = Saves();
        result = Run(stuck, stuckOlder.Id, chain: true);
        Require(result is { Undone: 1, Of: 2, Stopped: { } stuckStop } && stuckStop.StartsWith("Older: ", StringComparison.Ordinal) &&
                started.SequenceEqual(["Newer"]) && drops == 1 && putBacks == 1 && carriedDirty,
            $"history undoers: an older step that never starts puts back the layers it dropped ({result}, {drops}, {putBacks})");
    }

    /// <summary>A game thread that runs everything at once and counts a frame as done at once.</summary>
    private sealed class InlineThread : IGameThread
    {
        public Action? OnFrame { get; set; }

        public Task<T> Run<T>(Func<T> work)
        {
            try { return Task.FromResult(work()); }
            catch (Exception error) { return Task.FromException<T>(error); }
        }

        public Task NextFrame()
        {
            OnFrame?.Invoke();
            return Task.CompletedTask;
        }
    }

    private static void CheckModBrowser(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var mod = Path.Combine(folder, "mods", "Ring Mod");
        var cache = Path.Combine(folder, "cache");
        Directory.CreateDirectory(Path.Combine(mod, "x"));
        Directory.CreateDirectory(cache);
        var one = Path.Combine(mod, "x", "one.tex");
        System.IO.File.WriteAllBytes(one, [1, 1]);
        var store = new ModBackupStore(Path.Combine(folder, "config"));
        store.Load();
        // The history as the plugin connects it: each recorded operation is an entry.
        var log = new HistoryLog(Path.Combine(folder, "history"));
        store.Recorded += entry => log.Add(HistoryEntries.ModBrowser(entry));
        var restoredEvents = 0;
        store.Restored += _ => restoredEvents++;
        using (var operation = store.Begin(mod, Guid.Parse("2c8f5a13-9e47-4b6d-81a0-d3f7e5b9c246"), "Applied 1 fix", cache))
        {
            operation.Keep("x/one.tex");
            System.IO.File.WriteAllBytes(one, [9]);
            operation.Commit();
        }
        var row = log.Entries.Single();
        var reloader = new FakeReloader();
        var undoer = new ModBrowserUndoer(store, () => cache, reloader, _ => { }, _ => { });
        undoer.CheckAsync(row, null, false, CancellationToken.None).GetAwaiter().GetResult();

        System.IO.File.WriteAllBytes(one, [7]);
        Require(Refusal(() => undoer.UndoAsync(row, null, false, CancellationToken.None)) is not null &&
                System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 7 }),
            "history undoers: a Mod Browser file changed since isn't put back without overwrite, and says so");
        undoer.UndoAsync(row, null, true, CancellationToken.None).GetAwaiter().GetResult();
        Require(System.IO.File.ReadAllBytes(one).SequenceEqual(new byte[] { 1, 1 }) && reloader.ReloadCalls == 1,
            "history undoers: with overwrite the Mod Browser's restore puts the file back and reloads the mod");
        Require(log.Entries.Count == 1 && restoredEvents == 0,
            "history undoers: a Mod Browser undo adds no history entry and raises no Restored");

        var unknown = Entry(HistorySource.ModBrowser, row.Files[0]);
        unknown.Record = Guid.NewGuid().ToString("N");
        Require(Refusal(() => undoer.CheckAsync(unknown, null, false, CancellationToken.None)) is not null,
            "history undoers: a Mod Browser row whose operation is gone refuses");
        var noCache = new ModBrowserUndoer(store, () => throw new IOException("The drive is gone."), reloader, _ => { }, _ => { });
        Require(Refusal(() => noCache.CheckAsync(row, null, false, CancellationToken.None)) is not null,
            "history undoers: a Mod Browser undo without its cache folder refuses");

        // The Mod Browser's own Restore marks the row undone through the Restored event, as the plugin connects it.
        var second = Path.Combine(mod, "x", "two.tex");
        System.IO.File.WriteAllBytes(second, [2]);
        using (var operation = store.Begin(mod, Guid.Empty, "Applied 1 fix", cache))
        {
            operation.Keep("x/two.tex");
            System.IO.File.WriteAllBytes(second, [8]);
            operation.Commit();
        }
        var other = log.Entries.Single(entry => entry.Id != row.Id);
        store.Restored += entry => HistoryUndoers.MarkModBrowserRestored(log, entry.Id, T0);
        store.Restore(Guid.ParseExact(other.Record, "N"), mod, cache, reloader);
        Require(restoredEvents == 1 && log.Entries.Single(entry => entry.Id == other.Id) is { State: HistoryState.Undone } &&
                log.Entries.Single(entry => entry.Id == row.Id).State == HistoryState.Done,
            "history undoers: the Mod Browser's own Restore marks its history row undone");

        var gone = Path.Combine(folder, "mods", "Band Mod");
        Directory.CreateDirectory(gone);
        System.IO.File.WriteAllBytes(Path.Combine(gone, "band.tex"), [3]);
        using (var operation = store.Begin(gone, Guid.Empty, "Applied 1 fix", cache))
        {
            operation.Keep("band.tex");
            System.IO.File.WriteAllBytes(Path.Combine(gone, "band.tex"), [4]);
            operation.Commit();
        }
        Directory.Delete(gone, recursive: true);
        var orphan = log.Entries.Single(entry => entry.ModDirectory == "Band Mod");
        Require(Refusal(() => undoer.CheckAsync(orphan, null, true, CancellationToken.None)) is not null && !Directory.Exists(gone),
            "history undoers: a Mod Browser row whose mod folder is gone refuses");

        var readOnly = new ModBackupStore(Path.Combine(folder, "config"), readOnly: true);
        readOnly.Load();
        Require(Refusal(() => new ModBrowserUndoer(readOnly, () => cache, reloader, _ => { }, _ => { }).CheckAsync(row, null, false, CancellationToken.None)) ==
                CacheFolderRules.UnavailableMessage,
            "history undoers: a Mod Browser undo whose list can't be written refuses at the check");
    }

    private static IReadOnlyDictionary<HistorySource, IHistoryUndoer> Build(ModBackupStore store, out PreviewUndoer preview)
    {
        preview = new PreviewUndoer(_ => Task.CompletedTask, _ => NoWarnings, _ => string.Empty);
        return HistoryUndoers.Build(preview, new ModelUndoer((_, _) => Task.FromResult<string?>(null), _ => Task.FromResult<string?>(null)),
            new TextureSessionUndoer(_ => null, _ => false, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, _ => false, _ => true, preview, _ => string.Empty),
            new CompressionUndoer((_, _) => Task.FromResult(new CompressionRestore(0, [], [], [])), (_, _) => Task.FromResult(new CompressionRestore(0, [], [], [])),
                (_, _) => null),
            new RefitUndoer((_, _) => Task.FromResult(new CompressionRestore(0, [], [], [])), _ => null),
            new AnimationUndoer(new InlineThread(), _ => null, _ => null, _ => new OpenClipsUndoing(() => true), (_, _) => Task.CompletedTask, _ => true, () => string.Empty),
            new ModBrowserUndoer(store, () => string.Empty, new FakeReloader(), _ => { }, _ => { }), new SoundLibraryUndoer(_ => null, _ => { }),
            new PhysicsUndoer(_ => Task.FromResult<string?>(null), _ => Task.FromResult<IReadOnlyList<string>>([])));
    }

    /// <summary> The message a call throws (synchronously or from its task), or null when it doesn't. </summary>
    private static string? Refusal(Func<Task> call)
    {
        try
        {
            call().GetAwaiter().GetResult();
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    private static HistoryFile File(string mod, string relative, string before, string after) => new()
    {
        ModDirectory = mod, ModName = mod, ModRoot = Path.Combine(Path.GetTempPath(), "history-undoer-mods"), RelativePath = relative,
        BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = "ring.bak",
    };

    private static HistoryEntry Entry(HistorySource source, params HistoryFile[] files) => new()
    {
        Source = source, Label = source.ToString(), ModDirectory = files[0].ModDirectory, ModName = files[0].ModName, At = T0, LastAt = T0,
        Files = [.. files], Record = Guid.NewGuid().ToString("N"), State = HistoryState.Done,
    };
}
