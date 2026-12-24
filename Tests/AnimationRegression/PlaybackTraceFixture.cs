using System.Collections.Immutable;
using InstantEdit.Services.Animations.Preview;

/// <summary>The playback trace: what it stores and drops, calls from a job's thread, facts that can't be read, and its text read back.</summary>
internal static class PlaybackTraceFixture
{
    private static readonly PlaybackFacts Idle =
        new(true, 201, true, true, true, false, false, 0, false, null, false, false, false, false, false, false, false, false, false, false, false, false, false,
            null, null);

    private static ClipFacts Clip(int playhead) =>
        new(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, playhead, playhead, false, 3124, "A", null, null, null);

    private static PlaybackFacts Playing(int playhead) =>
        Idle with { Active = true, Timeline = 3124, Control = true, AtEnd = false, ModUp = true, Redrawn = true, Clip = Clip(playhead) };

    // A preview built and playing, with Live on over it.
    private static readonly TraceState Full = new("A", 3124, 201, true, true, true, true, true, true, true, true, true, true, true, 12, true, true, true,
        new LiveOver("B", 3124, 201, 60));

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Stored(check);
        Threads(check);
        Failures(check);
        Ring(check);
        ReadBack(check);
        StandInLimit(check);
        Recorded(check);
    }

    // Steps, facts and state written into a dump and read back, a run inside a run and a refused call among them, no real fingerprint in it.
    private static void ReadBack(Action<bool, string> check)
    {
        const string played = "0123456789abcdef0123456789abcdef";
        long now = 100;
        TraceState shown = default;
        var trace = new PlaybackTrace(() => now, () => shown);
        var waiting = default(PlaybackState) with { Waiting = true, BuildEpoch = 4 };
        var pressed = waiting with { Waiting = false };
        var building = pressed with { Job = true };
        var extra = new PlaybackExtra(5100, played, 201, false, false, false, false, null, -1, null, null, null, DisplayError: "");
        using (trace.Enter("Poll", () => Idle))
        {
            trace.Stepping(waiting, new PlaybackEvent(PlaybackEventKind.Poll), Idle, extra);
            now = 101;
            trace.Stepping(pressed, new PlaybackEvent(PlaybackEventKind.PreviewPressed), Idle, extra with { Now = 5103 });
            trace.Call("Play", "StartPreview", $"3124 {trace.Stand(played)} 201 body");
            trace.Done(Answer.No);
            trace.Stepped(building);
            trace.Done(Answer.Ok);
            trace.Stepped(building);
            trace.Stepping(building, new PlaybackEvent(PlaybackEventKind.Answered, Asked: new PlaybackOrder(PlaybackAct.StartWaiting, Asks: true), Answer: Answer.Ok),
                Idle, extra with { Now = 5101 });
            trace.Stepped(building with { BuildEpoch = 5 });
            trace.Call("Seek", "SyncPlayback", "0.5 A");
            shown = building.Shown(trace.Stand);
        }
        var dump = trace.Dump();
        check(!dump.Contains(played[..16], StringComparison.Ordinal), "trace: a real fingerprint never reaches the dump");
        var (from, lines) = PlaybackTrace.Read(dump);
        check(PlaybackTrace.Dump(from, lines) == dump, "trace: a dump reads back and writes back to the same text");
        check(lines is [{ Place: { Continues: false, Depth: 0 }, Step.Event.Kind: PlaybackEventKind.Poll }, { Place: { Continues: true, Depth: 1, Under: 1 } } nested,
                  { Place: { Continues: true, Depth: 0, Under: 0 }, Step.Event: { Kind: PlaybackEventKind.Answered, Asked.Act: PlaybackAct.StartWaiting } }, { Step: null } own] &&
              nested.Step?.Extra is { Now: 103, Played: "A", SessionActor: 201, Sought: -1, DisplayError: "" } && own.Calls.SequenceEqual(["Seek@SyncPlayback(0.5 A)"]),
            "trace: the lines read back with their places, events and extras");

        var step = new TraceStep(
            new PlaybackEvent(PlaybackEventKind.BuildPlay, Flag: true, Epoch: -1, Seconds: 1.25f, Timeline: 3124, Print: "", Actor: 201, Face: true, Loop: true,
                Asked: new PlaybackOrder(PlaybackAct.Play), Answer: Answer.Threw, Text: ""),
            new PlaybackExtra(7, "B", 0, true, true, true, true, 60, 12, "?", "", "?", "?", "?", true));
        check(PlaybackStepText.Parse(PlaybackStepText.Text(step, 9), 9) == step, "trace: every field of a step reads back as written");
        var facts = Playing(14) with
        {
            Paused = true, AtEnd = true, ModBusy = true, Display = true, DisplayError = true, DisplayBuilding = true, Building = true, Stopping = true, Looks = true,
            LooksLive = true, Links = true, Grouped = true, Built = true, Released = true, HeldSeconds = 1.5f, TargetShown = true,
            Clip = new ClipFacts(ClipMatch.Searching, ReadKey.MotionOnly, true, true, true, true, true, true, true, true, true, 14, 13, true,
                3124, "A", "B", "-", "F27") { Hold = ClipHold.BlenderMotion },
        };
        check(new[] { Idle, Playing(14), facts }.All(each => PlaybackFacts.Parse(each.Text()) == each), "trace: facts read back as written");
        TraceState[] states = [default, Full, Full with { Away = 48, Again = 1600, ReloadOwed = true, BuildOwed = new OwedPlay("F27", 3182, 201, false, true) }];
        check(states.All(state => TraceState.Parse(state.Text()) == state), "trace: the state reads back as written");
    }

    // The traces recorded in game that PlaybackRulesFixture replays: each writes back to its own text and holds nothing of the user's.
    private static void Recorded(Action<bool, string> check)
    {
        var hex = new System.Text.RegularExpressions.Regex("[0-9a-fA-F]{12,}");
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Traces3"), "*.trace.txt").Order(StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file).Replace("\r\n", "\n");
            var (start, entries) = PlaybackTrace.Read(text);
            check(PlaybackTrace.Dump(start, entries) == text && !text.Contains('/') && !text.Contains('\\') && !hex.IsMatch(text),
                $"trace: {Path.GetFileName(file)} writes back to its own text and holds no path and no real fingerprint");
        }
    }

    // A recording's decisions with a paused play's clip time left out, its pause kept: the time is the held time its facts gave it, which
    // varies between runs (Traces3's paused scenarios).
    internal static ImmutableArray<string> Decisions(string dump) =>
        [.. PlaybackTrace.Decisions(dump).Select(decision => PausedAt.Replace(decision, " paused)"))];

    private static readonly System.Text.RegularExpressions.Regex PausedAt = new(@" paused=[0-9.]+\)$");

    private static void Stored(Action<bool, string> check)
    {
        long now = 0;
        var trace = new PlaybackTrace(() => now);
        using (trace.Enter("Poll", () => Idle)) { }
        now = 16;
        using (trace.Enter("Poll", () => Idle)) { }
        check(PlaybackTrace.Parse(trace.Dump()).Length == 1, "trace: a frame whose facts didn't change and that called nothing isn't stored");
        // A clip plays: the playhead moves every frame, and nothing else does.
        for (var frame = 0; frame < 600; frame++)
        {
            now += 16;
            var at = frame;
            using (trace.Enter("Update.Sync", () => Playing(at))) { }
        }
        check(PlaybackTrace.Parse(trace.Dump()).Length == 2, "trace: a playing clip's moving playhead stores one entry, not one a frame");
        // The clip paused and scrubbed: the held clip time moves with the playhead, and stores no line by itself.
        for (var frame = 0; frame < 60; frame++)
        {
            now += 16;
            var at = 600 - frame;
            using (trace.Enter("Update.Live", () => Playing(at) with { Paused = true, HeldSeconds = at / 30f })) { }
        }
        check(PlaybackTrace.Parse(trace.Dump()) is [_, _, { Facts: { Paused: true, HeldSeconds: 20f } }],
            "trace: a paused clip's held time that moves with its playhead stores one entry, not one a frame");
        now += 16;
        using (trace.Enter("TogglePlay", () => Playing(600)))
        using (trace.Enter("Stop", () => throw new InvalidOperationException("never asked")))
        {
            trace.Call("Pause", "TogglePlay", "sounds");
            trace.Call("StopPlayback", "Stop");
        }
        var last = PlaybackTrace.Parse(trace.Dump())[^1];
        check(last.Name == "TogglePlay" && last.Calls.SequenceEqual(["Pause@TogglePlay(sounds)", "StopPlayback@Stop()"]),
            "trace: an entry opened inside another adds its calls to the outer one, in order");
        check(last.Facts?.Clip?.Playhead == 600, "trace: a stored entry keeps the playhead it had");
    }

    private static void Threads(Action<bool, string> check)
    {
        var trace = new PlaybackTrace(() => 0);
        using (trace.Enter("Update.Looks", () => Idle))
        {
            trace.Call("StopDisplay", "BeforeReload");
            var worker = new Thread(() => trace.Call("Redraw", "ShowAndReload", "201"));
            worker.Start();
            worker.Join();
        }
        // A job whose await resumed on the entries' thread removes the mod: a job's call, not a missed decision point.
        trace.Call("StopMod", "StopAndRedraw", job: true);
        trace.Call("Seek", "Seek", "1.5 A");
        var entries = PlaybackTrace.Parse(trace.Dump());
        check(entries.Any(e => e.Name == PlaybackTrace.Worker && e.Facts == null && e.Calls.SequenceEqual(["Redraw@ShowAndReload(201)"])),
            "trace: a call from a job's thread gets an entry of its own, without facts");
        check(entries.Single(e => e.Name == "Update.Looks").Calls.SequenceEqual(["StopDisplay@BeforeReload()"]),
            "trace: and is not written into the entry open on the framework thread");
        check(entries[^2].Name == PlaybackTrace.Worker && entries[^2].Calls.SequenceEqual(["StopMod@StopAndRedraw()"]),
            "trace: a job's call outside an entry is a worker's, whichever thread it resumed on");
        check(entries[^1].Name == PlaybackTrace.Loose, "trace: any other call on the entries' thread with none open is marked loose");
        // A job enters on its own thread while the framework thread has none open: its facts are never read there.
        var asked = false;
        var job = new Thread(() =>
        {
            using (trace.Enter("Job.BuildPlay", () => { asked = true; return Playing(0); }))
                trace.Call("Play", "StartPreview", "3124 A 201 body");
        });
        job.Start();
        job.Join();
        var after = PlaybackTrace.Parse(trace.Dump());
        check(!asked && after.Length == entries.Length + 1 && !after.Any(e => e.Name == "Job.BuildPlay") &&
              after[^1] is { Name: PlaybackTrace.Worker, Facts: null } && after[^1].Calls.SequenceEqual(["Play@StartPreview(3124 A 201 body)"]),
            "trace: an entry opened on another thread reads no facts and stores nothing, and its call is a worker's");
    }

    private static void Failures(Action<bool, string> check)
    {
        var trace = new PlaybackTrace(() => 0);
        using (trace.Enter("Poll", () => throw new InvalidOperationException("The playback is disposed."))) { }
        check(PlaybackTrace.Parse(trace.Dump()).Length == 0, "trace: facts that can't be read store nothing by themselves, and nothing is thrown");
        var thrown = false;
        try
        {
            using (trace.Enter("TogglePlay", () => throw new InvalidOperationException("The playback is disposed.")))
            {
                trace.Call("Pause", "TogglePlay", "sounds");
                throw new InvalidOperationException("The character is gone.");
            }
        }
        catch (InvalidOperationException e) when (e.Message == "The character is gone.") { thrown = true; }
        check(thrown, "trace: what a service call throws reaches the caller");
        var entries = PlaybackTrace.Parse(trace.Dump());
        check(entries.Length == 1 && entries[0].Facts == null && entries[0].Calls.Length == 1, "trace: the call that threw is recorded and its entry closed");
        using (trace.Enter("Poll", () => Idle)) { }
        check(PlaybackTrace.Parse(trace.Dump()).Length == 2, "trace: the next entry opens as usual after one that threw");
    }

    private static void Ring(Action<bool, string> check)
    {
        long now = 0;
        var trace = new PlaybackTrace(() => now);
        for (var i = 0; i < PlaybackTrace.Capacity + 50; i++)
        {
            now = i;
            using (trace.Enter("Replay", () => Idle))
                trace.Call("Play", "Replay", $"3124 {trace.Stand("print-" + i)} 201 body");
        }
        var entries = PlaybackTrace.Parse(trace.Dump());
        check(entries.Length == PlaybackTrace.Capacity && entries[0].Ms == 50, "trace: a full ring drops its oldest entries");
        check(trace.Dropped == 50, "trace: Dropped counts the entries the full ring lost");
        var clears = trace.Clears;
        using (trace.Enter("Poll", () => Idle))
            trace.Clear();
        check(PlaybackTrace.Parse(trace.Dump()).Length == 0 && trace.Stand("another") == "A" && trace.Dropped == 0,
            "trace: Clear empties the ring, the stand-ins and the count of dropped entries, also with an entry open");
        check(clears == 0 && trace.Clears == 1, "trace: Clears counts a Clear");
    }

    // The stand-ins: the trace clears itself once it holds 1000, never while an entry is open, and Dropped says it lost its start.
    private static void StandInLimit(Action<bool, string> check)
    {
        long now = 0;
        var trace = new PlaybackTrace(() => now);
        for (var i = 0; i < 999; i++)
        {
            now = i;
            using (trace.Enter("Replay", () => Idle))
                trace.Call("Play", "Replay", $"3124 {trace.Stand("print-" + i)} 201 body");
        }
        check(trace.Dropped == 599 && trace.Stand("print-0") == "A" && trace.Clears == 0, "trace: 999 stand-ins clear nothing");
        using (trace.Enter("Replay", () => Idle))
        {
            for (var i = 999; i < 1100; i++)
                trace.Stand("print-" + i);
            trace.Call("Play", "Replay", "3124 A 201 body");
            check(trace.Stand("print-0") == "A" && trace.Dropped == 599, "trace: an open entry is never cleared, however many stand-ins it takes");
        }
        check(trace.Dropped == 1000 && PlaybackTrace.Parse(trace.Dump()).Length == 0 && trace.Stand("another") == "A",
            "trace: at 1000 stand-ins the trace clears itself when the entry ends, counting every line it lost since the last Clear");
        check(trace.Clears == 1, "trace: Clears counts the trace clearing itself");
        trace.Clear();
        check(trace.Dropped == 0, "trace: a Clear after the trace cleared itself counts from 0 again");

        // Only the entries' thread clears: a job's call from another thread can't empty the stand-ins under an entry reading its facts.
        trace = new PlaybackTrace(() => 0);
        using (trace.Enter("Poll", () => Idle)) { }
        for (var i = 0; i < 1000; i++)
            trace.Stand("print-" + i);
        var asked = false;
        var job = new Thread(() =>
        {
            trace.Call("Redraw", "Preview", "201", job: true);
            using (trace.Enter("Job.BuildPlay", () => { asked = true; return Idle; })) { }
        });
        job.Start();
        job.Join();
        check(trace.Dropped == 0 && trace.Stand("print-0") == "A" && !asked,
            "trace: a job's call from another thread clears nothing, and a job's entry still reads no facts");
        using (trace.Enter("Poll", () => Idle)) { }
        check(trace.Dropped == 2 && trace.Stand("another") == "A", "trace: the next entry's end on the entries' thread clears it");
    }
}
