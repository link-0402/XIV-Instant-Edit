using InstantEdit.Services.History;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The undo runner: checks every operation before writing, undoes newest first, and keeps the log in step, with fake undoers. </summary>
internal static class HistoryUndoScenarios
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "history-undo");
        CheckChain(Path.Combine(root, "chain"));
        CheckRefusals(Path.Combine(root, "refusals"));
        CheckChanged(Path.Combine(root, "changed"));
        CheckReplan(Path.Combine(root, "replan"));
        CheckDelegates(Path.Combine(root, "delegates"));
        CheckTexture(Path.Combine(root, "texture"));
        CheckCancel(Path.Combine(root, "cancel"));
        CheckThreads(Path.Combine(root, "threads"));
        CheckWarnings(Path.Combine(root, "warnings"));
        CheckOverwritePerStep(Path.Combine(root, "overwrite-step"));
        CheckRunning(Path.Combine(root, "running"));
        CheckHold(Path.Combine(root, "hold"));
        CheckFlowChain(Path.Combine(root, "flow-chain"));
        CheckFlowChanged(Path.Combine(root, "flow-changed"));
        CheckFlowRefusal(Path.Combine(root, "flow-refusal"));
        CheckFlowBusy(Path.Combine(root, "flow-busy"));
        CheckFlowReplan(Path.Combine(root, "flow-replan"));
        CheckFlowImport(Path.Combine(root, "flow-import"));
        CheckFlowConcurrentStart(Path.Combine(root, "flow-concurrent"));
        CheckFlowOwner(Path.Combine(root, "flow-owner"));
        CheckFlowFinishedOnCancel(Path.Combine(root, "flow-cancel"));
        CheckFlowWarnings(Path.Combine(root, "flow-warnings"));
        CheckFlowButton(Path.Combine(root, "flow-button"));
        CheckExpired(Path.Combine(root, "expired"));
        CheckTwoClients(Path.Combine(root, "two-clients"));
    }

    /// <summary> A plan knows what another game client saved and undid since. </summary>
    private static void CheckTwoClients(string folder)
    {
        var fx = new Fixture(folder);
        var older = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        var other = new HistoryLog(fx.Log.Directory);
        var newer = other.Add(new HistoryEntry
        {
            Source = HistorySource.Material, Label = "Newer", At = T0.AddMinutes(10), LastAt = T0.AddMinutes(10), Files = [fx.Mtrl("BB", "CC")],
        });
        fx.Disk["ring.mtrl"] = "CC";
        Require(fx.Undo.Plan(older.Id).Steps.Select(step => step.Id).SequenceEqual([newer.Id, older.Id]),
            "history undo: a newer save of another game client is undone first");
        other.MarkUndone(newer.Id, T0.AddMinutes(20));
        other.MarkUndone(older.Id, T0.AddMinutes(20));
        Require(fx.Undo.Plan(older.Id).Verdict == HistoryVerdict.AlreadyUndone && fx.State(older) == HistoryState.Undone,
            "history undo: an entry another game client undid isn't undone again");
    }

    /// <summary>
    /// The History tab's expiry pass: the entries whose undo needs a gone backup, chain included, as a plan would say, with no file hashed;
    /// a backup that is back reads as there on the next pass.
    /// </summary>
    private static void CheckExpired(string folder)
    {
        var fx = new Fixture(folder);
        var older = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        var newer = fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC") with { BackupName = "gone.bak" });
        var other = fx.Add(HistorySource.Material, "Other", 20, fx.Mtrl("DD", "EE", "band.mtrl"));
        var undone = fx.Add(HistorySource.Material, "Undone", 30, fx.Mtrl("EE", "FF", "band.mtrl") with { BackupName = "gone.bak" });
        fx.Log.MarkUndone(undone.Id, T0.AddMinutes(40));
        fx.Disk["ring.mtrl"] = "CC";
        var hashes = 0;
        var checks = 0;
        var gone = true;
        var undo = new HistoryUndo(fx.Log, fx.Undoers, path =>
        {
            hashes++;
            return fx.HashOf(path);
        }, (_, file) =>
        {
            checks++;
            return !gone || file.BackupName != "gone.bak";
        });
        var entries = fx.Log.Entries;
        var expired = undo.Expired(entries);
        Require(expired.SetEquals([older.Id, newer.Id]) && hashes == 0 && checks <= 3,
            $"history expiry: an entry whose chain needs a gone backup is expired, without hashing, each backup checked once ({expired.Count}, {hashes} hashes, {checks} checks)");
        Require(undo.Plan(older.Id).Verdict == HistoryVerdict.Expired && undo.Plan(other.Id).Verdict != HistoryVerdict.Expired,
            "history expiry: the pass agrees with the plans");
        gone = false;
        Require(undo.Expired(entries).Count == 0, "history expiry: a backup that is back reads as there on the next pass");
    }

    /// <summary>
    /// A kept undo button through the history: its own undo until the older saves are in, and one end per undo it started: without a result for
    /// a no to the first question or a refused plan (seen by its poll), with the run's result once the run began (its preparation first).
    /// </summary>
    private static void CheckFlowButton(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var flow = Flow(fx.Undo);
        var ends = new List<(Guid Entry, HistoryRunResult? Result, string? Refused)>();
        var before = 0;
        var button = new InstantEdit.Ui.HistoryButton(fx.Log, () => flow, "win", (entry, result, refused) => ends.Add((entry.Id, result, refused)));
        Require(button.Find(entries => entries.FirstOrDefault(entry => entry.Id == a.Id)) is null,
            "history button: until the older saves are in the history, the button keeps its own undo");
        fx.Log.SetImported();
        var older = button.Find(entries => entries.FirstOrDefault(entry => entry.Id == a.Id));
        Require(older is not null && button.Start(older, beforeRun: () => before++), "history button: finds its entry and starts");
        flow.WhenIdle().GetAwaiter().GetResult();
        button.Poll();
        Require(flow.Asking == HistoryAsk.Chain && button.Pending && !button.Start(older!) && ends.Count == 0,
            "history button: pending while its question is open, and a second start is refused");
        var bystander = new InstantEdit.Ui.HistoryButton(fx.Log, () => flow, "other", (_, _, _) => { });
        Require(bystander.OtherRunning && !button.OtherRunning,
            "history button: another button is greyed out while this one's undo runs, this one isn't (it shows its own)");
        flow.Answer(false);
        button.Poll();
        button.Poll();
        Require(ends is [(var asked, null, null)] && asked == a.Id && !button.Pending && before == 0 && !bystander.OtherRunning,
            $"history button: a no to the first question ends it once, without a run ({ends.Count})");

        ends.Clear();
        Require(button.Start(older!, beforeRun: () => before++), "history button: starts again");
        flow.WhenIdle().GetAwaiter().GetResult();
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        button.Poll();
        Require(ends is [(_, { Undone: 2, Stopped: null }, null)] && before == 1 && !button.Pending,
            $"history button: a run that began ends once, with its result, after its preparation ({ends.Count}, {before})");

        var gone = new Fixture(Path.Combine(folder, "expired"));
        var only = gone.Add(HistorySource.Material, "Only", 0, gone.Mtrl("AA", "BB"));
        gone.Disk["ring.mtrl"] = "BB";
        gone.Log.SetImported();
        var expired = Flow(new HistoryUndo(gone.Log, gone.Undoers, gone.HashOf, (_, _) => false));
        ends.Clear();
        var refusing = new InstantEdit.Ui.HistoryButton(gone.Log, () => expired, "win", (entry, result, refused) => ends.Add((entry.Id, result, refused)));
        Require(refusing.Start(refusing.Find(entries => entries.FirstOrDefault(entry => entry.Id == only.Id))!), "history button: starts an expired row");
        expired.WhenIdle().GetAwaiter().GetResult();
        refusing.Poll();
        refusing.Poll();
        Require(ends is [(_, null, { Length: > 0 })] && !refusing.Pending && gone.Calls.Count == 0,
            $"history button: a refused plan ends once with its reason ({ends.Count})");

        // A button under a result, drawn every frame.
        var drawn = new Fixture(Path.Combine(folder, "drawn"));
        var row = drawn.Add(HistorySource.Material, "Only", 0, drawn.Mtrl("AA", "BB"));
        var reads = 0;
        var shown = new InstantEdit.Ui.HistoryButton(drawn.Log, () => flow, "win", (_, _, _) => { });
        bool Shows(object result) => shown.FindShown(result, entries =>
        {
            reads++;
            return entries.FirstOrDefault(entry => entry.Id == row.Id && entry.State == HistoryState.Done);
        }) is not null;
        object saved = new(), later = new();
        Require(!Shows(saved) && reads == 0, "history button: a drawn button waits for the older saves too");
        drawn.Log.SetImported();
        Require(Shows(saved) && Shows(saved) && Shows(saved) && reads == 1, $"history button: a drawn button reads the history once, not every frame ({reads})");
        Require(Shows(later) && reads == 2, "history button: another result is looked up anew");
        drawn.Log.MarkUndone(row.Id, DateTimeOffset.UtcNow);
        Require(!Shows(later) && !Shows(later) && reads == 3, $"history button: a drawn button goes once its entry is undone elsewhere ({reads})");
    }

    /// <summary> A flow whose post runs inline, as a test wants; the clock is the test's. </summary>
    private static HistoryUndoFlow Flow(HistoryUndo undo, Func<bool>? importDone = null, Action<Exception>? warn = null, Func<DateTime>? now = null)
        => new(undo, importDone ?? (() => true), action => action(), warn, now);

    /// <summary> Starts the undo as the test window and waits for the plan (and a run that needs no question) to end. </summary>
    private static void Go(HistoryUndoFlow flow, Guid id, Action? beforeRun = null)
    {
        flow.Start(id, "win", beforeRun: beforeRun);
        flow.WhenIdle().GetAwaiter().GetResult();
    }

    /// <summary> A Start while another is still planning is ignored: one run only. </summary>
    private static void CheckFlowConcurrentStart(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "First", 0, fx.Mtrl("AA", "BB"));
        var b = fx.Add(HistorySource.Material, "Second", 10, fx.Mtrl("CC", "DD", "band.mtrl"));
        fx.Disk["ring.mtrl"] = "BB";
        fx.Disk["band.mtrl"] = "DD";
        var entered = new ManualResetEventSlim();
        var gate = new ManualResetEventSlim();
        var blocking = true;
        var undo = new HistoryUndo(fx.Log, fx.Undoers, path =>
        {
            if (blocking)
            {
                entered.Set();
                gate.Wait();
            }
            return fx.HashOf(path);
        }, (_, _) => true);
        var flow = Flow(undo);
        flow.Start(a.Id, "win");
        Require(entered.Wait(TimeSpan.FromSeconds(10)) && flow.Busy, "history flow: busy while the plan is hashing");
        flow.Start(b.Id, "other");
        Require(flow.Owner == "win", "history flow: a Start while planning is ignored");
        blocking = false;
        gate.Set();
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(fx.Calls.Count(call => call.StartsWith("undo", StringComparison.Ordinal)) == 1 && fx.State(a) == HistoryState.Undone && fx.State(b) == HistoryState.Done &&
                !flow.BannerIsError && !flow.Busy,
            $"history flow: only the first undo ran ({string.Join(", ", fx.Calls)}, {flow.Banner})");
    }

    /// <summary> Only the owner draws a question; one it stops drawing for the timeout is cancelled. </summary>
    private static void CheckFlowOwner(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var clock = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
        var finished = 0;
        var flow = Flow(fx.Undo, now: () => clock);
        flow.Finished += (_, _) => finished++;
        Go(flow, a.Id);
        Require(flow.Asking == HistoryAsk.Chain && flow.Owner == "win" && !flow.Observe("other") && flow.Observe("win"), "history flow: the question is the owner's to draw");
        clock = clock.AddSeconds(0.9);
        Require(flow.Busy && flow.Observe("win"), "history flow: a question seen within the timeout stays");
        clock = clock.AddSeconds(0.9);
        Require(flow.Busy, "history flow: drawing it again keeps it alive");
        clock = clock.AddSeconds(1.5);
        Require(!flow.Busy && flow.Asking == HistoryAsk.None && fx.Calls.Count == 0 && finished == 0,
            $"history flow: an unseen question expires, and an unanswered first question raises nothing ({flow.Asking}, {finished})");
        Go(flow, a.Id);
        Require(flow.Asking == HistoryAsk.Chain, "history flow: a new Start works after the expiry");
    }

    /// <summary> A run that began, asked again and was answered no raises Finished with "Cancelled". </summary>
    private static void CheckFlowFinishedOnCancel(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var flow = Flow(fx.Undo);
        var finished = new List<(HistoryEntry, HistoryRunResult)>();
        flow.Finished += (entry, result) => finished.Add((entry, result));
        var prepared = 0;
        Go(flow, a.Id, () => prepared++);
        fx.Add(HistorySource.Material, "Newest", 20, fx.Mtrl("CC", "DD"));
        fx.Disk["ring.mtrl"] = "DD";
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(prepared == 1 && flow.Asking == HistoryAsk.Chain && finished.Count == 0, $"history flow: the re-ask comes after beforeRun ({prepared}, {flow.Asking})");
        flow.Answer(false);
        Require(finished is [(var entry, { Undone: 0, Stopped: "Cancelled" })] && entry.Id == a.Id && !flow.Busy && fx.Calls.Count(call => call.StartsWith("undo", StringComparison.Ordinal)) == 0,
            $"history flow: a no after the re-ask raises Finished Cancelled ({finished.Count})");
    }

    /// <summary> The banner lists what the undoers warned about, and a handler that throws goes to warn. </summary>
    private static void CheckFlowWarnings(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        fx.Fake.Warns = true;
        var warned = new List<string>();
        var flow = Flow(fx.Undo, warn: error => warned.Add(error.Message));
        flow.Finished += (_, _) => throw new InvalidOperationException("handler failed");
        Go(flow, a.Id);
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(flow.Banner is { } banner && banner.Contains("Newer warned", StringComparison.Ordinal) && banner.Contains("Older warned", StringComparison.Ordinal) &&
                !flow.BannerIsError && warned.SequenceEqual(["handler failed"]),
            $"history flow: the banner lists the warnings and a failing handler is warned about ({flow.Banner}, {string.Join(", ", warned)})");

        var stops = new Fixture(Path.Combine(folder, "stops"));
        var b = stops.Add(HistorySource.Material, "Older", 0, stops.Mtrl("AA", "BB"));
        stops.Add(HistorySource.Material, "Newer", 10, stops.Mtrl("BB", "CC"));
        stops.Disk["ring.mtrl"] = "CC";
        stops.Fake.Warns = true;
        stops.Fake.UndoFails = "Older";
        var stopped = Flow(stops.Undo);
        Go(stopped, b.Id);
        stopped.Answer(true);
        stopped.WhenIdle().GetAwaiter().GetResult();
        Require(stopped.BannerIsError && stopped.Banner is { } failure && failure.Contains("The backup is locked.", StringComparison.Ordinal) &&
                failure.Contains("Newer warned", StringComparison.Ordinal) && failure.Contains("Older warned", StringComparison.Ordinal),
            $"history flow: a stopped run's banner lists them too ({stopped.Banner})");
    }

    /// <summary> A chain asks Chain, a yes runs both; a no clears the question. </summary>
    private static void CheckFlowChain(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        var b = fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var flow = Flow(fx.Undo);
        var finished = new List<(HistoryEntry, HistoryRunResult)>();
        flow.Finished += (entry, result) => finished.Add((entry, result));
        Go(flow, a.Id);
        Require(flow.Asking == HistoryAsk.Chain && flow.Busy && fx.Calls.Count == 0 && flow.Banner is null,
            $"history flow: a chain asks the chain question ({flow.Asking})");
        flow.Answer(false);
        Require(flow.Asking == HistoryAsk.None && !flow.Busy && fx.Calls.Count == 0 && flow.Banner is null, "history flow: a no clears the question and runs nothing");
        Go(flow, a.Id);
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(!flow.BannerIsError && flow.Asking == HistoryAsk.None && !flow.Busy && flow.Progress is null &&
                fx.State(a) == HistoryState.Undone && fx.State(b) == HistoryState.Undone &&
                finished is [(var asked, { Undone: 2, Of: 2, Stopped: null })] && asked.Id == a.Id,
            $"history flow: a yes undoes both ({flow.Banner}, {finished.Count})");
    }

    /// <summary> A changed file asks Changed, and the yes passes overwrite; a chain that also changed asks both, in order. </summary>
    private static void CheckFlowChanged(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "ZZ";
        var flow = Flow(fx.Undo);
        Go(flow, a.Id);
        Require(flow.Asking == HistoryAsk.Changed && fx.Calls.Count == 0, $"history flow: a changed file asks Changed ({flow.Asking})");
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(!flow.BannerIsError && fx.Calls.Contains("undo Only overwrite"), $"history flow: a yes overwrites ({flow.Banner}, {string.Join(", ", fx.Calls)})");

        var both = new Fixture(Path.Combine(folder, "both"));
        var older = both.Add(HistorySource.Material, "Older", 0, both.Mtrl("AA", "BB"));
        both.Add(HistorySource.Material, "Newer", 10, both.Mtrl("BB", "CC"));
        both.Disk["ring.mtrl"] = "ZZ";
        var chained = Flow(both.Undo);
        Go(chained, older.Id);
        Require(chained.Asking == HistoryAsk.Chain, $"history flow: a changed chain asks Chain first ({chained.Asking})");
        chained.Answer(true);
        Require(chained.Asking == HistoryAsk.Changed && both.Calls.Count == 0, $"history flow: then Changed ({chained.Asking})");
        chained.Answer(true);
        chained.WhenIdle().GetAwaiter().GetResult();
        Require(!chained.BannerIsError && both.Calls.Count(call => call.StartsWith("undo", StringComparison.Ordinal)) == 2,
            $"history flow: both yes run the chain ({chained.Banner})");
    }

    /// <summary> A plan that can't run shows its reason as an error and writes nothing. </summary>
    private static void CheckFlowRefusal(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "BB";
        var expired = new HistoryUndo(fx.Log, fx.Undoers, fx.HashOf, (_, _) => false);
        var flow = Flow(expired);
        var finished = 0;
        flow.Finished += (_, _) => finished++;
        Go(flow, a.Id);
        Require(flow.Banner is { Length: > 0 } && flow.BannerIsError && flow.Asking == HistoryAsk.None && !flow.Busy && fx.Calls.Count == 0 && finished == 0,
            $"history flow: an expired row shows its reason as an error ({flow.Banner})");
        var missing = Flow(fx.Undo);
        Go(missing, Guid.Parse("4e8f2a61-9c3b-4d7e-a015-6b2c8d9f3e70"));
        Require(missing.Banner is { Length: > 0 } && missing.BannerIsError && fx.Calls.Count == 0, $"history flow: a missing row shows its reason ({missing.Banner})");
    }

    /// <summary> A second Start while the first runs is ignored. </summary>
    private static void CheckFlowBusy(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "First", 0, fx.Mtrl("AA", "BB"));
        var b = fx.Add(HistorySource.Material, "Second", 10, fx.Mtrl("CC", "DD", "band.mtrl"));
        fx.Disk["ring.mtrl"] = "BB";
        fx.Disk["band.mtrl"] = "DD";
        var blocked = new BlockingUndoer();
        fx.Undoers[HistorySource.Material] = blocked;
        var flow = Flow(fx.Undo);
        flow.Start(a.Id, "win");
        Require(blocked.Entered.Wait(TimeSpan.FromSeconds(10)) && flow.Busy && flow.Progress is not null, $"history flow: busy while the run is blocked ({flow.Busy}, {flow.Progress})");
        flow.Start(b.Id, "win");
        Require(flow.Busy && flow.Asking == HistoryAsk.None, "history flow: a second Start while running is ignored");
        blocked.Release.SetResult();
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(!flow.BannerIsError && fx.State(a) == HistoryState.Undone && fx.State(b) == HistoryState.Done && !flow.Busy,
            $"history flow: only the first was undone ({flow.Banner})");
    }

    /// <summary> A save added between the question and the yes: the flow asks again with the new question and undoes nothing. </summary>
    private static void CheckFlowReplan(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var flow = Flow(fx.Undo);
        var finished = 0;
        flow.Finished += (_, _) => finished++;
        Go(flow, a.Id);
        var first = flow.Question;
        fx.Add(HistorySource.Material, "Newest", 20, fx.Mtrl("CC", "DD"));
        fx.Disk["ring.mtrl"] = "DD";
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(flow.Asking == HistoryAsk.Chain && flow.Question != first && flow.Banner is null &&
                flow.Progress is null && fx.Calls.Count(call => call.StartsWith("undo", StringComparison.Ordinal)) == 0 && finished == 0,
            $"history flow: a changed history asks again ({flow.Asking}, {flow.Question}, {flow.Banner})");
        flow.Answer(true);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(!flow.BannerIsError && fx.Log.Entries.All(entry => entry.State == HistoryState.Undone) && finished == 1,
            $"history flow: the second yes undoes all three ({flow.Banner})");
    }

    /// <summary> While the old stores are still being imported, Start does nothing. </summary>
    private static void CheckFlowImport(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "BB";
        var imported = false;
        var flow = Flow(fx.Undo, () => imported);
        Go(flow, a.Id);
        Require(!flow.Busy && flow.Asking == HistoryAsk.None && flow.Banner is null && fx.Calls.Count == 0, "history flow: Start is ignored until the import is done");
        imported = true;
        Go(flow, a.Id);
        flow.WhenIdle().GetAwaiter().GetResult();
        Require(!flow.BannerIsError && fx.State(a) == HistoryState.Undone, $"history flow: Start runs once the import is done ({flow.Banner})");
    }

    /// <summary> Only the step whose file changed outside is told to overwrite; the others run as if nothing changed. </summary>
    private static void CheckOverwritePerStep(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"), fx.Mtrl("P1", "P2", "anim.pap"));
        fx.Add(HistorySource.Animation, "Newer", 10, fx.Mtrl("P2", "P3", "anim.pap"));
        fx.Disk["ring.mtrl"] = "ZZ";
        fx.Disk["anim.pap"] = "P3";
        var animation = new FakeUndoer(fx.Calls) { ThrowOnOverwrite = true };
        fx.Undoers[HistorySource.Animation] = animation;
        var plan = fx.Undo.Plan(a.Id);
        var result = fx.Run(plan, undoChain: true, overwriteChanged: true);
        Require(plan.Verdict == HistoryVerdict.ChangedOutside && result is { Undone: 2, Of: 2, Stopped: null } &&
                fx.Calls.SequenceEqual(["check Newer", "check Older overwrite", "undo Newer", "undo Older overwrite"]),
            $"history undo: only the step whose file changed outside overwrites ({plan.Verdict}, {result}, {string.Join(", ", fx.Calls)})");
    }

    /// <summary> Running is true from the start of a run until it returns. </summary>
    private static void CheckRunning(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "BB";
        var blocked = new BlockingUndoer();
        fx.Undoers[HistorySource.Material] = blocked;
        Require(!fx.Undo.Running, "history undo: not running before a run");
        var run = Task.Run(() => fx.Run(fx.Undo.Plan(a.Id)));
        Require(blocked.Entered.Wait(TimeSpan.FromSeconds(10)) && fx.Undo.Running, "history undo: running while an undoer is blocked");
        blocked.Release.SetResult();
        var result = run.GetAwaiter().GetResult();
        Require(result == new HistoryRunResult(1, 1, null) && !fx.Undo.Running, $"history undo: not running after the run returns ({result})");
    }

    /// <summary> A texture restore and an undo never write at once: each is refused while the other is in progress, a second restore too. </summary>
    private static void CheckHold(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "BB";
        fx.Log.SetImported();
        var plan = fx.Undo.Plan(a.Id);
        var flow = Flow(fx.Undo);
        using (var hold = fx.Undo.TryHold())
        {
            Require(hold is not null && fx.Undo.Running && fx.Undo.TryHold() is null && flow.Busy, "history undo: a restore holds off undos and other restores");
            flow.Start(a.Id, "tab");
            flow.WhenIdle().GetAwaiter().GetResult();
            var refused = fx.Run(plan);
            Require(refused is { Undone: 0, Of: 1, Stopped.Length: > 0 } && fx.Calls.Count == 0 && fx.State(a) == HistoryState.Done,
                $"history undo: a run started during a restore writes nothing ({refused})");
            hold!.Dispose();
            using var next = fx.Undo.TryHold();
            hold.Dispose();
            Require(next is not null && fx.Undo.Running, "history undo: a hold let go twice doesn't let go of the next one");
        }
        Require(!fx.Undo.Running && fx.Run(plan) is { Undone: 1, Stopped: null }, "history undo: undos run again after the restore");

        var blocked = new BlockingUndoer();
        fx.Undoers[HistorySource.Material] = blocked;
        var b = fx.Add(HistorySource.Material, "Next", 10, fx.Mtrl("BB", "CC", "band.mtrl"));
        fx.Disk["band.mtrl"] = "CC";
        var run = Task.Run(() => fx.Run(fx.Undo.Plan(b.Id)));
        Require(blocked.Entered.Wait(TimeSpan.FromSeconds(10)) && fx.Undo.TryHold() is null, "history undo: a restore can't start while an undo runs");
        blocked.Release.SetResult();
        run.GetAwaiter().GetResult();
    }

    /// <summary> Blocks every call until released, after saying it was reached. </summary>
    private sealed class BlockingUndoer : IHistoryUndoer
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
        {
            Entered.Set();
            return Release.Task;
        }

        public Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null) => Release.Task;
    }

    /// <summary> What the undoers warn about reaches the result, in order, also when a later step stops the run. </summary>
    private static void CheckWarnings(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        fx.Fake.Warns = true;
        var result = fx.Run(fx.Undo.Plan(a.Id), undoChain: true);
        Require(result is { Undone: 2, Of: 2, Stopped: null } && result.Warnings.SequenceEqual(["Newer warned", "Older warned"]),
            $"history undo: each undoer's warnings reach the result in the order they ran ({string.Join(", ", result.Warnings)})");

        var stops = new Fixture(Path.Combine(folder, "stops"));
        var b = stops.Add(HistorySource.Material, "Older", 0, stops.Mtrl("AA", "BB"));
        stops.Add(HistorySource.Material, "Newer", 10, stops.Mtrl("BB", "CC"));
        stops.Disk["ring.mtrl"] = "CC";
        stops.Fake.Warns = true;
        stops.Fake.UndoFails = "Older";
        var stopped = stops.Run(stops.Undo.Plan(b.Id), undoChain: true);
        Require(stopped is { Undone: 1, Stopped: not null } && stopped.Warnings.SequenceEqual(["Newer warned", "Older warned"]),
            $"history undo: a run that stops keeps the warnings so far ({string.Join(", ", stopped.Warnings)})");
    }

    /// <summary> An undoer that ends on another thread (as a restore ending on the game thread does): what follows runs off it. </summary>
    private static void CheckThreads(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        using var game = new GameThreadUndoer();
        fx.Undoers[HistorySource.Material] = game;
        var hashes = new List<int>();
        var undo = new HistoryUndo(fx.Log, fx.Undoers, path =>
        {
            lock (hashes)
                hashes.Add(Environment.CurrentManagedThreadId);
            return fx.HashOf(path);
        }, (_, _) => true);
        var plan = undo.Plan(a.Id);
        hashes.Clear();
        var marks = new List<int>();
        fx.Log.Changed += () => marks.Add(Environment.CurrentManagedThreadId);
        // Started on the game thread, as a click handler running there would: the re-plan and the first check run off it too.
        var result = game.Start(() => undo.RunAsync(plan, true, false, CancellationToken.None)).GetAwaiter().GetResult();
        Require(result == new HistoryRunResult(2, 2, null) && game.Calls.Count == 4 && game.Calls.All(id => id != game.ThreadId) &&
                hashes.Count > 0 && hashes.All(id => id != game.ThreadId) && marks.Count > 0 && marks.All(id => id != game.ThreadId),
            $"history undo: started on the game thread, or after an undoer ends there, the re-plan, checks, undos and log writes run off it ({string.Join(", ", game.Calls)} / {game.ThreadId})");
    }

    /// <summary> Completes every call on its own thread, as RunOnFrameworkThread does, and records the thread each call came in on. </summary>
    private sealed class GameThreadUndoer : IHistoryUndoer, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new();
        private readonly Thread _thread;
        public readonly List<int> Calls = [];
        public int ThreadId => _thread.ManagedThreadId;

        public GameThreadUndoer()
        {
            _thread = new Thread(() =>
            {
                foreach (var action in _work.GetConsumingEnumerable())
                    action();
            }) { IsBackground = true };
            _thread.Start();
        }

        public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token) => OnGameThread();

        public Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null) => OnGameThread();

        /// <summary> Starts <paramref name="start"/> on the game thread and doesn't wait for it there. </summary>
        public Task<T> Start<T>(Func<Task<T>> start)
        {
            var started = new TaskCompletionSource<Task<T>>();
            _work.Add(() => started.SetResult(start()));
            return started.Task.Unwrap();
        }

        private Task OnGameThread()
        {
            lock (Calls)
                Calls.Add(Environment.CurrentManagedThreadId);
            var done = new TaskCompletionSource();
            _work.Add(() => done.SetResult());
            return done.Task;
        }

        public void Dispose() => _work.CompleteAdding();
    }

    private static void CheckChain(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        var b = fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var plan = fx.Undo.Plan(a.Id);
        var result = fx.Run(plan, undoChain: true);
        Require(result == new HistoryRunResult(2, 2, null) && fx.Calls.SequenceEqual(["check Newer", "check Older", "undo Newer", "undo Older"]),
            $"history undo: a chain checks both, then undoes newest first ({result}, {string.Join(", ", fx.Calls)})");
        Require(fx.State(a) == HistoryState.Undone && fx.State(b) == HistoryState.Undone && fx.Log.Entries.All(entry => entry.UndoneAt is not null),
            "history undo: both steps of a chain are marked undone");
        Require(fx.Log.Entries.Count == 2, "history undo: the runner never adds an entry");

        var checkFails = new Fixture(Path.Combine(folder, "check"));
        var c = checkFails.Add(HistorySource.Material, "Older", 0, checkFails.Mtrl("AA", "BB"));
        checkFails.Add(HistorySource.Material, "Newer", 10, checkFails.Mtrl("BB", "CC"));
        checkFails.Disk["ring.mtrl"] = "CC";
        checkFails.Fake.CheckFails = "Older";
        var refused = checkFails.Run(checkFails.Undo.Plan(c.Id), undoChain: true);
        Require(refused is { Undone: 0, Of: 2, Stopped: not null } && !checkFails.Calls.Any(call => call.StartsWith("undo", StringComparison.Ordinal)) &&
                checkFails.Log.Entries.All(entry => entry.State == HistoryState.Done),
            $"history undo: a check that throws writes nothing ({refused})");

        var undoFails = new Fixture(Path.Combine(folder, "undo"));
        var d = undoFails.Add(HistorySource.Material, "Older", 0, undoFails.Mtrl("AA", "BB"));
        var e = undoFails.Add(HistorySource.Material, "Newer", 10, undoFails.Mtrl("BB", "CC"));
        undoFails.Disk["ring.mtrl"] = "CC";
        undoFails.Fake.UndoFails = "Older";
        var stopped = undoFails.Run(undoFails.Undo.Plan(d.Id), undoChain: true);
        Require(stopped is { Undone: 1, Of: 2, Stopped: not null } && undoFails.State(e) == HistoryState.Undone &&
                undoFails.State(d) == HistoryState.Done,
            $"history undo: an undo that throws on step 2 leaves step 1 undone, 1 of 2 ({stopped})");

        var odd = new Fixture(Path.Combine(folder, "odd"));
        var f = odd.Add(HistorySource.Material, "Only", 0, odd.Mtrl("AA", "BB"));
        odd.Disk["ring.mtrl"] = "BB";
        odd.Fake.UndoThrows = new UnauthorizedAccessException("Access denied.");
        var denied = odd.Run(odd.Undo.Plan(f.Id));
        Require(denied is { Undone: 0, Of: 1, Stopped: not null } && odd.State(f) == HistoryState.Done,
            $"history undo: any other exception from an undoer stops the run the same way ({denied})");
    }

    private static void CheckRefusals(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var chain = fx.Run(fx.Undo.Plan(a.Id), undoChain: false);
        Require(chain is { Undone: 0, Stopped: not null } && fx.Calls.Count == 0, $"history undo: a chain without undoChain refuses ({chain})");

        fx.Disk["ring.mtrl"] = "ZZ";
        var changedChain = fx.Undo.Plan(a.Id);
        var both = fx.Run(changedChain, undoChain: false, overwriteChanged: true);
        Require(changedChain.Verdict == HistoryVerdict.ChangedOutside && both.Stopped is not null && fx.Calls.Count == 0,
            $"history undo: a changed chain still needs undoChain ({both})");

        var single = new Fixture(Path.Combine(folder, "single"));
        var s = single.Add(HistorySource.Material, "Only", 0, single.Mtrl("AA", "BB"));
        single.Disk["ring.mtrl"] = "ZZ";
        var changed = single.Run(single.Undo.Plan(s.Id));
        Require(changed is { Undone: 0, Stopped: not null } && single.Calls.Count == 0, $"history undo: a changed file without overwrite refuses ({changed})");

        single.Disk["ring.mtrl"] = "AA";
        var already = single.Run(single.Undo.Plan(s.Id));
        Require(already.Stopped is { Length: > 0 } && single.Calls.Count == 0, $"history undo: an entry already undone refuses ({already})");
        var missing = single.Run(single.Undo.Plan(Guid.Parse("4e8f2a61-9c3b-4d7e-a015-6b2c8d9f3e70")));
        Require(missing.Stopped is not null && single.Calls.Count == 0, $"history undo: a refused plan refuses with its reason ({missing})");

        var heels = new Fixture(Path.Combine(folder, "no-undoer"));
        var h = heels.Add(HistorySource.Heels, "Heels offset", 0, heels.Mtrl("AA", "BB"));
        heels.Disk["ring.mtrl"] = "BB";
        var none = heels.Run(heels.Undo.Plan(h.Id));
        Require(none.Stopped is not null && heels.State(h) == HistoryState.Done, $"history undo: a source with no undoer refuses ({none})");
    }

    private static void CheckChanged(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "ZZ";
        fx.WriteMod("ring.mtrl", "changed outside");
        var keptBeforeUndo = false;
        fx.Fake.OnUndo = _ => keptBeforeUndo = fx.Log.Entries.Single().Kept is [var copy] && File.Exists(copy.BackupPath) &&
                                               File.ReadAllText(copy.BackupPath) == "changed outside";
        var before = DateTimeOffset.UtcNow;
        var result = fx.Run(fx.Undo.Plan(a.Id), overwriteChanged: true);
        var entry = fx.Log.Entries.Single();
        Require(result == new HistoryRunResult(1, 1, null) && keptBeforeUndo, $"history undo: a changed file is kept under history-kept before the first undo ({result})");
        var kept = entry.Kept.Count == 1 ? entry.Kept[0] : new HistoryFile();
        var stamp = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(kept.BackupPath)) ?? string.Empty);
        Require(entry.State == HistoryState.Undone && entry.Kept.Count == 1 && kept.BeforeHash == "ZZ" && kept.RelativePath == "ring.mtrl" &&
                kept.BackupPath == Path.Combine(HistoryLog.KeptPath(fx.Log.Directory!, a.Id), stamp, "Ring Mod", "ring.mtrl") &&
                stamp.Length == "yyyyMMddTHHmmssfff".Length && kept.KeptAt >= before,
            $"history undo: the kept copy is listed in the entry's Kept, under its run's stamp and mod ({kept.BackupPath})");
        Require(fx.Calls.Contains("undo Only overwrite"), "history undo: the undoer is told to overwrite");

        // One entry over two mods with the same file: each mod's copy is kept.
        var mods = new Fixture(Path.Combine(folder, "two-mods"));
        var both = mods.Add(HistorySource.Compression, "Compressed textures", 0, mods.Mtrl("AA", "BB") with { BackupPath = "c.tex" },
            mods.Mtrl("CC", "DD") with { ModDirectory = "Band Mod", ModName = "Band Mod", BackupPath = "d.tex" });
        mods.Disk["ring.mtrl"] = "ZZ";
        mods.Disk[Path.Combine("..", "Band Mod", "ring.mtrl")] = "YY";
        mods.WriteMod("ring.mtrl", "ring outside");
        mods.WriteMod(Path.Combine("..", "Band Mod", "ring.mtrl"), "band outside");
        var two = mods.Run(mods.Undo.Plan(both.Id), overwriteChanged: true);
        var copies = mods.Log.Entries.Single().Kept;
        Require(two == new HistoryRunResult(1, 1, null) && copies.Count == 2 && copies.Select(k => File.ReadAllText(k.BackupPath)).Order().SequenceEqual(["band outside", "ring outside"]),
            $"history undo: two mods' files with the same path are both kept ({two}, {copies.Count})");

        // A move whose old and new place both changed since is listed as changed once for each, and still keeps each file once.
        var moved = new Fixture(Path.Combine(folder, "moved"));
        var m = moved.Add(HistorySource.Material, "Moved", 0, moved.Mtrl("AA", "BB", "band.mtrl") with { PreviousRelativePath = "ring.mtrl" });
        moved.Disk["ring.mtrl"] = "ZZ";
        moved.Disk["band.mtrl"] = "YY";
        moved.WriteMod("ring.mtrl", "ring outside");
        moved.WriteMod("band.mtrl", "band outside");
        var back = moved.Run(moved.Undo.Plan(m.Id), overwriteChanged: true);
        var movedCopies = moved.Log.Entries.Single().Kept;
        Require(back == new HistoryRunResult(1, 1, null) && movedCopies.Select(k => File.ReadAllText(k.BackupPath)).Order().SequenceEqual(["band outside", "ring outside"]),
            $"history undo: a moved file changed at both places is kept once at each ({back}, {movedCopies.Count})");

        // The same with a later edit at the new place: both entries' files name it, and the newer one owns the copies.
        var chain = new Fixture(Path.Combine(folder, "moved-chain"));
        var first = chain.Add(HistorySource.Material, "Moved", 0, chain.Mtrl("AA", "BB", "band.mtrl") with { PreviousRelativePath = "ring.mtrl" });
        var edit = chain.Add(HistorySource.Material, "Edited", 1, chain.Mtrl("BB", "CC", "band.mtrl"));
        chain.Disk["ring.mtrl"] = "ZZ";
        chain.Disk["band.mtrl"] = "YY";
        chain.WriteMod("ring.mtrl", "ring outside");
        chain.WriteMod("band.mtrl", "band outside");
        var chained = chain.Run(chain.Undo.Plan(first.Id), undoChain: true, overwriteChanged: true);
        var chainCopies = chain.Log.Entries.Single(entry => entry.Id == edit.Id).Kept;
        Require(chained == new HistoryRunResult(2, 2, null) && chainCopies.Select(k => File.ReadAllText(k.BackupPath)).Order().SequenceEqual(["band outside", "ring outside"]),
            $"history undo: a move and a later edit of the same file keep it once ({chained}, {chainCopies.Count})");

        var locked = new Fixture(Path.Combine(folder, "locked"));
        var l = locked.Add(HistorySource.Material, "Only", 0, locked.Mtrl("AA", "BB"));
        locked.WriteMod("ring.mtrl", "can't be read");
        var unhashed = locked.Run(locked.Undo.Plan(l.Id), overwriteChanged: true);
        Require(unhashed is { Undone: 0, Stopped: not null } && !locked.Calls.Any(call => call.StartsWith("undo", StringComparison.Ordinal)) &&
                locked.Log.Entries.Single().Kept.Count == 0,
            $"history undo: a file that is there but can't be hashed refuses ({unhashed})");

        var absent = new Fixture(Path.Combine(folder, "absent"));
        var b = absent.Add(HistorySource.Material, "Only", 0, absent.Mtrl("AA", "BB"));
        var gone = absent.Run(absent.Undo.Plan(b.Id), overwriteChanged: true);
        Require(gone == new HistoryRunResult(1, 1, null) && absent.Log.Entries.Single().Kept.Count == 0 &&
                !Directory.Exists(Path.Combine(absent.Log.Directory!, HistoryLog.KeptFolder)),
            $"history undo: an absent changed file has nothing to keep ({gone})");

        var unreadable = new Fixture(Path.Combine(folder, "copy-fails"));
        var c = unreadable.Add(HistorySource.Material, "Only", 0, unreadable.Mtrl("AA", "BB"));
        unreadable.Disk["ring.mtrl"] = "ZZ";
        unreadable.WriteMod("ring.mtrl", "changed outside");
        Directory.CreateDirectory(unreadable.Log.Directory!);
        File.WriteAllText(Path.Combine(unreadable.Log.Directory!, HistoryLog.KeptFolder), "a file where the folder goes");
        var failed = unreadable.Run(unreadable.Undo.Plan(c.Id), overwriteChanged: true);
        Require(failed is { Undone: 0, Stopped: not null } &&!unreadable.Calls.Any(call => call.StartsWith("undo", StringComparison.Ordinal)) &&
                unreadable.State(c) == HistoryState.Done && unreadable.Log.Entries.Single().Kept.Count == 0,
            $"history undo: a copy that fails refuses the whole run ({failed})");

        var memory = new Fixture(Path.Combine(folder, "memory"), logged: false);
        var d = memory.Add(HistorySource.Material, "Only", 0, memory.Mtrl("AA", "BB"));
        memory.Disk["ring.mtrl"] = "ZZ";
        memory.WriteMod("ring.mtrl", "changed outside");
        var unsaved = memory.Run(memory.Undo.Plan(d.Id), overwriteChanged: true);
        Require(unsaved is { Undone: 0, Stopped.Length: > 0 } && memory.Calls.Count == 0, $"history undo: with no log folder a changed file refuses ({unsaved})");
    }

    private static void CheckReplan(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        fx.Disk["ring.mtrl"] = "BB";
        var plan = fx.Undo.Plan(a.Id);
        fx.Add(HistorySource.Material, "Later", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        var result = fx.Run(plan, undoChain: true);
        Require(result is { Undone: 0, Stopped.Length: > 0 } && fx.Calls.Count == 0 && fx.State(a) == HistoryState.Done,
            $"history undo: a save that landed after the plan refuses ({result})");

        // The same verdict and operations, another changed file.
        var other = new Fixture(Path.Combine(folder, "changed-set"));
        var b = other.Add(HistorySource.Material, "Only", 0, other.Mtrl("AA", "BB"), other.Mtrl("CC", "DD", "band.mtrl"));
        other.Disk["ring.mtrl"] = "ZZ";
        other.Disk["band.mtrl"] = "DD";
        var ringChanged = other.Undo.Plan(b.Id);
        other.Disk["ring.mtrl"] = "BB";
        other.Disk["band.mtrl"] = "YY";
        var changedSet = other.Run(ringChanged, overwriteChanged: true);
        Require(ringChanged.Verdict == HistoryVerdict.ChangedOutside && other.Undo.Plan(b.Id).Verdict == HistoryVerdict.ChangedOutside &&
                changedSet.Stopped is not null && other.Calls.Count == 0,
            $"history undo: another file changed since the plan refuses ({changedSet})");

        // A save on the same texture row after the plan leaves the operations as they were, and still refuses.
        var saved = new Fixture(Path.Combine(folder, "texture-saved"));
        var row = saved.Texture("Texture edit", (10, "AA", "BB"), (20, "BB", "CC"), (30, "CC", "DD"));
        saved.Disk["ring_d.tex"] = "DD";
        var rowPlan = saved.Undo.Plan(row.Id, 2);
        saved.AddSave(row, 40, "DD", "EE");
        saved.Disk["ring_d.tex"] = "EE";
        var again = saved.Run(rowPlan);
        Require(again.Stopped is not null && saved.Calls.Count == 0 && saved.Log.Entries.Single().Saves.Count == 4,
            $"history undo: a texture save after the plan refuses ({again})");

        // A save that lands while the undo runs is never trimmed away.
        var during = new Fixture(Path.Combine(folder, "texture-during"));
        var live = during.Texture("Texture edit", (10, "AA", "BB"), (20, "BB", "CC"), (30, "CC", "DD"));
        during.Disk["ring_d.tex"] = "DD";
        during.Fake.OnUndo = _ => during.AddSave(live, 40, "CC", "EE");
        var raced = during.Run(during.Undo.Plan(live.Id, 2));
        Require(raced is { Undone: 0, Of: 1, Stopped: not null } && during.Log.Entries.Single().Saves.Count == 4,
            $"history undo: a save during the undo stops the trim ({raced})");
    }

    private static void CheckDelegates(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Only", 0, fx.Mtrl("AA", "BB"));
        var undo = new HistoryUndo(fx.Log, fx.Undoers, _ => throw new IOException("The disk is gone."), (_, _) => true);
        var plan = undo.Plan(a.Id);
        Require(plan.Verdict == HistoryVerdict.ChangedOutside, $"history undo: a hash that throws reads as an absent file ({plan.Verdict})");
        var expired = new HistoryUndo(fx.Log, fx.Undoers, path => fx.HashOf(path), (_, _) => throw new IOException("The store is gone.")).Plan(a.Id);
        Require(expired.Verdict == HistoryVerdict.Expired, $"history undo: a backup check that throws reads as no backup ({expired.Verdict})");
        var result = undo.RunAsync(expired, true, true, CancellationToken.None).GetAwaiter().GetResult();
        Require(result.Stopped is not null && fx.Calls.Count == 0, $"history undo: an expired plan refuses with its reason ({result})");
    }

    private static void CheckTexture(string folder)
    {
        var fx = new Fixture(folder);
        var row = fx.Texture("Texture edit", (10, "AA", "BB"), (20, "BB", "CC"), (30, "CC", "DD"));
        fx.Disk["ring_d.tex"] = "DD";
        var back = fx.Run(fx.Undo.Plan(row.Id, 2));
        var trimmed = fx.Log.Entries.Single();
        Require(back == new HistoryRunResult(1, 1, null) && fx.Calls.SequenceEqual(["check Texture edit@2", "undo Texture edit@2"]),
            $"history undo: a texture save goes back with its own save ({back}, {string.Join(", ", fx.Calls)})");
        Require(trimmed.State == HistoryState.Done && trimmed.Saves.Count == 2 && trimmed.Files[0].AfterHash == "CC" && trimmed.LastAt == T0.AddMinutes(20) &&
                trimmed.UndoneAt is null,
            $"history undo: back to a save trims the row to match the disk ({trimmed.Saves.Count}, {trimmed.Files[0].AfterHash}, {trimmed.LastAt})");

        var original = new Fixture(Path.Combine(folder, "original"));
        var whole = original.Texture("Texture edit", (10, "AA", "BB"), (20, "BB", "CC"));
        original.Disk["ring_d.tex"] = "CC";
        var all = original.Run(original.Undo.Plan(whole.Id));
        Require(all == new HistoryRunResult(1, 1, null) && original.State(whole) == HistoryState.Undone && original.Log.Entries.Single().Saves.Count == 2 &&
                original.Calls.SequenceEqual(["check Texture edit@0", "undo Texture edit@0"]),
            $"history undo: back to the original marks the row undone ({all}, {string.Join(", ", original.Calls)})");

        // An editor save, a compression of the file, another editor save: the row is taken back on each side of the compression.
        var split = new Fixture(Path.Combine(folder, "split"));
        var edited = split.Texture("Texture edit", (10, "AA", "BB"), (30, "CC", "DD"));
        var compression = split.Add(HistorySource.Compression, "Compressed textures", 20, split.Mtrl("BB", "CC", "ring_d.tex") with { BackupPath = "c.tex" });
        split.Disk["ring_d.tex"] = "DD";
        var both = split.Run(split.Undo.Plan(edited.Id), undoChain: true);
        Require(both == new HistoryRunResult(2, 2, null) &&
                split.Calls.SequenceEqual(["check Texture edit@1", "check Compressed textures", "check Texture edit@0",
                    "undo Texture edit@1", "undo Compressed textures", "undo Texture edit@0"]) &&
                split.State(edited) == HistoryState.Undone && split.State(compression) == HistoryState.Undone,
            $"history undo: each operation passes its own save, in the plan's order ({both}, {string.Join(", ", split.Calls)})");

        var partial = new Fixture(Path.Combine(folder, "partial"));
        var first = partial.Texture("Texture edit", (10, "AA", "BB"), (30, "CC", "DD"));
        partial.Add(HistorySource.Compression, "Compressed textures", 20, partial.Mtrl("BB", "CC", "ring_d.tex") with { BackupPath = "c.tex" });
        partial.Disk["ring_d.tex"] = "DD";
        partial.Fake.UndoFails = "Compressed textures";
        partial.Fake.OnUndo = _ => partial.Disk["ring_d.tex"] = "CC";
        var stopped = partial.Run(partial.Undo.Plan(first.Id), undoChain: true);
        var row2 = partial.Log.Entries.Single(entry => entry.Id == first.Id);
        Require(stopped == new HistoryRunResult(0, 2, "Compressed textures: The backup is locked.") && row2.State == HistoryState.Done && row2.Saves.Count == 1 &&
                row2.Files[0].AfterHash == "CC" && row2.LastAt == T0.AddMinutes(10),
            $"history undo: a texture row taken back partway is trimmed, not counted ({stopped}, {row2.Saves.Count}, {row2.Files[0].AfterHash})");
        var rest = partial.Undo.Plan(first.Id);
        Require(rest.Verdict == HistoryVerdict.NeedsChain && rest.Changed.Count == 0 &&
                rest.Operations.Select(op => (op.Entry.Label, op.Save)).SequenceEqual([("Compressed textures", (int?)null), ("Texture edit", 0)]),
            $"history undo: after a partial run the log matches the disk ({rest.Verdict}, {rest.Changed.Count})");

        // Two runs keep two copies of the same row's file, and a trim in the same run leaves its Kept as it is.
        var twice = new Fixture(Path.Combine(folder, "kept-twice"));
        var kept = twice.Texture("Texture edit", (10, "AA", "BB"), (20, "BB", "CC"), (30, "CC", "DD"));
        twice.Disk["ring_d.tex"] = "ZZ";
        twice.WriteMod("ring_d.tex", "first outside");
        var one = twice.Run(twice.Undo.Plan(kept.Id, 2), overwriteChanged: true);
        var afterOne = twice.Log.Entries.Single();
        Require(one == new HistoryRunResult(1, 1, null) && afterOne.Saves.Count == 2 && afterOne.Kept.Count == 1,
            $"history undo: a trim in the same run keeps the row's kept copy ({one}, {afterOne.Kept.Count})");
        twice.Disk["ring_d.tex"] = "YY";
        twice.WriteMod("ring_d.tex", "second outside");
        var two = twice.Run(twice.Undo.Plan(kept.Id, 1), overwriteChanged: true);
        var afterTwo = twice.Log.Entries.Single();
        Require(two == new HistoryRunResult(1, 1, null) && afterTwo.Kept.Count == 2 && afterTwo.Kept[0].BackupPath != afterTwo.Kept[1].BackupPath &&
                afterTwo.Kept.Select(k => File.ReadAllText(k.BackupPath)).SequenceEqual(["first outside", "second outside"]),
            $"history undo: a second run keeps its own copy of the same file ({two}, {afterTwo.Kept.Count})");
    }

    private static void CheckCancel(string folder)
    {
        var fx = new Fixture(folder);
        var a = fx.Add(HistorySource.Material, "Older", 0, fx.Mtrl("AA", "BB"));
        var b = fx.Add(HistorySource.Material, "Newer", 10, fx.Mtrl("BB", "CC"));
        fx.Disk["ring.mtrl"] = "CC";
        using var cancel = new CancellationTokenSource();
        var cancellable = new List<bool>();
        fx.Fake.OnUndo = token =>
        {
            cancellable.Add(token.CanBeCanceled);
            cancel.Cancel();
        };
        var result = fx.Undo.RunAsync(fx.Undo.Plan(a.Id), true, false, cancel.Token).GetAwaiter().GetResult();
        Require(result == new HistoryRunResult(1, 2, "Cancelled") && fx.State(b) == HistoryState.Undone && fx.State(a) == HistoryState.Done &&
                cancellable.SequenceEqual([false]),
            $"history undo: a cancel lets the undo in progress finish, then stops ({result})");

        var early = new Fixture(Path.Combine(folder, "early"));
        var c = early.Add(HistorySource.Material, "Only", 0, early.Mtrl("AA", "BB"));
        early.Disk["ring.mtrl"] = "BB";
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var none = early.Undo.RunAsync(early.Undo.Plan(c.Id), true, false, cancelled.Token).GetAwaiter().GetResult();
        Require(none == new HistoryRunResult(0, 1, "Cancelled") && !early.Calls.Any(call => call.StartsWith("undo", StringComparison.Ordinal)),
            $"history undo: a cancel before the run writes nothing ({none})");
    }

    private sealed class Fixture
    {
        public readonly string Mods;
        public readonly HistoryLog Log;
        public readonly Dictionary<string, string> Disk = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Calls = [];
        public readonly FakeUndoer Fake;
        public readonly Dictionary<HistorySource, IHistoryUndoer> Undoers;
        public readonly HistoryUndo Undo;

        public Fixture(string folder, bool logged = true)
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Mods = Path.Combine(folder, "mods");
            Log = new HistoryLog(logged ? Path.Combine(folder, "log") : null);
            Fake = new FakeUndoer(Calls);
            Undoers = new Dictionary<HistorySource, IHistoryUndoer>
            {
                [HistorySource.Material] = Fake, [HistorySource.TextureSession] = Fake, [HistorySource.Compression] = Fake,
            };
            Undo = new HistoryUndo(Log, Undoers, HashOf, (_, _) => true);
        }

        public string HashOf(string path)
        {
            var relative = Path.GetRelativePath(Path.Combine(Mods, "Ring Mod"), Path.GetFullPath(path));
            return Disk.TryGetValue(relative, out var hash) ? hash : string.Empty;
        }

        public void WriteMod(string relative, string text)
        {
            var path = Path.Combine(Mods, "Ring Mod", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public HistoryState State(HistoryEntry entry) => Log.Entries.Single(listed => listed.Id == entry.Id).State;

        public HistoryRunResult Run(HistoryPlan plan, bool undoChain = false, bool overwriteChanged = false)
            => Undo.RunAsync(plan, undoChain, overwriteChanged, CancellationToken.None).GetAwaiter().GetResult();

        public HistoryEntry Add(HistorySource source, string label, int minutes, params HistoryFile[] files) => Log.Add(new HistoryEntry
        {
            Source = source, Label = label, ModDirectory = "Ring Mod", ModName = "Ring Mod", At = T0.AddMinutes(minutes), LastAt = T0.AddMinutes(minutes),
            Files = [.. files], Record = Guid.NewGuid().ToString("N"), State = HistoryState.Done,
        });

        public HistoryEntry Texture(string label, params (int Minutes, string Before, string After)[] saves)
        {
            var entry = Add(HistorySource.TextureSession, label, saves[^1].Minutes, Mtrl(saves[0].Before, saves[^1].After, "ring_d.tex") with { BackupName = "save0.bak" });
            entry.At = T0.AddMinutes(saves[0].Minutes);
            entry.Saves = [.. saves.Select((s, i) => new HistorySave { At = T0.AddMinutes(s.Minutes), BeforeHash = s.Before, AfterHash = s.After, BackupTargetId = "ab", BackupName = $"save{i}.bak" })];
            Log.Upsert(HistorySource.TextureSession, entry.Record, _ => entry);
            return entry;
        }

        public void AddSave(HistoryEntry row, int minutes, string before, string after) => Log.Upsert(HistorySource.TextureSession, row.Record, current =>
        {
            current!.Saves.Add(new HistorySave { At = T0.AddMinutes(minutes), BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = $"save{current.Saves.Count}.bak" });
            current.Files[0] = current.Files[0] with { AfterHash = after };
            current.LastAt = T0.AddMinutes(minutes);
            return current;
        });

        public HistoryFile Mtrl(string before, string after, string relative = "ring.mtrl") => new()
        {
            ModDirectory = "Ring Mod", ModName = "Ring Mod", ModRoot = Mods, RelativePath = relative, GamePath = relative,
            BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = "ring.bak",
        };
    }

    /// <summary> Records each call as "check Label[@save][ overwrite]", and throws when told to. </summary>
    private sealed class FakeUndoer(List<string> calls) : IHistoryUndoer
    {
        public string? CheckFails { get; set; }
        public string? UndoFails { get; set; }
        public Exception? UndoThrows { get; set; }
        public Action<CancellationToken>? OnUndo { get; set; }
        /// <summary> Each undo warns "Label warned", before it throws or not. </summary>
        public bool Warns { get; set; }
        /// <summary> A check or undo told to overwrite throws, as an undoer that refuses to overwrite would. </summary>
        public bool ThrowOnOverwrite { get; set; }

        public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
        {
            calls.Add(Call("check", entry, save, overwrite));
            if (overwrite && ThrowOnOverwrite)
                return Task.FromException(new InvalidOperationException("It can't overwrite."));
            return entry.Label == CheckFails ? Task.FromException(new InvalidOperationException("The backup is locked.")) : Task.CompletedTask;
        }

        public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
        {
            await Task.Yield();
            calls.Add(Call("undo", entry, save, overwrite));
            if (overwrite && ThrowOnOverwrite)
                throw new InvalidOperationException("It can't overwrite.");
            if (Warns)
                warnings?.Add($"{entry.Label} warned");
            if (UndoThrows is { } thrown)
                throw thrown;
            if (entry.Label == UndoFails)
                throw new IOException("The backup is locked.");
            OnUndo?.Invoke(token);
        }

        private static string Call(string kind, HistoryEntry entry, int? save, bool overwrite)
            => $"{kind} {entry.Label}{(save is { } s ? $"@{s}" : "")}{(overwrite ? " overwrite" : "")}";
    }
}
