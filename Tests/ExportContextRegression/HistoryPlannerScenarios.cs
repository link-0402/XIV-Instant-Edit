using InstantEdit.Services.History;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The undo planner: what an undo of an entry would take, from in-memory entries and a made-up disk. </summary>
internal static class HistoryPlannerScenarios
{
    private static readonly string Mods = Path.Combine("C:\\", "Mods");
    private static readonly DateTimeOffset T0 = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    public static void Run()
    {
        CheckSingle();
        CheckChain();
        CheckChanged();
        CheckExpired();
        CheckAlreadyUndone();
        CheckTexture();
        CheckModels();
        CheckPaths();
        CheckKeptOriginal();
        CheckOdd();
        CheckQueue();
    }

    private static void CheckQueue()
    {
        var queue = new HistoryWriteQueue();
        var order = new List<int>();
        using var gate = new ManualResetEventSlim();
        queue.Enqueue(() => gate.Wait(TimeSpan.FromSeconds(10)));
        for (var i = 0; i < 50; i++)
        {
            var n = i;
            queue.Enqueue(() => { lock (order) order.Add(n); });
        }
        Require(!queue.Drain(TimeSpan.FromMilliseconds(50)) && order.Count == 0, "history writes: a drain gives up on a write still running");
        gate.Set();
        Require(queue.Drain(TimeSpan.FromSeconds(5)) && order.SequenceEqual(Enumerable.Range(0, 50)),
            $"history writes: queued writes all run, in the order they were queued ({order.Count})");
        queue.Enqueue(() => throw new InvalidOperationException("A write that fails."));
        queue.Enqueue(() => { lock (order) order.Add(99); });
        Require(queue.Drain(TimeSpan.FromSeconds(5)) && order[^1] == 99, "history writes: a write that throws doesn't stop the next");
    }

    private static void CheckSingle()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"));
        var plan = Plan([a], a, Disk(("ring.mtrl", "BB")));
        Require(plan is { Verdict: HistoryVerdict.Ready, Reason: null } && plan.Steps.SequenceEqual([a]) && plan.Changed.Count == 0 &&
                plan.Operations.SequenceEqual([new HistoryUndoOp(a, null)]),
            $"history planner: a lone entry whose file holds its save is ready, one operation ({plan.Verdict}, {Ops(plan)})");
    }

    private static void CheckChain()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"));
        var b = Entry(HistorySource.Material, 10, Mtrl("BB", "CC"));
        var plan = Plan([a, b], a, Disk(("ring.mtrl", "CC")));
        Require(plan.Verdict == HistoryVerdict.NeedsChain && plan.Steps.SequenceEqual([b, a]) && plan.Changed.Count == 0,
            $"history planner: a newer entry on the same file chains, newest first ({plan.Verdict}, {plan.Steps.Count})");
        var undone = Entry(HistorySource.Material, 20, Mtrl("CC", "DD"));
        undone.State = HistoryState.Undone;
        Require(Plan([a, b, undone], a, Disk(("ring.mtrl", "CC"))).Steps.SequenceEqual([b, a]), "history planner: an undone entry doesn't chain");

        // B shares Y with C, newer still; D wrote Y before B overwrote it, so undoing B leaves D's change and D stays out.
        var x = Entry(HistorySource.Material, 0, Mtrl("X0", "X1", "x.mtrl"));
        var d = Entry(HistorySource.Material, 5, Mtrl("Y0", "Y1", "y.mtrl"));
        var bxy = Entry(HistorySource.Material, 10, Mtrl("X1", "X2", "x.mtrl"), Mtrl("Y1", "Y2", "y.mtrl"));
        var c = Entry(HistorySource.Material, 20, Mtrl("Y2", "Y3", "y.mtrl"));
        var three = Plan([x, d, bxy, c], x, Disk(("x.mtrl", "X2"), ("y.mtrl", "Y3")));
        Require(three.Verdict == HistoryVerdict.NeedsChain && three.Steps.SequenceEqual([c, bxy, x]),
            $"history planner: an entry on another file of a newer step joins, one older than that step doesn't ({three.Steps.Count})");
    }

    private static void CheckChanged()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"));
        var plan = Plan([a], a, Disk(("ring.mtrl", "ZZ")));
        Require(plan.Verdict == HistoryVerdict.ChangedOutside && plan.Changed.SequenceEqual([a.Files[0]]),
            $"history planner: a file that holds something else is changed outside ({plan.Verdict})");

        var idle = Entry(HistorySource.Animation, 0, Mtrl("AA", "BB", "idle.pap"));
        var refused = Plan([idle], idle, Disk(("idle.pap", "ZZ")));
        Require(refused is { Verdict: HistoryVerdict.Refused, Reason: not null },
            $"history planner: an animation file changed outside refuses ({refused.Verdict}, {refused.Reason})");
        var batch = Entry(HistorySource.AnimationBatch, 10, Mtrl("BB", "CC", "idle.pap"));
        var chained = Plan([a, batch], a, Disk(("ring.mtrl", "BB"), ("idle.pap", "CC")));
        Require(chained.Verdict == HistoryVerdict.Ready, "history planner: an animation step on another file doesn't chain");

        // A batch undo that stopped after its first actor: that file is back, the others still hold the batch's saves.
        var actors = Entry(HistorySource.AnimationBatch, 0, Mtrl("AA", "BB", "one.pap"), Mtrl("CC", "DD", "two.pap"), Mtrl("", "EE", "added.pap") with { BackupTargetId = "", BackupName = "" });
        var partly = Plan([actors], actors, Disk(("one.pap", "AA"), ("two.pap", "DD")));
        Require(partly is { Verdict: HistoryVerdict.Ready, Changed.Count: 0 },
            $"history planner: a batch undone part-way can be undone the rest of the way ({partly.Verdict}, {partly.Reason})");
        var foreign = Plan([actors], actors, Disk(("one.pap", "AA"), ("two.pap", "ZZ")));
        Require(foreign is { Verdict: HistoryVerdict.Refused, Reason: not null },
            $"history planner: a batch file that holds something else still refuses ({foreign.Verdict}, {foreign.Reason})");
        Require(Plan([actors], actors, Disk(("one.pap", "AA"), ("two.pap", "CC"))).Verdict == HistoryVerdict.AlreadyUndone,
            "history planner: a batch whose files are all back is undone");

        var imported = Entry(HistorySource.ImportedBackup, 0, Mtrl("AA", ""));
        imported.Imported = true;
        var present = Plan([imported], imported, Disk(("ring.mtrl", "BB")));
        Require(present.Verdict == HistoryVerdict.ChangedOutside && present.Changed.Count == 1,
            $"history planner: an imported step whose after is absent, with the file there, is changed outside ({present.Verdict})");
        Require(Plan([imported], imported, Disk()).Verdict == HistoryVerdict.Ready, "history planner: an imported step whose file is absent as recorded is ready");

        var gapOld = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"));
        var gapNew = Entry(HistorySource.Material, 10, Mtrl("CC", "DD"));
        var gap = Plan([gapOld, gapNew], gapOld, Disk(("ring.mtrl", "DD")));
        Require(gap.Verdict == HistoryVerdict.ChangedOutside && gap.Steps.SequenceEqual([gapNew, gapOld]) && gap.Changed.SequenceEqual([gapNew.Files[0]]),
            $"history planner: a write between two steps lists the newer step's file ({gap.Verdict}, {gap.Changed.Count})");
        var animOld = Entry(HistorySource.Animation, 0, Mtrl("AA", "BB", "idle.pap"));
        var animNew = Entry(HistorySource.Animation, 10, Mtrl("CC", "DD", "idle.pap"));
        Require(Plan([animOld, animNew], animOld, Disk(("idle.pap", "DD"))).Verdict == HistoryVerdict.Refused,
            "history planner: a write between two animation steps refuses");
        var materialNew = Entry(HistorySource.Material, 10, Mtrl("CC", "DD", "idle.pap"));
        Require(Plan([animOld, materialNew], animOld, Disk(("idle.pap", "DD"))).Verdict == HistoryVerdict.Refused,
            "history planner: a write between an older animation step and a newer step of another kind refuses");
        var materialOld = Entry(HistorySource.Material, 0, Mtrl("AA", "BB", "idle.pap"));
        var reverse = Plan([materialOld, animNew], materialOld, Disk(("idle.pap", "DD")));
        Require(reverse.Verdict == HistoryVerdict.ChangedOutside && reverse.Changed.SequenceEqual([animNew.Files[0]]),
            $"history planner: a write between an older step of another kind and a newer animation step asks ({reverse.Verdict})");
    }

    private static void CheckExpired()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"));
        var plan = HistoryPlanner.Plan([a], a.Id, null, Disk(("ring.mtrl", "BB")), (_, _) => false);
        Require(plan is { Verdict: HistoryVerdict.Expired, Reason: not null }, $"history planner: a step whose backup is gone is expired ({plan.Verdict})");
        var added = Entry(HistorySource.Material, 0, Mtrl("", "BB"));
        Require(HistoryPlanner.Plan([added], added.Id, null, Disk(("ring.mtrl", "BB")), (_, _) => false).Verdict == HistoryVerdict.Ready,
            "history planner: a file the save added needs no backup");
        var compressed = Entry(HistorySource.Compression, 0, Mtrl("AA", "BB", "ring_d.tex") with { BackupName = "", BackupTargetId = "", BackupPath = Path.Combine(Mods, "b.tex") });
        Require(HistoryPlanner.Plan([compressed], compressed.Id, null, Disk(("ring_d.tex", "BB")), (_, _) => false).Verdict == HistoryVerdict.Expired,
            "history planner: a compression backup kept by its path expires");
        var browser = Entry(HistorySource.ModBrowser, 0, Mtrl("AA", "BB") with { BackupName = "", BackupTargetId = "" });
        Require(HistoryPlanner.Plan([browser], browser.Id, null, Disk(("ring.mtrl", "BB")), (_, _) => false).Verdict == HistoryVerdict.Expired,
            "history planner: a Mod Browser backup kept by its hash expires");
    }

    private static void CheckAlreadyUndone()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"), Mtrl("CC", "DD", "band.mtrl"));
        Require(Plan([a], a, Disk(("ring.mtrl", "AA"), ("band.mtrl", "CC"))).Verdict == HistoryVerdict.AlreadyUndone,
            "history planner: files back at their before hashes are already undone");
        Require(Plan([a], a, Disk(("ring.mtrl", "AA"), ("band.mtrl", "DD"))).Verdict == HistoryVerdict.ChangedOutside,
            "history planner: one file back is not undone");
        a.State = HistoryState.Undone;
        Require(Plan([a], a, Disk()).Verdict == HistoryVerdict.AlreadyUndone, "history planner: an undone entry is already undone");
    }

    private static void CheckTexture()
    {
        var file = Mtrl("AA", "DD", "ring_d.tex") with { BackupName = "save0.bak" };
        var texture = Entry(HistorySource.TextureSession, 30, file);
        texture.Saves =
        [
            Save(10, "AA", "BB", "save0.bak"),
            Save(20, "BB", "CC", "save1.bak"),
            Save(30, "CC", "DD", "save2.bak"),
        ];
        var between = Entry(HistorySource.ImportedBackup, 25, Mtrl("CC", "CC", "ring_d.tex"));
        var after = Entry(HistorySource.Compression, 40, Mtrl("DD", "EE", "ring_d.tex") with { BackupPath = "c.tex" });
        var disk = Disk(("ring_d.tex", "EE"));
        var plan = HistoryPlanner.Plan([texture, between, after], texture.Id, 2, disk, (_, _) => true);
        Require(plan.Verdict == HistoryVerdict.NeedsChain && plan.Steps.SequenceEqual([after, texture]) && plan.Save == 2 &&
                plan.StepSaves.SequenceEqual([null, 2]),
            $"history planner: going back to before save 2 chains only entries later than save 2 ({plan.Verdict}, {plan.Steps.Count})");
        var one = HistoryPlanner.Plan([texture, between, after], texture.Id, 1, disk, (_, _) => true);
        Require(one.Verdict == HistoryVerdict.NeedsChain && one.Changed.Count == 0 && one.Steps.SequenceEqual([after, between, texture]) &&
                one.StepSaves.SequenceEqual([null, null, 1]),
            $"history planner: an entry between a texture row's saves chains where it falls, with no gap ({one.Verdict}, {one.Changed.Count})");
        Require(one.Operations.SequenceEqual([new HistoryUndoOp(after, null), new HistoryUndoOp(texture, 2), new HistoryUndoOp(between, null), new HistoryUndoOp(texture, 1)]),
            $"history planner: a texture row around another step's write is taken back once on each side of it ({Ops(one)})");
        var straddle = HistoryPlanner.Plan([texture, between, after], texture.Id, 1, disk, (_, f) => f.BackupName != "save2.bak");
        Require(straddle.Verdict == HistoryVerdict.Expired, $"history planner: a texture row taken back twice needs both saves' backups ({straddle.Verdict})");
        Require(plan.Operations.SequenceEqual([new HistoryUndoOp(after, null), new HistoryUndoOp(texture, 2)]),
            $"history planner: a texture row whose saves are all on one side is taken back once ({Ops(plan)})");

        // An editor save, a compression of the file, another editor save: back to the original undoes the compression too.
        var edited = Entry(HistorySource.TextureSession, 30, Mtrl("AA", "DD", "ring_d.tex") with { BackupName = "save0.bak" });
        edited.Saves = [Save(10, "AA", "BB", "save0.bak"), Save(30, "CC", "DD", "save1.bak")];
        var compression = Entry(HistorySource.Compression, 20, Mtrl("BB", "CC", "ring_d.tex") with { BackupPath = "c.tex" });
        var original = HistoryPlanner.Plan([edited, compression], edited.Id, null, Disk(("ring_d.tex", "DD")), (_, _) => true);
        Require(original.Verdict == HistoryVerdict.NeedsChain && original.Changed.Count == 0 && original.Steps.SequenceEqual([compression, edited]) &&
                original.StepSaves.SequenceEqual([null, 0]),
            $"history planner: a step written between a texture row's saves chains with no gap ({original.Verdict}, {original.Changed.Count})");
        Require(original.Operations.SequenceEqual([new HistoryUndoOp(edited, 1), new HistoryUndoOp(compression, null), new HistoryUndoOp(edited, 0)]),
            $"history planner: back to the original undoes the later save, the compression, then the first save ({Ops(original)})");

        // A texture row that joins goes back to before its first save after the step: that save's backup, not the oldest one's.
        var first = Entry(HistorySource.Compression, 15, Mtrl("AA", "BB", "ring_d.tex") with { BackupPath = "c.tex" });
        var joined = Entry(HistorySource.TextureSession, 20, Mtrl("X0", "CC", "ring_d.tex") with { BackupName = "save0.bak" });
        joined.Saves = [Save(10, "X0", "AA", "save0.bak"), Save(20, "BB", "CC", "save1.bak")];
        var joinedPlan = HistoryPlanner.Plan([first, joined], first.Id, null, Disk(("ring_d.tex", "CC")), (_, f) => f.BackupName != "save0.bak");
        Require(joinedPlan.Verdict == HistoryVerdict.NeedsChain && joinedPlan.Changed.Count == 0 && joinedPlan.Steps.SequenceEqual([joined, first]) &&
                joinedPlan.StepSaves.SequenceEqual([1, null]),
            $"history planner: a joined texture row needs only the backup of the save it goes back to before ({joinedPlan.Verdict})");

        var asked = new List<string>();
        bool Exists(HistoryEntry entry, HistoryFile f)
        {
            asked.Add(f.BackupName);
            return f.BackupName != "save0.bak";
        }
        Require(HistoryPlanner.Plan([texture], texture.Id, 2, Disk(("ring_d.tex", "DD")), Exists).Verdict == HistoryVerdict.Ready && asked.Contains("save2.bak") &&
                !asked.Contains("save0.bak"), $"history planner: a texture save needs its own save's backup ({string.Join(",", asked)})");
        Require(HistoryPlanner.Plan([texture], texture.Id, null, Disk(("ring_d.tex", "DD")), Exists).Verdict == HistoryVerdict.Expired,
            "history planner: going back to the original needs the first save's backup");
        Require(HistoryPlanner.Plan([texture], texture.Id, 2, Disk(("ring_d.tex", "CC")), (_, _) => true).Verdict == HistoryVerdict.AlreadyUndone,
            "history planner: a texture file at the target save's before hash is already undone");
        Require(HistoryPlanner.Plan([texture], texture.Id, 1, Disk(("ring_d.tex", "CC")), (_, _) => true).Verdict == HistoryVerdict.ChangedOutside,
            "history planner: a texture file at a later save's before hash is changed");
    }

    private static void CheckModels()
    {
        var import = Entry(HistorySource.ModelImport, 0, Mtrl("AA", "BB", "body.mdl"));
        var race = Entry(HistorySource.RaceExport, 10, Mtrl("BB", "BB", "body.mdl"),
            Mtrl("XX", "YY", "body_c0201.mdl") with { BackupName = "", BackupTargetId = "" });
        var disk = Disk(("body.mdl", "BB"), ("body_c0201.mdl", "YY"));
        var plan = HistoryPlanner.Plan([import, race], import.Id, null, disk, (_, _) => true);
        Require(plan.Verdict == HistoryVerdict.NeedsChain && plan.Steps.SequenceEqual([race, import]),
            $"history planner: a model import then a race export of the same model chain across kinds ({plan.Verdict})");
        var expired = HistoryPlanner.Plan([import, race], import.Id, null, disk, (entry, _) => entry != race);
        Require(expired.Verdict == HistoryVerdict.Expired && expired.Steps.SequenceEqual([race, import]),
            "history planner: an expired race step refuses the chain");
        Require(HistoryPlanner.Plan([race], race.Id, null, disk, (_, f) => f.BackupName.Length > 0).Verdict == HistoryVerdict.Ready,
            "history planner: the race file, which has no backup, never expires");
        var restorePointOnly = Entry(HistorySource.RaceExport, 10, Mtrl("BB", "BB", "body.mdl"));
        Require(HistoryPlanner.Plan([restorePointOnly], restorePointOnly.Id, null, Disk(("body.mdl", "BB")), (_, _) => true).Verdict == HistoryVerdict.Ready,
            "history planner: a race export whose restore point didn't change the model isn't read as already undone");
    }

    private static void CheckPaths()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB", "chara/a/ring.mtrl"));
        var b = Entry(HistorySource.Material, 10, Mtrl("BB", "CC", "Chara\\A\\RING.mtrl"));
        Require(Plan([a, b], a, Disk(("chara/a/ring.mtrl", "CC"))).Steps.SequenceEqual([b, a]),
            "history planner: paths match whatever their case and separators");
        var move = Entry(HistorySource.ModBrowser, 20, Mtrl("CC", "CC", "old/ring.mtrl") with { PreviousRelativePath = "chara/a/ring.mtrl", BackupName = "" });
        var moved = Plan([a, b, move], a, Disk(("old/ring.mtrl", "CC")));
        Require(moved.Verdict == HistoryVerdict.NeedsChain && moved.Steps.SequenceEqual([move, b, a]),
            $"history planner: a move away from the file chains by where it was ({moved.Verdict}, {moved.Steps.Count})");
    }

    /// <summary>An animation save to a fresh file keeps the old one while another game path maps it.</summary>
    private static void CheckKeptOriginal()
    {
        static HistoryFile Fresh(string after, string name) => Mtrl("AA", after, name) with { PreviousRelativePath = "start.pap" };
        var first = Entry(HistorySource.Animation, 0, Fresh("BB", "start.ie1.pap"));
        foreach (var (left, verdict) in new[] { ("AA", HistoryVerdict.Ready), ("", HistoryVerdict.Ready), ("XX", HistoryVerdict.Refused) })
            Require(Plan([first], first, Disk(("start.pap", left), ("start.ie1.pap", "BB"))).Verdict == verdict,
                $"history planner: an animation save whose old file is there as it was or gone is ready, a changed one refuses ('{left}')");
        Require(Plan([first], first, Disk(("start.pap", "AA"))).Verdict == HistoryVerdict.AlreadyUndone,
            "history planner: the old file there and the fresh one gone reads as already undone");
        var second = Entry(HistorySource.Animation, 10, Fresh("CC", "start.ie2.pap"));
        foreach (var left in new[] { "AA", "" })
            Require(Plan([first, second], first, Disk(("start.pap", left), ("start.ie1.pap", "BB"), ("start.ie2.pap", "CC"))).Verdict == HistoryVerdict.NeedsChain,
                $"history planner: two saves from one kept file chain ('{left}')");
        var move = Entry(HistorySource.ModBrowser, 0, Fresh("AA", "moved.pap") with { BackupName = "" });
        Require(Plan([move], move, Disk(("start.pap", "AA"), ("moved.pap", "AA"))).Verdict == HistoryVerdict.ChangedOutside,
            "history planner: a moved file back at its old place still reads as changed");
    }

    private static void CheckOdd()
    {
        var a = Entry(HistorySource.Material, 0, Mtrl("AA", "BB"));
        Require(HistoryPlanner.Plan([a], Guid.Parse("b9e3a1d2-7c44-4f0e-8a65-2d91c7f3e0b8"), null, Disk(), (_, _) => true).Verdict == HistoryVerdict.Refused,
            "history planner: an id the history doesn't list refuses");
        var texture = Entry(HistorySource.TextureSession, 0, Mtrl("AA", "BB", "ring_d.tex"));
        texture.Saves = [Save(0, "AA", "BB", "save0.bak")];
        Require(HistoryPlanner.Plan([texture], texture.Id, 3, Disk(), (_, _) => true).Verdict == HistoryVerdict.Refused,
            "history planner: a save the row doesn't have refuses");
    }

    private static HistoryPlan Plan(IReadOnlyList<HistoryEntry> entries, HistoryEntry asked, Func<string, string> disk)
        => HistoryPlanner.Plan(entries, asked.Id, null, disk, (_, _) => true);

    /// <summary>The made-up disk: each mod file's hash, "" for any other.</summary>
    private static Func<string, string> Disk(params (string Relative, string Hash)[] files)
    {
        var hashes = files.ToDictionary(file => Path.Combine(Mods, "Ring Mod", file.Relative.Replace('/', Path.DirectorySeparatorChar)), file => file.Hash,
            StringComparer.OrdinalIgnoreCase);
        return path => hashes.TryGetValue(path, out var hash) ? hash : string.Empty;
    }

    private static HistoryEntry Entry(HistorySource source, int minutes, params HistoryFile[] files) => new()
    {
        Source = source, Label = source.ToString(), ModDirectory = "Ring Mod", ModName = "Ring Mod",
        At = T0.AddMinutes(minutes), LastAt = T0.AddMinutes(minutes), Files = [.. files], State = HistoryState.Done,
    };

    private static HistoryFile Mtrl(string before, string after, string relative = "ring.mtrl") => new()
    {
        ModDirectory = "Ring Mod", ModName = "Ring Mod", ModRoot = Mods, RelativePath = relative, GamePath = relative,
        BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = "ring.bak",
    };

    private static HistorySave Save(int minutes, string before, string after, string backup) => new()
    {
        At = T0.AddMinutes(minutes), BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = backup,
    };

    private static string Ops(HistoryPlan plan) => string.Join(", ", plan.Operations.Select(op => $"{op.Entry.Source}@{op.Save}"));
}
