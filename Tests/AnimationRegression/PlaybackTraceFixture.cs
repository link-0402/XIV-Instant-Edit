using System.Collections.Immutable;
using InstantEdit.Services.Animations.Preview;

/// <summary>The playback trace: what it stores, what a call from a job's thread becomes, the state it shows, the play group's marks, and its text, read back.</summary>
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
        Text(check, reject);
        States(check);
        StateText(check, reject);
        Order(check);
        Group(check);
        Compare(check);
        Lines(check);
        Unasked(check);
        StandInLimit(check);
        Steps(check, reject);
        Recorded(check);
    }

    // Version 2: the steps an entry took, one line each with what it was given, where it sits in its entry, its calls' answers; the text
    // read back; and version 1 still read and written as it was.
    private static void Steps(Action<bool, string> check, Action<Action, string> reject)
    {
        // A Poll whose order 1 runs the waiting preview's press inside it (its play refused), then the Poll's asked order's answer, and a
        // call of the entry's own outside a step. The rules' clock is 5000 ms ahead of the trace's, and once 2 ms off it.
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
        const string facts = "available actor=201 drawn shown target";
        const string written =
            "# playback trace 2\n" +
            "start | idle\n" +
            "100 Poll | " + facts + " | Poll played=A actor=201 sought=-1 displayerror=- | job | \n" +
            "101 Poll >1 | " + facts + " | PreviewPressed now=103 played=A actor=201 sought=-1 displayerror=- | job | Play@StartPreview(3124 A 201 body)=no\n" +
            "101 Poll + | " + facts + " | Answered(asked=StartWaiting answer=Ok) played=A actor=201 sought=-1 displayerror=- | job | \n" +
            "101 Poll + | - | - | job | Seek@SyncPlayback(0.5 A)\n";
        check(dump == written, $"trace v2: an entry's steps are a line each under its name, a run inside a run under its order, its answers after its calls, the entry's own calls last ({dump.Replace("\n", "\\n")})");
        check(!dump.Contains("0123456789abcdef", StringComparison.Ordinal), "trace v2: a real fingerprint in the steps' extras never reaches the dump");
        var (from, lines) = PlaybackTrace.Read(dump);
        check(PlaybackTrace.Dump(from, lines) == dump && PlaybackTrace.Dump(PlaybackTrace.Read(dump.Replace("\n", "\r\n")).Start, PlaybackTrace.Read(dump.Replace("\n", "\r\n")).Entries) == dump,
            "trace v2: a dump reads back and writes back to the same text, also with CRLF line ends");
        check(lines is [{ Place: { Continues: false, Depth: 0 }, Step.Event.Kind: PlaybackEventKind.Poll }, { Place: { Continues: true, Depth: 1, Under: 1 } } nested,
                  { Place: { Continues: true, Depth: 0, Under: 0 }, Step.Event: { Kind: PlaybackEventKind.Answered, Asked.Act: PlaybackAct.StartWaiting } }, { Step: null } own] &&
              nested.Step?.Extra is { Now: 103, Played: "A", SessionActor: 201, Sought: -1, DisplayError: "" } && own.Calls.SequenceEqual(["Seek@SyncPlayback(0.5 A)"]) &&
              lines.All(line => line.Version == 2),
            "trace v2: the lines read back with their places, events and extras");
        var once = $"# playback trace 1\nstart | idle\n100 Poll | {facts} | job | Play@StartPreview(3124 A 201 body); Seek@SyncPlayback(0.5 A)\n";
        check(PlaybackTrace.Decisions(dump).SequenceEqual(PlaybackTrace.Decisions(once)) && PlaybackTrace.Decisions(dump).SequenceEqual(["Poll: Play@StartPreview(3124 A 201 body)"]),
            "trace v2: the decisions of a version 2 dump are the version 1 dump's of the same steps, without the answers");
        var (onceFrom, onceLines) = PlaybackTrace.Read(once);
        check(PlaybackTrace.Dump(onceFrom, onceLines) == once && onceLines.All(line => line is { Version: 1, Step: null }), "trace v2: a version 1 dump still reads, and writes back as it was");

        // The same frame again, its steps calling nothing on the same facts and state: nothing stored.
        using (trace.Enter("Poll", () => Idle))
        {
            trace.Stepping(building, new PlaybackEvent(PlaybackEventKind.Poll), Idle, extra);
            trace.Stepped(building);
        }
        check(PlaybackTrace.Parse(trace.Dump()).Length == 4, "trace v2: an entry whose steps called nothing and changed nothing isn't stored");
        // Steps outside an entry, and a step a throw left unended: nothing happens, and the line shows the state after the entry.
        trace.Stepping(building, new PlaybackEvent(PlaybackEventKind.Poll), Idle, extra);
        trace.Done(Answer.No);
        trace.Stepped(building);
        shown = default;
        using (trace.Enter("TogglePlay", () => Idle))
        {
            trace.Stepping(building, new PlaybackEvent(PlaybackEventKind.PlayToggled), Idle, extra);
            trace.Call("Pause", "TogglePlay", "sounds");
        }
        check(PlaybackTrace.Parse(trace.Dump()) is [_, _, _, _, { Name: "TogglePlay", State: { Job: false }, Step.Event.Kind: PlaybackEventKind.PlayToggled } thrown] &&
              thrown.Calls.SequenceEqual(["Pause@TogglePlay(sounds)"]),
            "trace v2: steps outside an entry note nothing, and a step a throw left unended shows the state after its entry");

        // Every field of an event and of the extras, written and read back.
        var full = new TraceStep(
            new PlaybackEvent(PlaybackEventKind.BuildPlay, Flag: true, Epoch: -1, Seconds: 1.25f, Timeline: 3124, Print: "", Actor: 201, Face: true, Loop: true,
                Asked: new PlaybackOrder(PlaybackAct.Play), Answer: Answer.Threw, Text: ""),
            new PlaybackExtra(7, "B", 0, true, true, true, true, 60, 12, "?", "", "?", "?", "?", true));
        var text = PlaybackStepText.Text(full, 9);
        check(text == "BuildPlay(flag epoch=-1 seconds=1.25 timeline=3124 print=- actor=201 face loop asked=Play answer=Threw text=-) now=7 played=B actor=0 " +
              "groupplaying nodisplay faceclip carried length=60 sought=12 unavailable skeleton=- faceproblem displayerror buildfailed stopended" &&
              PlaybackStepText.Parse(text, 9) == full && PlaybackStepText.Text(new TraceStep(new PlaybackEvent(PlaybackEventKind.Poll), default(PlaybackExtra) with { Now = 9 }), 9) == "Poll",
            $"trace v2: every field of a step is written, a text only as set, and read back; defaults are left out ({text})");
        check(PlaybackStepText.Absolute(PlaybackStepText.Relative(new PlaybackEvent(PlaybackEventKind.BuildPlay, Epoch: 7), waiting with { BuildEpoch = 7 }), default) ==
              new PlaybackEvent(PlaybackEventKind.BuildPlay, Epoch: 0) &&
              PlaybackStepText.Relative(new PlaybackEvent(PlaybackEventKind.LooksEnded, Epoch: 3), default(PlaybackState) with { LooksEpoch = 5 }).Epoch == -2,
            "trace v2: an event's epoch is written from the state's own, and read back onto another state's");
        foreach (var bad in new[]
                 {
                     "# playback trace 2\nstart | idle\n0 Poll | - | - | \n", "# playback trace 2\nstart | idle\n0 Poll | - | Poll bogus | idle | \n",
                     "# playback trace 2\nstart | idle\n0 Poll >0 | - | Poll | idle | \n", "# playback trace 2\nstart | idle\n0 Poll ++ | - | Poll | idle | \n",
                     "# playback trace 2\nstart | idle\n0 Poll > | - | Poll | idle | \n", "# playback trace 2\nstart | idle\n0 Poll + x | - | Poll | idle | \n",
                     "# playback trace 2\nstart | idle\n0 Poll | - | Poll sought=1 played=A | idle | \n", "# playback trace 2\nstart | idle\n0 Poll | - | Nope | idle | \n",
                     "# playback trace 2\nstart | idle\n0 Poll | - | Poll() | idle | \n", "# playback trace 2\nstart | idle\n0 Poll | - | Poll now=0 | idle | \n",
                     "# playback trace 3\nstart | idle\n",
                 })
            reject(() => PlaybackTrace.Parse(bad), $"trace v2: text it can't have written is refused (\"{bad.Replace("\n", "\\n")}\")");
    }

    // The traces recorded in game (Bridge trace-scenarios.txt), one file per workspace and run: <name>.a.trace.txt and <name>.b.trace.txt.
    private static readonly string[] RecordedScenarios =
    [
        "preview-start-stop", "live-after-stop", "look-reload-preview", "look-reload-live", "look-reload-paused-preview", "look-reload-paused-live",
        "redraw-playing-preview", "redraw-lone-nonloop", "redraw-paused-live", "redraw-paused-over-preview",
        "mod-off-partner-live.you", "mod-off-partner-live.partner1", "group-hold.you", "group-hold.partner1", "save-live", "save-live-look",
        "mod-off-reload", "display-ends-over-preview", "gpose-left", "redraw-face-preview", "redraw-overlay-preview", "redraw-playing-live",
        "redraw-playing-over-preview", "loader-over-preview", "partner-despawned", "physics-walk-over-preview",
        "preview-over-live", "live-off-over-preview", "live-error.you", "live-error.partner1", "preview-waits.you", "preview-waits.partner1",
        "preview-refused", "back-to-start", "step-pauses",
    ];

    // Recorded once, by chance: preview-redraw-slow (the preview's own redraw took longer than its wait, so the asked play was refused).

    // The scenarios phase 3 added, recorded only in Traces3.
    private static readonly string[] RecordedSince3 =
    [
        "live-after-save-back", "live-after-save-stop", "preview-waits-busy.you", "preview-waits-busy.partner1", "preview-waits-save.you",
        "preview-waits-save.partner1",
    ];

    // The partner's preview waits because the animation service both actors share is building the other's: its first facts hold that build.
    private static readonly string[] StartsWhileBuilding = ["preview-waits.partner1.", "preview-waits-busy.partner1.", "preview-waits-save.partner1."];

    // And in preview-waits-busy the partner's own preview mod is held busy from before the press (Bridge 896).
    private static readonly string[] StartsWhileBusy = ["preview-waits-busy.partner1."];

    // Version 1 (Traces, phase 1) and version 2 (Traces2, phase 2's second run in game; Traces3, phase 3's) of the same scenarios.
    private static void Recorded(Action<bool, string> check)
    {
        foreach (var name in new[] { "Traces", "Traces2", "Traces3" })
            Recorded(check, Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
    }

    private static void Recorded(Action<bool, string> check, string folder)
    {
        // Version 1's checks read as they did; version 2's name their folder.
        var tag = Path.GetFileName(folder) == "Traces" ? "" : Path.GetFileName(folder) + "/";
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.trace.txt") : [];
        var hex = new System.Text.RegularExpressions.Regex("[0-9a-fA-F]{12,}");
        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var label = tag + name;
            var text = File.ReadAllText(file).Replace("\r\n", "\n");
            TraceState? start;
            ImmutableArray<TraceEntry> entries;
            try { (start, entries) = PlaybackTrace.Read(text); }
            catch (Exception e)
            {
                check(false, $"trace: {label} parses ({e.Message})");
                continue;
            }
            check(PlaybackTrace.Dump(start, entries) == text, $"trace: {label} writes back to its own text");
            check(!text.Contains('/') && !text.Contains('\\') && !hex.IsMatch(text), $"trace: {label} holds no path and no real fingerprint");
            check(start is { Job: false, Waiting: false, LiveWanted: false }, $"trace: {label} starts from the Timeline's own idle");
            var first = entries.FirstOrDefault(e => e.Facts != null)?.Facts;
            var building = StartsWhileBuilding.Any(scenario => name.StartsWith(scenario, StringComparison.Ordinal));
            var busy = StartsWhileBusy.Any(scenario => name.StartsWith(scenario, StringComparison.Ordinal));
            check(first is { ModUp: false, Display: false, Stopping: false, Looks: false } && first.ModBusy == busy && first.Building == building,
                busy
                    ? $"trace: {label}'s first facts show the other actor's build, its own preview mod busy and no mod, display, stop or look reload"
                    : building
                    ? $"trace: {label}'s first facts show the other actor's build and no mod, display, stop or look reload"
                    : $"trace: {label}'s first facts show no mod, display, stop, look reload or build");
            check(entries.All(e => e.Name != PlaybackTrace.Loose), $"trace: {label} has no Loose line");
        }

        var unstablePath = Path.Combine(folder, "unstable.txt");
        var unstable = File.Exists(unstablePath) ? File.ReadAllLines(unstablePath) : [];
        foreach (var scenario in Path.GetFileName(folder) == "Traces3" ? [.. RecordedScenarios, .. RecordedSince3] : RecordedScenarios)
        {
            var a = Path.Combine(folder, scenario + ".a.trace.txt");
            var b = Path.Combine(folder, scenario + ".b.trace.txt");
            if (!File.Exists(a) || !File.Exists(b))
            {
                check(false, $"trace: {tag}{scenario} was recorded twice");
                continue;
            }
            if (unstable.Any(line => line.StartsWith(scenario + " ", StringComparison.Ordinal) || line == scenario))
                continue;
            check(Decisions(File.ReadAllText(a).Replace("\r\n", "\n")).SequenceEqual(Decisions(File.ReadAllText(b).Replace("\r\n", "\n"))),
                $"trace: {tag}{scenario} decides the same in both recordings");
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
        check(trace.Stand("print-0") == "A" && trace.Stand("print-25") == "Z" && trace.Stand("print-26") == "F27" && trace.Stand(null) == "-" && trace.Stand("") == "-",
            "trace: fingerprints get stand-ins in order of first use");
        var clears = trace.Clears;
        using (trace.Enter("Poll", () => Idle))
            trace.Clear();
        check(PlaybackTrace.Parse(trace.Dump()).Length == 0 && trace.Stand("another") == "A" && trace.Dropped == 0,
            "trace: Clear empties the ring, the stand-ins and the count of dropped entries, also with an entry open");
        check(clears == 0 && trace.Clears == 1, "trace: Clears counts a Clear");
    }

    private static void Text(Action<bool, string> check, Action<Action, string> reject)
    {
        var full = Playing(14) with
        {
            Paused = true, AtEnd = true, ModBusy = true, Display = true, DisplayError = true, Building = true, Stopping = true, Looks = true, LooksLive = true,
            Links = true, Grouped = true, Built = true, Released = true, HeldSeconds = 1.5f,
            Clip = new ClipFacts(ClipMatch.Searching, ReadKey.MotionOnly, true, true, true, true, true, true, true, true, true, 14, 13, true,
                3124, "A", "B", "C", "F27"),
        };
        var bare = Playing(0) with { Clip = Clip(0) with { ClipTimeline = 0, Bound = null } };
        // Live on a clip whose binding is unknown: set but empty, written as the state and the calls write it.
        var empty = Playing(0) with { Clip = Clip(0) with { Bound = "-", ClipBound = "-", FileBound = "-" } };
        foreach (var facts in new[]
                 {
                     Idle, Playing(0), full, bare, empty, Idle with { LooksLive = true }, Idle with { Built = true },
                     Idle with { Actor = null, Available = false, Drawn = false, Shown = false, TargetDrawn = false },
                     Idle with { Released = true }, Idle with { HeldSeconds = 0f }, Idle with { HeldSeconds = 2.25f }, Idle with { HeldSeconds = -0.5f },
                     Playing(14) with { Clip = Clip(14) with { Followed = true } }, Idle with { Actor = 202, Shown = false, TargetShown = true },
                     Playing(14) with { Display = true, DisplayError = true, DisplayBuilding = true },
                 })
            check(PlaybackFacts.Parse(facts.Text()) == facts, $"trace: facts read back as written ({facts.Text()})");
        check((Idle with { TargetShown = true }).Text().Contains(" target targetshown", StringComparison.Ordinal) && !Playing(14).Text().Contains("targetshown", StringComparison.Ordinal) &&
              !(Idle with { TargetShown = true }).SameButPlayhead(Idle),
            "trace: whether the target's own actor shows is written after target, left out when not, and a change of it is stored [Q3]");
        check((Playing(14) with { Display = true, DisplayError = true, DisplayBuilding = true }).Text().Contains(" display displayerror displaybuilding", StringComparison.Ordinal) &&
              !Playing(14).Text().Contains("displaybuilding", StringComparison.Ordinal),
            "trace: a newer build of the display is written after displayerror, left out when not [cell 23]");
        check((Playing(14) with { Clip = Clip(14) with { Scrub = true, Followed = true } }).Text().Contains(" scrub followed", StringComparison.Ordinal) &&
              !Playing(14).Text().Contains("followed", StringComparison.Ordinal) &&
              !(Playing(14) with { Clip = Clip(14) with { Followed = true } }).SameButPlayhead(Playing(14)),
            "trace: whether the playhead took this play's clip time is written after scrub, left out when not, and a change of it is stored [Q2/5.6]");
        check(full.Text().StartsWith(
                  "available actor=201 drawn shown target active paused timeline=3124 control end=1 mod modbusy display displayerror building stopping " +
                  "looks lookslive links grouped redrawn built released held=1.500 clip(", StringComparison.Ordinal) &&
              !Playing(14).Text().Contains("lookslive", StringComparison.Ordinal) && !Playing(14).Text().Contains("built", StringComparison.Ordinal),
            "trace: whose look reload runs and whether the built preview's files are there are written after looks and redrawn, and left out when false");
        check(!Playing(14).Text().Contains("released", StringComparison.Ordinal) && !Playing(14).Text().Contains("held", StringComparison.Ordinal) &&
              (Idle with { HeldSeconds = 1.2345f }).Text().EndsWith(" held=1.235", StringComparison.Ordinal) &&
              (Idle with { HeldSeconds = 0f }).Text().EndsWith(" held=0.000", StringComparison.Ordinal),
            "trace: the replay owed and the held clip time are written after built, the time to three decimals, and left out when not set");
        // A dump with both, read back and written again byte for byte.
        var redrawn = "# playback trace 2\nstart | idle\n" +
                      $"40 Update.Live | {full.Text()} | Live sought=13 | print=A timeline=3124 actor=201 | \n" +
                      $"56 Poll | {(Idle with { Released = true, HeldSeconds = 2.25f }).Text()} | Poll now=50 | idle | \n";
        var (redrawnStart, redrawnLines) = PlaybackTrace.Read(redrawn);
        check(PlaybackTrace.Dump(redrawnStart, redrawnLines) == redrawn && redrawnLines[0].Facts == full &&
              redrawnLines[1].Facts is { Released: true, HeldSeconds: 2.25f, Clip: null },
            "trace: a dump whose facts hold the replay owed and the held clip time reads back and writes back byte for byte");
        check(empty.Text().EndsWith("clipline=3124 bound=- clipbound=- filebound=-)", StringComparison.Ordinal),
            "trace: a clip binding that is set but empty is written -");
        check(Playing(14).Text() ==
              "available actor=201 drawn shown target active timeline=3124 control end=0 mod redrawn clip(match=Matched key=Same decoded playhead=14 sought=14 clipline=3124 bound=A)",
            "trace: the facts' text is the one the fixtures hold");
        check(full.Text().EndsWith("scrub clipline=3124 bound=A clipbound=B filebound=C basebound=F27)", StringComparison.Ordinal) &&
              bare.Text().EndsWith("clip(match=Matched key=Same decoded playhead=0 sought=0)", StringComparison.Ordinal),
            "trace: the clip's own timeline and bindings are written as stand-ins, and left out when there are none");
        check(Playing(14).SameButPlayhead(Playing(90)) && !Playing(14).SameButPlayhead(Playing(14) with { Paused = true }) && !Idle.SameButPlayhead(null),
            "trace: facts compare without the playhead");
        check(!Playing(14).SameButPlayhead(Playing(14) with { Clip = Clip(14) with { Bound = "B" } }) &&
              !Playing(14).SameButPlayhead(Playing(14) with { Clip = Clip(14) with { ClipTimeline = 3125 } }),
            "trace: the clip's own timeline and binding count as steady facts");
        reject(() => PlaybackFacts.Parse("available actor=you"), "trace: facts text that can't be read is refused");
        reject(() => PlaybackFacts.Parse("available clip(match=Matched key=Same playhead=0 sought=0 bound=0123456789abcdef)"),
            "trace: a clip binding that isn't a stand-in is refused");
        foreach (var text in new[]
                 {
                     "available clip(match=Matched key=Same playhead=0 sought=0 bound=)", "available built redrawn", "available looks looks",
                     "available clip(match=Matched key=Same playhead=0 sought=0 lookslive)",
                     "available held=1.5", "available held=1.500 released", "available released released", "available held=NaN", "available held=x",
                     "available held=", "available clip(match=Matched key=Same playhead=0 sought=0 held=1.500)", "available targetshown target",
                     "available target targetshown targetshown",
                 })
            reject(() => PlaybackFacts.Parse(text), $"trace: facts text it can't have written is refused (\"{text}\")");

        long now = 0;
        var trace = new PlaybackTrace(() => now);
        using (trace.Enter("StartPreview", () => Idle)) { }
        now = 412;
        using (trace.Enter("Job.BuildPlay", () => Playing(0)))
            trace.Call("Play", "StartPreview", $"3124 {trace.Stand("0123456789abcdef0123456789abcdef")} 201 body");
        now = 430;
        using (trace.Enter("Update.Mirror", () => Playing(1)))
            trace.Call("SetSpeed", "KeepSpeed", "1");
        using (trace.Enter("Update.Sync", () => Playing(1)))
            trace.Call("Seek", "SyncPlayback", "0.5 A");
        using (trace.Enter("Group.PlayAgain", () => Playing(40)))
            trace.Call("Play", "PlayAgain", "3124 A 201 body");
        var dump = trace.Dump();
        check(dump.StartsWith("# playback trace 2\nstart | -\n0 StartPreview | available actor=201 drawn shown target | - | - | \n412 Job.BuildPlay | ", StringComparison.Ordinal) &&
              dump.Contains(" | - | - | Play@StartPreview(3124 A 201 body)\n", StringComparison.Ordinal),
            "trace: the dump has a header, a start line and one line an entry that stepped nothing, without a state reader no state");
        check(!dump.Contains("0123456789abcdef", StringComparison.Ordinal), "trace: a real fingerprint never reaches the dump");
        var (from, parsed) = PlaybackTrace.Read(dump);
        check(from == null && parsed.Length == 5 && parsed[1] is { Ms: 412, Name: "Job.BuildPlay", State: null } && parsed[1].Facts == Playing(0),
            "trace: a dump reads back entry by entry");
        var (crlfFrom, crlf) = PlaybackTrace.Read(dump.Replace("\n", "\r\n"));
        check(PlaybackTrace.Dump(from, parsed) == dump && PlaybackTrace.Dump(crlfFrom, crlf) == dump,
            "trace: entries write back to the same text, also from a file checked out with CRLF line ends");
        check(PlaybackTrace.Decisions(dump).SequenceEqual(["Job.BuildPlay: Play@StartPreview(3124 A 201 body)"]),
            "trace: the decisions leave out the mirror calls and what the play group ordered");
        reject(() => PlaybackTrace.Parse("12 Poll | available | - | "), "trace: a dump without its header is refused");
        reject(() => PlaybackTrace.Parse("# playback trace 1\n12 Poll | available | - | \n"), "trace: a dump without its start line is refused");
        reject(() => PlaybackTrace.Parse("# playback trace 1\n"), "trace: a header alone is refused");
        reject(() => PlaybackTrace.Parse("# playback trace 1\nstart | -\n12 Poll | available | \n"), "trace: a line in the old three-part form is refused");
    }

    private static void States(Action<bool, string> check)
    {
        long now = 0;
        var state = default(TraceState);
        var trace = new PlaybackTrace(() => now, () => state);
        using (trace.Enter("Poll", () => Idle)) { }
        now = 16;
        using (trace.Enter("QueuePreview", () => Idle))
            state = state with { Waiting = true };
        var entries = PlaybackTrace.Parse(trace.Dump());
        check(entries.Length == 2 && entries[1] is { Name: "QueuePreview", Calls.Length: 0 } && entries[1].State == state,
            "trace: an entry that called nothing and saw the same facts is stored when the state changed, with the new state");
        now = 32;
        using (trace.Enter("Poll", () => Idle)) { }
        check(PlaybackTrace.Parse(trace.Dump()).Length == 2, "trace: and isn't stored when the state stayed the same");

        // Against the start state before any line, then against the last stored line's, whatever a worker stored between.
        state = default(TraceState) with { Job = true };
        trace = new PlaybackTrace(() => now, () => state);
        using (trace.Enter("Poll", () => null)) { }
        var (from, none) = PlaybackTrace.Read(trace.Dump());
        check(none.Length == 0 && from == state, "trace: the start state is read at the first entry, and an entry with the same state isn't stored");
        using (trace.Enter("Poll", () => null))
            state = state with { Job = false };
        var worker = new Thread(() => trace.Call("Redraw", "Preview", "201", job: true));
        worker.Start();
        worker.Join();
        using (trace.Enter("Poll", () => null)) { }
        state = state with { Job = true };
        using (trace.Enter("Poll", () => null)) { }
        entries = PlaybackTrace.Parse(trace.Dump());
        check(entries.Length == 3 && entries[0].State == default(TraceState) && entries[1].Name == PlaybackTrace.Worker && entries[2].State == state,
            "trace: an entry's state is compared with the last stored line's that has one, else the start state");

        // Clear: the state as it is then is the start, with the new stand-ins.
        string? playing = "fingerprint-one";
        PlaybackTrace? held = null;
        held = new PlaybackTrace(() => now, () => default(TraceState) with { Print = playing is { } print ? held!.Stand(print) : null, Job = true });
        held.Stand("another");
        for (var i = 0; i < PlaybackTrace.Capacity + 3; i++)
            held.Call("Seek", "Seek", "0 A");
        check(held.Dropped == 3, "trace: Dropped counts the lines outside an entry too");
        held.Clear();
        // Nothing plays any more after the Clear: the start line keeps what the reader gave at the Clear (a read at the dump would give "start | job").
        playing = null;
        check(held.Dump() == "# playback trace 2\nstart | print=A job\n" && held.Dropped == 0 && held.Stand("another") == "B",
            "trace: Clear takes the state of that moment as the start, with the stand-ins it starts again");
        // The state now differs from the start (nothing plays), so this entry is stored.
        using (held.Enter("Stop", () => null)) { }
        check(PlaybackTrace.Parse(held.Dump()) is [{ Name: "Stop", State: { Print: null, Job: true } }], "trace: after Clear the start state is what an entry is compared with");

        // Lines outside an entry have no state.
        trace = new PlaybackTrace(() => 0, () => state);
        using (trace.Enter("Update.Looks", () => Idle))
        {
            worker = new Thread(() => trace.Call("Redraw", "ShowAndReload", "201"));
            worker.Start();
            worker.Join();
        }
        trace.Call("Seek", "Seek", "1.5 A");
        var dump = trace.Dump();
        entries = PlaybackTrace.Parse(dump);
        check(entries.Where(e => e.Name is PlaybackTrace.Worker or PlaybackTrace.Loose).Count() == 2 &&
              entries.Where(e => e.Name is PlaybackTrace.Worker or PlaybackTrace.Loose).All(e => e.State == null) &&
              dump.Contains("0 Worker | - | - | - | Redraw@ShowAndReload(201)\n", StringComparison.Ordinal) &&
              dump.Contains("0 Loose | - | - | - | Seek@Seek(1.5 A)\n", StringComparison.Ordinal),
            "trace: Worker and Loose lines show - for the state");
    }

    private static void StateText(Action<bool, string> check, Action<Action, string> reject)
    {
        check(default(TraceState).Text() == "idle" && TraceState.Parse("idle") == default, "trace: the default state is written idle and read back");
        check(Full.Text() == "print=A timeline=3124 actor=201 face loop armed job waiting live livestarted liveredrawn liveafter livelooks drawwait hold=12 " +
              "started previewerror liveerror over(print=B timeline=3124 actor=201 length=60)",
            "trace: the state's text is the one the fixtures hold");
        var idle = default(TraceState);
        TraceState[] states =
        [
            Full, Full with { LivePreview = Full.LivePreview!.Value with { Frames = null } }, idle with { Print = "-" }, idle with { Print = "F27" },
            idle with { Timeline = 3124 }, idle with { Actor = 0 }, idle with { Face = true }, idle with { Loop = true }, idle with { RepeatArmed = true },
            idle with { Job = true }, idle with { Waiting = true }, idle with { LiveWanted = true }, idle with { LiveStarted = true },
            idle with { LiveRedrawn = true }, idle with { LiveReloaded = true }, idle with { LiveAfterPreview = true }, idle with { LiveLooks = true }, idle with { DrawWait = true },
            idle with { ReloadHold = 0 }, idle with { MemberStarted = true }, idle with { PreviewError = true }, idle with { LiveError = true },
            idle with { LivePreview = new LiveOver("A", 0, 0, null) }, idle with { Away = 0 }, idle with { Away = 48 }, idle with { Again = 0 },
            idle with { Again = 1523 }, Full with { Away = 48, Again = 1600 }, idle with { ReloadOwed = true },
            idle with { BuildOwed = new OwedPlay("A", 3182, 201, true, true) }, idle with { BuildOwed = new OwedPlay("-", 0, null, false, false) },
            Full with { BuildOwed = new OwedPlay("F27", 3182, 201, false, true), ReloadOwed = true },
        ];
        foreach (var state in states)
            check(TraceState.Parse(state.Text()) == state, $"trace: the state reads back as written ({state.Text()})");
        check((idle with { Again = 1600, ReloadOwed = true, MemberStarted = true, BuildOwed = new OwedPlay("A", 3182, 201, false, true) }).Text() ==
              "again=1.600 reloadowed started build(print=A timeline=3182 actor=201 loop)",
            "trace: a job's step owed until the character shows is written after the clip time to go back to, the build's play before Live's built preview [slow redraw]");
        check((idle with { Actor = 0, ReloadHold = 0 }).Text() == "actor=0 hold=0", "trace: actor 0 and frame 0 are written, not taken for none");
        check((idle with { ReloadHold = 12, Away = 0, Again = 1600, MemberStarted = true }).Text() == "hold=12 away=0 again=1.600 started",
            "trace: the frame a redraw took the clip at and the clip time it goes back to are written after the hold, the time to three decimals");
        foreach (var text in new[]
                 {
                     "", "job face", "job job", "idle job", "timeline=0", "hold=-0", "hold=+1", "print=you", "print=0123456789abcdef", "print=F5",
                     "over(print=A)", "over(timeline=1 actor=2)", "over(print=A timeline=1 actor=2) job", "waiting over(print=A timeline=1 actor=2 length=)",
                     "previewError", "Job", "again=1.6", "again=1.6000", "again=-1.000", "again=", "away=", "away=+1", "again=1.000 away=1",
                     "reloadowed reloadowed", "build(print=A)", "build(print=A timeline=1) job", "build(print=A timeline=1 loop face)",
                     "over(print=A timeline=1 actor=2) build(print=A timeline=1)", "build(print=you timeline=1)",
                 })
            reject(() => TraceState.Parse(text), $"trace: state text it can't have written is refused (\"{text}\")");

        // A whole dump with states that aren't idle: a start state, flags and a built preview Live runs over.
        const string dump =
            "# playback trace 1\n" +
            "start | print=A timeline=3124 actor=201 loop started\n" +
            "0 ToggleLive | available actor=201 drawn shown target active timeline=3124 control end=0 mod redrawn built " +
            "clip(match=Matched key=Same decoded playhead=12 sought=12 clipline=3124 bound=B clipbound=B filebound=-) | " +
            "print=A timeline=3124 actor=201 loop live started over(print=A timeline=3124 actor=201 length=60) | \n" +
            "16 Worker | - | - | ShowMod@ShowAndReload(201 2files)\n" +
            "33 Update.Live | available actor=201 drawn shown target active timeline=3124 control end=0 mod looks lookslive redrawn built " +
            "clip(match=Matched key=Same decoded newmotion playhead=13 sought=13 clipline=3124 bound=B clipbound=B filebound=-) | " +
            "print=A timeline=3124 actor=201 loop live livestarted hold=12 over(print=A timeline=3124 actor=201) | StartDisplay@StartDisplay(201 A)\n";
        var (start, entries) = PlaybackTrace.Read(dump);
        check(start == default(TraceState) with { Print = "A", Timeline = 3124, Actor = 201, Loop = true, MemberStarted = true } &&
              entries.Length == 3 && entries[0].State?.LivePreview == new LiveOver("A", 3124, 201, 60) && entries[0].Facts?.Built == true &&
              entries[2].State?.ReloadHold == 12 && entries[2].Facts?.LooksLive == true && entries[2].Facts?.Clip?.FileBound == "-",
            "trace: a dump with states other than idle reads back field by field");
        check(PlaybackTrace.Dump(start, entries) == dump, "trace: and writes back byte for byte");
    }

    private static void Order(Action<bool, string> check)
    {
        long now = 0;
        var trace = new PlaybackTrace(() => now, () => default);
        now = 10;
        using (trace.Enter("Update.Looks", () => Idle))
        {
            now = 20;
            var worker = new Thread(() => trace.Call("Redraw", "ShowAndReload", "201"));
            worker.Start();
            worker.Join();
            now = 30;
            trace.Call("StopDisplay", "BeforeReload");
        }
        now = 40;
        trace.Call("StopMod", "StopAndRedraw", job: true);
        var entries = PlaybackTrace.Parse(trace.Dump());
        check(entries.Select(e => e.Name).SequenceEqual(["Update.Looks", PlaybackTrace.Worker, PlaybackTrace.Worker]) &&
              entries[1].Calls.SequenceEqual(["Redraw@ShowAndReload(201)"]),
            "trace: a worker's call made while an entry is open comes after that entry");
        check(entries.Zip(entries.Skip(1)).All(pair => pair.First.Ms <= pair.Second.Ms) && entries[0].Ms == 10 && entries[1].Ms == 20,
            "trace: times in a dump never go backwards");
    }

    private static void Group(Action<bool, string> check)
    {
        var trace = new PlaybackTrace(() => 0, () => default);
        var asked = false;
        using (trace.Enter("TogglePlay", () => Playing(10)))
        {
            using (trace.Enter("Group.Pause", () => { asked = true; return Idle; }))
            {
                trace.Call("Pause", "Pause", "sounds");
                using (trace.Enter("Group.Seek", () => { asked = true; return Idle; }))
                    trace.Call("Seek", "Seek", "0.5 A");
            }
            trace.Call("Pause", "TogglePlay", "sounds");
            using (trace.Enter("Stop", () => { asked = true; return Idle; }))
                trace.Call("StopPlayback", "Stop");
        }
        // Another member: the group's own entry, with the group's nested scope inside it.
        using (trace.Enter("Group.Hold", () => Playing(10)))
        {
            trace.Call("Pause", "Hold", "nosounds");
            using (trace.Enter("Group.Seek", () => Idle))
                trace.Call("Seek", "Seek", "2 A");
        }
        var dump = trace.Dump();
        var (from, entries) = PlaybackTrace.Read(dump);
        check(!asked && entries.Length == 2 && entries[0].Calls.SequenceEqual(
                  ["Group.Pause>Pause@Pause(sounds)", "Group.Pause>Seek@Seek(0.5 A)", "Pause@TogglePlay(sounds)", "StopPlayback@Stop()"]),
            "trace: the play group's calls inside another entry are marked with its scope's name, one level only; other scopes mark nothing");
        check(entries[1].Calls.SequenceEqual(["Pause@Hold(nosounds)", "Seek@Seek(2 A)"]), "trace: inside the group's own entry nothing is marked");
        check(PlaybackTrace.Dump(from, entries) == dump && dump.Contains("| Group.Pause>Pause@Pause(sounds); Group.Pause>Seek@Seek(0.5 A); ", StringComparison.Ordinal),
            "trace: the marks survive the round trip");
        check(PlaybackTrace.Decisions(dump).SequenceEqual(["TogglePlay: Pause@TogglePlay(sounds)", "TogglePlay: StopPlayback@Stop()"]),
            "trace: the decisions leave out the calls the group ordered inside another entry");

        // A mark scope that throws: its mark ends with it, and the entry's next call is its own.
        trace.Clear();
        using (trace.Enter("PauseForStep", () => Playing(10)))
        {
            try
            {
                using (trace.Enter("Group.Pause", () => Idle))
                {
                    trace.Call("Pause", "Pause", "sounds");
                    throw new InvalidOperationException("The character is gone.");
                }
            }
            catch (InvalidOperationException) { }
            trace.Call("Pause", "PauseForStep", "sounds");
        }
        check(PlaybackTrace.Parse(trace.Dump()) is [{ Name: "PauseForStep" } thrown] &&
              thrown.Calls.SequenceEqual(["Group.Pause>Pause@Pause(sounds)", "Pause@PauseForStep(sounds)"]),
            "trace: a mark scope that threw has ended: the next call in the entry is unmarked");
    }

    // Every field but the clip's playhead and last seek, and the held clip time, counts: facts that differ in one of them, once, compare different.
    private static void Compare(Action<bool, string> check)
    {
        var steady = Playing(14) with
        {
            Clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, true, true, true, true, true, true, true, true, true, 14, 13, true, 3124, "A", "B", "C", "D"),
        };
        var facts = Variants(steady).ToList();
        check(facts.Count == 27, "trace: the facts' 27 fields are each compared");
        foreach (var (name, other) in facts)
        {
            // The held clip time moves with a paused clip's playhead: like the playhead, it stores no line by itself.
            var same = name == nameof(PlaybackFacts.HeldSeconds);
            check(steady.SameButPlayhead((PlaybackFacts)other) == same && ((PlaybackFacts)other).SameButPlayhead(steady) == same,
                same ? $"trace: facts that differ in {name} compare the same" : $"trace: facts that differ in {name} compare different");
        }
        check(!steady.SameButPlayhead(steady with { HeldSeconds = 1.5f, Released = true }) && steady.SameButPlayhead(steady with { HeldSeconds = 1.5f }) &&
              (steady with { HeldSeconds = 1.5f }).SameButPlayhead(steady with { HeldSeconds = 3f }),
            "trace: the held clip time compares the same whether it is set or not, or moved; the replay owed doesn't");
        var clip = Variants(steady.Clip!).ToList();
        check(clip.Count == 21, "trace: the clip's 21 fields are each compared");
        foreach (var (name, other) in clip)
        {
            var moved = steady with { Clip = (ClipFacts)other };
            var same = name is nameof(ClipFacts.Playhead) or nameof(ClipFacts.Sought);
            check(steady.SameButPlayhead(moved) == same && moved.SameButPlayhead(steady) == same,
                same ? $"trace: facts that differ in the clip's {name} compare the same" : $"trace: facts that differ in the clip's {name} compare different");
        }
        check(steady.SameButPlayhead(steady) && steady.SameButPlayhead(steady with { }), "trace: facts compare the same as themselves and as a copy");

        var playing = Playing(14);
        var later = Playing(90);
        var alike = playing.SameButPlayhead(later);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            alike &= playing.SameButPlayhead(later);
        check(alike && GC.GetAllocatedBytesForCurrentThread() == before, "trace: comparing facts allocates nothing");
    }

    // The record with each field of its constructor changed once, by the field's name.
    private static IEnumerable<(string Name, object Record)> Variants(object record)
    {
        var type = record.GetType();
        var constructor = type.GetConstructors().Single();
        var parameters = constructor.GetParameters();
        var values = parameters.Select(parameter => type.GetProperty(parameter.Name!)!.GetValue(record)).ToArray();
        for (var i = 0; i < parameters.Length; i++)
        {
            var changed = (object?[])values.Clone();
            changed[i] = Other(parameters[i].ParameterType, values[i]);
            yield return (parameters[i].Name!, constructor.Invoke(changed));
        }
    }

    private static object? Other(Type type, object? value) => value switch
    {
        bool flag => !flag,
        ushort number => (ushort)(number + 1),
        int number => number + 1,
        float seconds => seconds + 1,
        string text => text == "Z" ? "Y" : "Z",
        ClipMatch match => match == ClipMatch.Matched ? ClipMatch.Searching : ClipMatch.Matched,
        ReadKey key => key == ReadKey.Same ? ReadKey.Other : ReadKey.Same,
        ClipHold hold => hold == ClipHold.Save ? ClipHold.BlenderMotion : ClipHold.Save,
        ClipFacts => null,
        null when type == typeof(ClipFacts) => Clip(0),
        null when type == typeof(string) => "A",
        null when type == typeof(ushort?) => (ushort)1,
        null when type == typeof(bool?) => true,
        null when type == typeof(float?) => 1.5f,
        _ => throw new NotSupportedException($"No other value for a {type.Name}."),
    };

    // A call's parts can't break the line or the list of calls they are written into.
    private static void Lines(Action<bool, string> check)
    {
        var trace = new PlaybackTrace(() => 0);
        using (trace.Enter("Seek", () => Idle))
        {
            trace.Call("Seek", "Seek", "1 | A; B>C\r\nD");
            using (trace.Enter("Group.Seek", () => Idle))
                trace.Call("Se|ek", "Se;ek", "2 | A");
        }
        trace.Call("Seek", "Seek", "3 | A; B");
        var (_, entries) = PlaybackTrace.Read(trace.Dump());
        check(entries is [{ Name: "Seek" } entry, { Name: PlaybackTrace.Loose } loose] &&
              entry.Calls.SequenceEqual(["Seek@Seek(1 ? A? B?C??D)", "Group.Seek>Se?ek@Se?ek(2 ? A)"]) && loose.Calls.SequenceEqual(["Seek@Seek(3 ? A? B)"]),
            "trace: a call whose parts hold | ; > or a line end reads back as one call of one entry, the play group's mark kept");
    }

    // What the trace doesn't ask for, and the facts it compares with after the ring lost their line.
    private static void Unasked(Action<bool, string> check)
    {
        var trace = new PlaybackTrace(() => 0);
        trace.Call("Seek", "Seek", "0 A");
        check(PlaybackTrace.Parse(trace.Dump()) is [{ Name: PlaybackTrace.Loose, Facts: null }], "trace: a call before any entry opened is loose");

        var asked = false;
        using (trace.Enter("TogglePlay", () => Playing(10)))
        using (trace.Enter("Stop", () => { asked = true; return Idle; }))
            trace.Call("StopPlayback", "Stop");
        check(!asked, "trace: an entry opened inside another doesn't read its facts");

        // The line that stored the facts leaves the ring; lines without facts after it don't change what the next entry is compared with.
        trace = new PlaybackTrace(() => 0);
        using (trace.Enter("Poll", () => Idle))
            trace.Call("Seek", "Seek", "0 A");
        for (var i = 0; i < PlaybackTrace.Capacity; i++)
            using (trace.Enter("Replay", () => throw new InvalidOperationException("The playback is disposed.")))
                trace.Call("Play", "Replay", "3124 A 201 body");
        var full = PlaybackTrace.Parse(trace.Dump());
        check(full.Length == PlaybackTrace.Capacity && full.All(e => e.Facts == null) && trace.Dropped == 1, "trace: the full ring lost the line whose facts were stored last");
        using (trace.Enter("Poll", () => Idle)) { }
        check(PlaybackTrace.Parse(trace.Dump()).Length == PlaybackTrace.Capacity && trace.Dropped == 1,
            "trace: facts the same as the last stored ones aren't stored, after the ring lost their line");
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

        // Nothing stored to lose: Dropped still says the start was lost.
        for (var i = 0; i < 1000; i++)
            trace.Stand("print-" + i);
        using (trace.Enter("Poll", () => throw new InvalidOperationException("The playback is disposed."))) { }
        check(trace.Dropped == 1 && trace.Stand("another") == "A", "trace: a trace that cleared itself with nothing stored shows it dropped one");

        // On the entries' thread the start is read again at the clear, with the new stand-ins, not later at the dump.
        string? playing = "fingerprint-one";
        PlaybackTrace? held = null;
        held = new PlaybackTrace(() => 0, () => default(TraceState) with { Print = playing is { } print ? held!.Stand(print) : null });
        for (var i = 0; i < 999; i++)
            held.Stand("print-" + i);
        using (held.Enter("Poll", () => null)) { }
        playing = null;
        check(held.Dump() == "# playback trace 2\nstart | print=A\n" && held.Dropped == 1,
            "trace: a trace that cleared itself on the entries' thread reads its start state again then");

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
